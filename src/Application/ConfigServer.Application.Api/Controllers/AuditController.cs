using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using ConfigServer.Application.Api.Audit;
using ConfigServer.Application.Api.Authentication;
using ConfigServer.Domain.Audit;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ConfigServer.Application.Api.Controllers
{
    /// <summary>
    /// Reads the audit trail (config:admin, never reachable with an API key). Entries hold who did what and the outcome,
    /// never configuration values, bodies, tokens or keys (see <see cref="AuditMiddleware"/>). 501 when Audit:Enabled=false.
    /// </summary>
    [ApiController]
    [Route("api/audit")]
    [Authorize(Policy = ConfigPolicies.Admin)]
    public class AuditController : ControllerBase
    {
        private readonly AuditOptions _options;
        private readonly IAuditLog _log;

        public AuditController(AuditOptions options, IAuditLog log = null)
        {
            _options = options;
            _log = log;
        }

        /// <summary>
        /// Entries newest first. <paramref name="from"/>/<paramref name="to"/>: ISO 8601 (UTC assumed without offset), inclusive.
        /// <paramref name="action"/> matches a substring of "METHOD route-template"; actor and outcome ignore case.
        /// <paramref name="limit"/>: default 100, clamped to 1..500.
        /// </summary>
        [HttpGet]
        // [FromQuery] everywhere: route values ("action" = the MVC action name) would otherwise win over the query string.
        public async Task<IActionResult> Query([FromQuery] string from = null, [FromQuery] string to = null, [FromQuery] string actor = null,
            [FromQuery] string app = null, [FromQuery] string environment = null, [FromQuery] string action = null,
            [FromQuery] string outcome = null, [FromQuery] string limit = null, CancellationToken cancellationToken = default)
        {
            if (!_options.Enabled || _log == null)
                return StatusCode(StatusCodes.Status501NotImplemented, Error("The audit log is disabled (Audit:Enabled=false)."));

            if (!TryParseInstant(from, out var fromAt)) return BadRequest(Error("'from' must be an ISO 8601 date/time."));
            if (!TryParseInstant(to, out var toAt)) return BadRequest(Error("'to' must be an ISO 8601 date/time."));
            var requested = 0;
            if (!string.IsNullOrWhiteSpace(limit) && !int.TryParse(limit, NumberStyles.Integer, CultureInfo.InvariantCulture, out requested))
                return BadRequest(Error("'limit' must be an integer."));
            var clamped = InMemoryAuditLog.ClampLimit(requested);

            var entries = await _log.QueryAsync(new AuditQuery
            {
                From = fromAt,
                To = toAt,
                Actor = actor,
                App = app,
                Environment = environment,
                Action = action,
                Outcome = outcome,
                Limit = clamped
            }, cancellationToken);
            return Ok(new { entries, limit = clamped });
        }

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
