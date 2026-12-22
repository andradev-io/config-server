using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ConfigServer.Application.Api.Audit;
using ConfigServer.Application.Api.Authentication;
using ConfigServer.Application.Api.Configuration;
using ConfigServer.Domain.Configuration;
using ConfigServer.Domain.Configuration.Formats;
using ConfigServer.Domain.Configuration.Management;
using System.Collections.Generic;
using ConfigServer.Domain.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace ConfigServer.Application.Api.Controllers
{
    public sealed class WriteFileRequest
    {
        public string Content { get; set; }
    }

    /// <summary>
    /// A new application: its default file starts from <see cref="Content"/>, from the default of <see cref="CopyFrom"/>
    /// (with that app's declared variables) or empty; each of <see cref="Environments"/> gets an empty override.
    /// </summary>
    public sealed class CreateApplicationRequest
    {
        public string Name { get; set; }

        /// <summary>json (default), yaml or env.</summary>
        public string Format { get; set; }

        public string Content { get; set; }

        public string CopyFrom { get; set; }

        public List<string> Environments { get; set; }
    }

    /// <summary>
    /// Files management for the editor UI. These endpoints expose and modify configuration:
    /// they require authentication and TLS before any non-local use. Writes are gated by "ConfigSource:AllowWrite".
    /// Per-app/environment access is enforced by <see cref="AccessScopeFilter"/>; listings are filtered here.
    /// </summary>
    [ApiController]
    [Route("api/apps")]
    [Authorize(Policy = ConfigPolicies.Read)]
    public class FilesController : ControllerBase
    {
        private const int MaxNewEnvironments = 50;
        private static readonly SemaphoreSlim CreateGate = new SemaphoreSlim(1, 1);

        private readonly IConfigStore _store;
        private readonly IConfiguration _configuration;
        private readonly IConfigCatalog _catalog;

        // IConfigStore is optional: sources without write support (Git) do not register it. IConfigCatalog is only used to
        // read the declared secrets for maskSecrets.
        public FilesController(IConfiguration configuration, IConfigStore store = null, IConfigCatalog catalog = null)
        {
            _configuration = configuration;
            _store = store;
            _catalog = catalog;
        }

        [HttpGet]
        public async Task<IActionResult> ListApps(CancellationToken cancellationToken)
        {
            if (_store == null) return NotImplementedStore();
            // Only apps the caller has a grant on.
            return Ok(ConfigPrincipal.Grants(User).AllowedApps(await _store.ListAppsAsync(cancellationToken)));
        }

        [HttpPost]
        [Authorize(Policy = ConfigPolicies.Write)]
        [RequestSizeLimit(1_048_576)]
        public async Task<IActionResult> CreateApp([FromBody] CreateApplicationRequest body, CancellationToken cancellationToken)
        {
            if (body == null || !ConfigNames.IsValidNewAppName(body.Name))
                return BadRequest(Error($"Invalid application name. Use letters, digits, '.', '_' and '-' (starting with a letter or digit, not ending with '.', at most {ConfigNames.MaxNewAppNameLength})."));
            var forbidden = EnsureWritable();
            if (forbidden != null) return forbidden;
            // No route app for AccessScopeFilter: the new default file needs write on every environment of the new name.
            var grants = ConfigPrincipal.Grants(User);
            if (!grants.CanWriteDefault(body.Name))
                return StatusCode(StatusCodes.Status403Forbidden, Error($"Creating an application needs write access to all environments of '{body.Name}'."));

            var format = ParseFormat(body.Format);
            if (format == null) return BadRequest(Error("Unknown format. Use json, yaml or env."));
            if (body.Content != null && body.CopyFrom != null)
                return BadRequest(Error("Use either 'content' or 'copyFrom', not both."));
            var environments = body.Environments ?? new List<string>();
            if (environments.Count > MaxNewEnvironments)
                return BadRequest(Error($"At most {MaxNewEnvironments} environments."));
            if (!environments.All(ConfigNames.IsValidEnvironmentName))
                return BadRequest(Error("Invalid environment name. Use letters, digits, '_' and '-'; 'default' is reserved."));
            environments = environments.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            await CreateGate.WaitAsync(cancellationToken);
            try
            {
                var existing = await _store.ListAppsAsync(cancellationToken);
                if (existing.Contains(body.Name, StringComparer.OrdinalIgnoreCase))
                    return Conflict(Error($"Application '{body.Name}' already exists."));

                var content = body.Content;
                string variables = null;
                if (body.CopyFrom != null)
                {
                    // Same answer for an unknown app and one the caller may not read.
                    var source = ConfigNames.IsValidAppName(body.CopyFrom) && grants.CanReadDefault(body.CopyFrom)
                                 && existing.Contains(body.CopyFrom, StringComparer.Ordinal)
                        ? (await _store.ListFilesAsync(body.CopyFrom, cancellationToken))?.FirstOrDefault(f => ConfigNames.IsDefault(f.Name))
                        : null;
                    if (source == null) return BadRequest(Error($"There is no default file to copy from '{body.CopyFrom}'."));
                    try
                    {
                        content = await _store.ReadAsync(body.CopyFrom, source.Name, cancellationToken);
                        // Same format: the text as it is, comments included.
                        if (source.Format != format.Value) content = format.Value.Render(source.Format.Parse(content));
                    }
                    catch (ConfigFormatException ex)
                    {
                        return BadRequest(new { error = $"The default file of '{body.CopyFrom}' does not parse: {ex.Message}", line = ex.Line, column = ex.Column });
                    }
                    if (_catalog != null)
                        variables = await _catalog.ReadReservedAsync(body.CopyFrom, ConfigNames.VariablesFileName, cancellationToken);
                }

                var empty = format.Value == ConfigFormat.Env ? string.Empty : "{}\n";
                content ??= empty;
                try
                {
                    format.Value.Parse(content);
                }
                catch (ConfigFormatException ex)
                {
                    return BadRequest(new { error = ex.Message, line = ex.Line, column = ex.Column });
                }

                var extension = "." + format.Value.ToName();
                var files = new List<string> { "default" + extension };
                files.AddRange(environments.Select(e => e + extension));
                try
                {
                    await _store.WriteAsync(body.Name, files[0], content, cancellationToken);
                    foreach (var file in files.Skip(1))
                        await _store.WriteAsync(body.Name, file, empty, cancellationToken);
                    if (variables != null)
                        await _store.WriteReservedAsync(body.Name, ConfigNames.VariablesFileName, variables, cancellationToken);
                }
                catch
                {
                    // All or nothing: a half-created application would block a retry with 409.
                    await _store.DeleteApplicationAsync(body.Name, CancellationToken.None);
                    throw;
                }

                HttpContext.Items[AuditItems.Detail] = "app=" + body.Name;
                return Created($"api/apps/{body.Name}/files", new { name = body.Name, files });
            }
            finally
            {
                CreateGate.Release();
            }
        }

        [HttpDelete("{app}")]
        [Authorize(Policy = ConfigPolicies.Write)]
        [RequireScope(ScopeRequirement.AllEnvironments)]
        public async Task<IActionResult> DeleteApp(string app, CancellationToken cancellationToken)
        {
            if (!ConfigNames.IsValidAppName(app)) return BadRequest(Error("Invalid application name."));
            var forbidden = EnsureWritable();
            if (forbidden != null) return forbidden;
            return await _store.DeleteApplicationAsync(app, cancellationToken)
                ? NoContent()
                : NotFound(Error("Application not found."));
        }

        private static ConfigFormat? ParseFormat(string format) => format?.ToLowerInvariant() switch
        {
            null or "" or "json" => ConfigFormat.Json,
            "yaml" => ConfigFormat.Yaml,
            "env" => ConfigFormat.Env,
            _ => null
        };

        [HttpGet("{app}/files")]
        public async Task<IActionResult> ListFiles(string app, CancellationToken cancellationToken)
        {
            if (!ConfigNames.IsValidAppName(app)) return BadRequest(Error("Invalid application name."));
            if (_store == null) return NotImplementedStore();

            var files = await _store.ListFilesAsync(app, cancellationToken);
            if (files == null) return NotFound(Error("Application not found."));
            // default.* (readable with any environment of the app, see AccessScopeFilter) + the readable environments' files.
            var grants = ConfigPrincipal.Grants(User);
            return Ok(files
                .Where(f => ConfigNames.IsDefault(f.Name)
                    ? grants.CanReadDefault(app)
                    : grants.Can(AccessPermission.Read, app, ConfigNames.LogicalName(f.Name)))
                .Select(f => new { name = f.Name, format = f.Format.ToName(), size = f.Size }));
        }

        [HttpGet("{app}/files/{fileName}")]
        public async Task<IActionResult> GetFile(string app, string fileName, [FromQuery] bool maskSecrets = false, CancellationToken cancellationToken = default)
        {
            var invalid = ValidateNames(app, fileName);
            if (invalid != null) return invalid;
            if (_store == null) return NotImplementedStore();

            var content = await _store.ReadAsync(app, fileName, cancellationToken);
            if (content == null) return NotFound(Error("File not found."));
            if (maskSecrets)
            {
                // Parsed, masked and re-rendered in the file's own format (comments are lost). Text that does not parse is
                // refused rather than returned unmasked.
                try
                {
                    content = SecretMasker.MaskText(ConfigFormatExtensions.FromFileName(fileName).Value, content, await DeclaredSecretsAsync(app, cancellationToken), out var maskedKeys);
                    Response.Headers[MaskedKeysHeader.Name] = MaskedKeysHeader.Format(maskedKeys);
                    Response.Headers[MaskedKeysHeader.CountName] = maskedKeys.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }
                catch (ConfigFormatException ex)
                {
                    return BadRequest(new { error = "The file cannot be masked because it does not parse: " + ex.Message, line = ex.Line, column = ex.Column });
                }
            }
            return Content(content, "text/plain");
        }

        [HttpPut("{app}/files/{fileName}")]
        [Authorize(Policy = ConfigPolicies.Write)]
        [RequestSizeLimit(1_048_576)]
        public async Task<IActionResult> PutFile(string app, string fileName, [FromBody] WriteFileRequest body, CancellationToken cancellationToken)
        {
            var invalid = ValidateNames(app, fileName);
            if (invalid != null) return invalid;
            var forbidden = EnsureWritable();
            if (forbidden != null) return forbidden;
            if (body?.Content == null) return BadRequest(Error("Body must be a JSON object with a string 'content'."));

            try
            {
                ConfigFormatExtensions.FromFileName(fileName).Value.Parse(body.Content);
            }
            catch (ConfigFormatException ex)
            {
                return BadRequest(new { error = ex.Message, line = ex.Line, column = ex.Column });
            }

            switch (await _store.WriteAsync(app, fileName, body.Content, cancellationToken))
            {
                case ConfigWriteResult.Created:
                    return Created($"api/apps/{app}/files/{fileName}", null);
                case ConfigWriteResult.Updated:
                    return NoContent();
                default:
                    return Conflict(Error($"A file named '{ConfigNames.LogicalName(fileName)}' with a different extension already exists."));
            }
        }

        [HttpDelete("{app}/files/{fileName}")]
        [Authorize(Policy = ConfigPolicies.Write)]
        public async Task<IActionResult> DeleteFile(string app, string fileName, CancellationToken cancellationToken)
        {
            var invalid = ValidateNames(app, fileName);
            if (invalid != null) return invalid;
            var forbidden = EnsureWritable();
            if (forbidden != null) return forbidden;

            switch (await _store.DeleteAsync(app, fileName, cancellationToken))
            {
                case ConfigDeleteResult.Deleted:
                    return NoContent();
                case ConfigDeleteResult.NotFound:
                    return NotFound(Error("File not found."));
                default:
                    return Conflict(Error("The default file cannot be deleted while override files exist."));
            }
        }

        private async Task<IReadOnlyList<string>> DeclaredSecretsAsync(string app, CancellationToken cancellationToken)
        {
            if (_catalog == null) return Array.Empty<string>();
            try
            {
                return (await ConfigCatalogReader.ReadVariablesAsync(_catalog, app, cancellationToken))
                    .Where(v => v.Secret && !string.IsNullOrWhiteSpace(v.Key)).Select(v => v.Key).ToList();
            }
            catch (ConfigFormatException)
            {
                return Array.Empty<string>();
            }
        }

        private IActionResult ValidateNames(string app, string fileName)
        {
            if (!ConfigNames.IsValidAppName(app)) return BadRequest(Error("Invalid application name."));
            if (ConfigNames.IsReservedFileName(fileName))
                return BadRequest(Error("Reserved files (starting with '_') cannot be managed through the files API; use the environments and variables endpoints."));
            if (!ConfigNames.IsValidFileName(fileName))
                return BadRequest(Error("Invalid file name. Use default.* or {environment}.* with extension .json, .yaml, .yml or .env."));
            return null;
        }

        /// <summary>403 when writes are disabled, 501 when the active source has no store; otherwise null.</summary>
        private IActionResult EnsureWritable()
        {
            if (!_configuration.IsWriteAllowed())
                return StatusCode(StatusCodes.Status403Forbidden, Error("Writing configuration files is disabled (ConfigSource:AllowWrite=false)."));
            return _store == null ? NotImplementedStore() : null;
        }

        private IActionResult NotImplementedStore()
            => StatusCode(StatusCodes.Status501NotImplemented, Error("The active configuration source does not support file management."));

        private static object Error(string message) => new { error = message, line = (int?)null, column = (int?)null };
    }
}
