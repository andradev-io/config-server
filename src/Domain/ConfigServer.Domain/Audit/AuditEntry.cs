using System;
using System.Collections.Generic;

namespace ConfigServer.Domain.Audit
{
    /// <summary>
    /// One audited request. Never holds configuration values, secrets, tokens, passwords or request bodies:
    /// only who, what (route, app, environment, file, changed variable keys), and the outcome.
    /// </summary>
    public sealed record AuditEntry
    {
        public DateTimeOffset At { get; init; }

        /// <summary>Display name of the caller ("local" in Auth:Mode=None, user name, API key name); null when unauthenticated.</summary>
        public string Actor { get; init; }

        /// <summary>none | oidc | local | apikey, or null when unauthenticated.</summary>
        public string Via { get; init; }

        /// <summary>
        /// Stable id of the caller: the API key id, the OIDC subject ("sub") or the local username; null when unauthenticated.
        /// Never a key, token or password. Display names (Actor) are not unique; this is.
        /// </summary>
        public string ActorId { get; init; }

        public string Ip { get; init; }

        /// <summary>User-Agent, shortened (lets MCP traffic be told from other clients).</summary>
        public string Client { get; init; }

        public string Method { get; init; }

        /// <summary>The route template, e.g. "api/apps/{app}/overrides" (no query string, no values).</summary>
        public string Action { get; init; }

        public string App { get; init; }
        public string Environment { get; init; }
        public string File { get; init; }

        /// <summary>What a management action was aimed at: the id/name/username/type route values (a key id, an environment, a user...). Null when none.</summary>
        public string Target { get; init; }

        public int Status { get; init; }

        /// <summary>ok (2xx/3xx) | denied (403) | unauthenticated (401) | conflict (409) | rejected (other 4xx) | error (5xx).</summary>
        public string Outcome { get; init; }

        /// <summary>Changed variable keys with their scope as "scope:key" (overrides writes). Keys only, never values.</summary>
        public IReadOnlyList<string> Changes { get; init; }

        /// <summary>Short free text without values (e.g. "dryRun").</summary>
        public string Detail { get; init; }
    }

    /// <summary>Filter for <see cref="IAuditLog.QueryAsync"/>. Results are newest first.</summary>
    public sealed record AuditQuery
    {
        public DateTimeOffset? From { get; init; }
        public DateTimeOffset? To { get; init; }
        public string Actor { get; init; }
        public string App { get; init; }
        public string Environment { get; init; }

        /// <summary>Exact route template or method, case-insensitive substring match on "METHOD template".</summary>
        public string Action { get; init; }

        public string Outcome { get; init; }

        /// <summary>1..500, default 100.</summary>
        public int Limit { get; init; } = 100;
    }
}
