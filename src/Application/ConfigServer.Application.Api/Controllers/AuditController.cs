using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using ConfigServer.Application.Api.Audit;
using ConfigServer.Application.Api.Authentication;
using ConfigServer.Domain.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ConfigServer.Application.Api.Controllers
{
    /// <summary>
    /// Reads the audit trail (config:admin, never reachable with an API key). Entries hold who did what and the outcome,
    /// never configuration values, bodies, tokens or keys (see <see cref="AuditMiddleware"/>). 501 when Audit:Enabled=false,
    /// 503 with a generic message when the log cannot be opened or read (details only in the server log).
    /// </summary>
    [ApiController]
    [Route("api/audit")]
    [Authorize(Policy = ConfigPolicies.Admin)]
    public class AuditController : ControllerBase
    {
        private readonly AuditOptions _options;
        private readonly IServiceProvider _services;
        private readonly ILogger<AuditController> _logger;

        // The log is resolved in the action, not injected: a log whose factory throws must answer 503, not 500.
        public AuditController(AuditOptions options, IServiceProvider services, ILogger<AuditController> logger)
        {
            _options = options;
            _services = services;
            _logger = logger;
        }

        /// <summary>
        /// Entries newest first. <paramref name="from"/>/<paramref name="to"/>: ISO 8601 (UTC assumed without offset), inclusive; 400 when from &gt; to.
        /// <paramref name="action"/> matches a substring of "METHOD route-template"; actor and outcome ignore case.
        /// <paramref name="limit"/>: default 100, clamped to 1..500.
        /// </summary>
        [HttpGet]
        // [FromQuery] everywhere: route values ("action" = the MVC action name) would otherwise win over the query string.
        public async Task<IActionResult> Query([FromQuery] string from = null, [FromQuery] string to = null, [FromQuery] string actor = null,
            [FromQuery] string app = null, [FromQuery] string environment = null, [FromQuery] string action = null,
            [FromQuery] string outcome = null, [FromQuery] string limit = null, CancellationToken cancellationToken = default)
        {
            if (!_options.Enabled)
                return Disabled();

            if (!TryParseInstant(from, out var fromAt)) return BadRequest(Error("'from' must be an ISO 8601 date/time."));
            if (!TryParseInstant(to, out var toAt)) return BadRequest(Error("'to' must be an ISO 8601 date/time."));
            if (fromAt > toAt) return BadRequest(Error("'from' must not be later than 'to'."));
            var requested = 0;
            if (!string.IsNullOrWhiteSpace(limit) && !int.TryParse(limit, NumberStyles.Integer, CultureInfo.InvariantCulture, out requested))
                return BadRequest(Error("'limit' must be an integer."));
            var clamped = InMemoryAuditLog.ClampLimit(requested);

            var query = new AuditQuery
            {
                From = fromAt,
                To = toAt,
                Actor = actor,
                App = app,
                Environment = environment,
                Action = action,
                Outcome = outcome,
                Limit = clamped
            };
            IReadOnlyList<AuditEntry> entries;
            try
            {
                var log = _services.GetService<IAuditLog>();
                if (log == null) return Disabled();
                entries = await log.QueryAsync(query, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "The audit log could not be read.");
                return StatusCode(StatusCodes.Status503ServiceUnavailable, Error("The audit log is unavailable right now. Try again later."));
            }
            return Ok(new { entries, limit = clamped });
        }

        private ObjectResult Disabled()
            => StatusCode(StatusCodes.Status501NotImplemented, Error("The audit log is disabled (Audit:Enabled=false)."));

        private static bool TryParseInstant(string text, out DateTimeOffset? value)
        {
            value = null;
            if (string.IsNullOrWhiteSpace(text)) return true;
            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) return false;
            value = parsed;
            return true;
        }

        private static object Error(string message) => new { error = message };
    }
}
