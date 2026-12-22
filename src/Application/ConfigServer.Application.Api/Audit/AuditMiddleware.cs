using System;
using System.Collections.Generic;
using System.Linq;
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
    /// <para>Audited: every request whose method is not GET/HEAD/OPTIONS (also failed ones); any request with a matched
    /// endpoint that ends 401 or 403; GETs under /config and /api only with Audit:IncludeReads=true. Never audited: /health,
    /// OPTIONS (CORS preflight), and non-mutating requests that matched no endpoint.</para>
    /// <para>Recorded: time, caller name, how it authenticated, API key id, client IP, User-Agent (shortened), method, route
    /// template, the app/environment/fileName route values, status and outcome, plus the changed "scope:key" list and a short
    /// detail a controller puts in <see cref="AuditItems"/>. Never recorded: request or response bodies, query strings,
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

        public AuditMiddleware(RequestDelegate next, AuditOptions options, ILogger<AuditMiddleware> logger)
        {
            _next = next;
            _options = options;
            _logger = logger;
        }

        public async Task InvokeAsync(HttpContext context)
        {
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
                if (ShouldAudit(context, status, _options.IncludeReads))
                    await TryAppendAsync(context, status);
            }
        }

        public static bool ShouldAudit(HttpContext context, int status, bool includeReads)
        {
            var method = context.Request.Method;
            if (HttpMethods.IsOptions(method)) return false;
            if (context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase)) return false;
            if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method)) return true;
            if (context.GetEndpoint() == null) return false;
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
                ActorId = authenticated && ConfigPrincipal.IsApiKey(user) ? AuditSanitizer.Clean(user.FindFirst(ConfigClaimTypes.ApiKeyId)?.Value) : null,
                Ip = context.Connection.RemoteIpAddress?.ToString(),
                Client = AuditSanitizer.Clean(context.Request.Headers.UserAgent.ToString(), AuditSanitizer.MaxClientLength),
                Method = AuditSanitizer.Clean(context.Request.Method),
                Action = AuditSanitizer.Clean((context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText?.TrimStart('/')),
                App = Route(values, "app") ?? Route(values, "application"),
                Environment = Route(values, "environment"),
                File = Route(values, "fileName"),
                Status = status,
                Outcome = OutcomeOf(status),
                Changes = Changes(context.Items),
                Detail = context.Items.TryGetValue(AuditItems.Detail, out var detail) ? AuditSanitizer.Clean(detail as string) : null
            };
        }

        private async Task TryAppendAsync(HttpContext context, int status)
        {
            try
            {
                var log = context.RequestServices.GetService<IAuditLog>();
                if (log == null) return;
                // Not the request-aborted token: a client that disconnects must still leave its trace.
                await log.AppendAsync(BuildEntry(context, status), CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not write the audit entry of {Method} {Status}.", context.Request.Method, status);
            }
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
