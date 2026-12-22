using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using ConfigServer.Application.Api.Authentication;
using ConfigServer.Domain.Audit;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ConfigServer.Application.Api.Audit
{
    /// <summary>
    /// Writes one <see cref="AuditEntry"/> per audited request once the rest of the pipeline (authorization, filters,
    /// endpoint) has finished. Runs after authentication and before authorization so it knows the caller and also sees the
    /// 401/403 answers of the policies and of <see cref="AccessScopeFilter"/>.
    /// <para>Audited, among requests that matched an endpoint: every request whose method is not GET/HEAD/OPTIONS (also
    /// failed ones); any request that ends 401 or 403; GETs under /config and /api only with Audit:IncludeReads=true. Never
    /// audited: requests that matched no endpoint (scanners, typos: nothing was acted on), /health, OPTIONS (CORS preflight).
    /// Failed requests without an authenticated caller are capped by <see cref="UnauthenticatedAuditBudget"/> (a summary
    /// entry counts the ones not written); authenticated callers are never capped.</para>
    /// <para>Recorded: time, caller name, how it authenticated, the caller's stable id (API key id, OIDC "sub", local
    /// username), client IP, User-Agent (shortened), method, route template, the app/environment/fileName route values, the
    /// target route values (<see cref="TargetRouteValues"/>), status and outcome, plus the changed "scope:key" list and a
    /// short detail a controller puts in <see cref="AuditItems"/>. Never recorded: request or response bodies, query strings,
    /// headers other than User-Agent, tokens, API keys, passwords, configuration values. Request-supplied text is cleaned by
    /// <see cref="AuditSanitizer"/>.</para>
    /// <para>The log is resolved per request and every failure of it (including a constructor that throws) is logged as a
    /// warning and swallowed: auditing never fails or delays a request with an error.</para>
    /// </summary>
    public sealed class AuditMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly AuditOptions _options;
        private readonly ILogger<AuditMiddleware> _logger;
        private readonly UnauthenticatedAuditBudget _budget;

        /// <summary>Route values naming the object a management action is aimed at, in the order they are joined into <see cref="AuditEntry.Target"/>.</summary>
        public static readonly IReadOnlyList<string> TargetRouteValues = new[] { "id", "type", "name", "username", "key" };

        public AuditMiddleware(RequestDelegate next, AuditOptions options, ILogger<AuditMiddleware> logger, UnauthenticatedAuditBudget budget)
        {
            _next = next;
            _options = options;
            _logger = logger;
            _budget = budget;
        }

        public async Task InvokeAsync(HttpContext context)
        {
            var summary = _budget.TakeDueSummary();
            if (summary != null) await TryAppendAsync(context, summary);

            var failed = false;
            try
            {
                await _next(context);
            }
            catch
            {
                failed = true;
                throw;
            }
            finally
            {
                var status = failed ? StatusCodes.Status500InternalServerError : context.Response.StatusCode;
                if (ShouldAudit(context, status, _options.IncludeReads) && WithinBudget(context, status))
                    await TryAppendAsync(context, status);
            }
        }

        public static bool ShouldAudit(HttpContext context, int status, bool includeReads)
        {
            var method = context.Request.Method;
            if (HttpMethods.IsOptions(method)) return false;
            if (context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase)) return false;
            if (context.GetEndpoint() == null) return false;
            if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method)) return true;
            if (status == StatusCodes.Status401Unauthorized || status == StatusCodes.Status403Forbidden) return true;
            return includeReads && HttpMethods.IsGet(method)
                && (context.Request.Path.StartsWithSegments("/config", StringComparison.OrdinalIgnoreCase)
                    || context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase));
        }

        public static string OutcomeOf(int status) => status switch
        {
            < 400 => "ok",
            StatusCodes.Status401Unauthorized => "unauthenticated",
            StatusCodes.Status403Forbidden => "denied",
            StatusCodes.Status409Conflict => "conflict",
            < 500 => "rejected",
            _ => "error"
        };

        public static AuditEntry BuildEntry(HttpContext context, int status)
        {
            var user = context.User;
            var authenticated = user?.Identity?.IsAuthenticated == true;
            var values = context.Request.RouteValues;
            return new AuditEntry
            {
                At = DateTimeOffset.UtcNow,
                Actor = authenticated ? AuditSanitizer.Clean(ConfigPrincipal.Name(user)) : null,
                Via = authenticated ? AuditSanitizer.Clean(ConfigPrincipal.Via(user)) : null,
                ActorId = authenticated ? AuditSanitizer.Clean(ActorIdOf(user)) : null,
                Ip = context.Connection.RemoteIpAddress?.ToString(),
                Client = AuditSanitizer.Clean(context.Request.Headers.UserAgent.ToString(), AuditSanitizer.MaxClientLength),
                Method = AuditSanitizer.Clean(context.Request.Method),
                Action = AuditSanitizer.Clean((context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText?.TrimStart('/')),
                App = Route(values, "app") ?? Route(values, "application"),
                Environment = Route(values, "environment"),
                File = Route(values, "fileName"),
                Target = Target(values),
                Status = status,
                Outcome = OutcomeOf(status),
                Changes = Changes(context.Items),
                Detail = context.Items.TryGetValue(AuditItems.Detail, out var detail) ? AuditSanitizer.Clean(detail as string) : null
            };
        }

        /// <summary>
        /// Stable id of an authenticated caller: the API key id, the "sub" claim for OIDC (subject) and local users
        /// (username); null in Auth:Mode=None (the implicit "local" admin).
        /// </summary>
        public static string ActorIdOf(ClaimsPrincipal user) => ConfigPrincipal.Via(user) switch
        {
            AuthVia.ApiKey => user.FindFirst(ConfigClaimTypes.ApiKeyId)?.Value,
            AuthVia.Oidc or AuthVia.Local => user.FindFirst("sub")?.Value,
            _ => null
        };

        /// <summary>Failed requests without an authenticated caller spend the shared budget; everything else is always written.</summary>
        private bool WithinBudget(HttpContext context, int status)
            => context.User?.Identity?.IsAuthenticated == true || status < StatusCodes.Status400BadRequest || _budget.TryConsume();

        private Task TryAppendAsync(HttpContext context, int status)
            => TryAppendAsync(context, () => BuildEntry(context, status), status);

        private Task TryAppendAsync(HttpContext context, AuditEntry entry)
            => TryAppendAsync(context, () => entry, entry.Status);

        private async Task TryAppendAsync(HttpContext context, Func<AuditEntry> entry, int status)
        {
            try
            {
                var log = context.RequestServices.GetService<IAuditLog>();
                if (log == null) return;
                // Not the request-aborted token: a client that disconnects must still leave its trace.
                await log.AppendAsync(entry(), CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not write the audit entry of {Method} {Status}.", context.Request.Method, status);
            }
        }

        /// <summary>"name=value" pairs of the <see cref="TargetRouteValues"/> present, joined by ';', cleaned and truncated.</summary>
        private static string Target(RouteValueDictionary values)
        {
            var parts = TargetRouteValues
                .Select(name => (name, value: Route(values, name)))
                .Where(p => p.value != null)
                .Select(p => p.name + "=" + p.value)
                .ToList();
            return parts.Count == 0 ? null : AuditSanitizer.Clean(string.Join(";", parts));
        }

        private static IReadOnlyList<string> Changes(IDictionary<object, object> items)
        {
            if (!items.TryGetValue(AuditItems.Changes, out var raw) || raw is not IEnumerable<string> changes) return null;
            var cleaned = changes.Select(c => AuditSanitizer.Clean(c)).Where(c => c != null).Take(AuditItems.MaxChanges).ToList();
            return cleaned.Count == 0 ? null : cleaned;
        }

        private static string Route(RouteValueDictionary values, string name)
            => values.TryGetValue(name, out var value) ? AuditSanitizer.Clean(value?.ToString()) : null;
    }
}
