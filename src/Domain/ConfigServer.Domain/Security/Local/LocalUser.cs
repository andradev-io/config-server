using System;
using System.Collections.Generic;
using System.Linq;

namespace ConfigServer.Domain.Security.Local
{
    /// <summary>
    /// A user of the built-in authentication (Auth:Mode=Local). Only the password hash is kept.
    /// <see cref="Roles"/> are config role strings (config:&lt;read|write|admin&gt;[:&lt;app&gt;[:&lt;env&gt;]]), read from the store on every request.
    /// </summary>
    public sealed record LocalUser
    {
        public string Username { get; init; }

        public string DisplayName { get; init; }

        /// <summary><see cref="PasswordHasher"/> format.</summary>
        public string PasswordHash { get; init; }

        public IReadOnlyList<string> Roles { get; init; } = Array.Empty<string>();

        public DateTimeOffset CreatedAt { get; init; }

        public DateTimeOffset? PasswordChangedAt { get; init; }

        public DateTimeOffset? LastLoginAt { get; init; }

        /// <summary>A disabled user cannot sign in and existing tokens stop working at the next request.</summary>
        public DateTimeOffset? DisabledAt { get; init; }

        public bool IsDisabled => DisabledAt != null;

        /// <summary>True when the user holds a global config:admin role.</summary>
        public bool IsGlobalAdmin => AccessGrants.FromRoles(Roles ?? Array.Empty<string>()).HasGlobal(AccessPermission.Admin);
    }

    /// <summary>Invalid request for the local user store (maps to HTTP 400).</summary>
    public sealed class LocalUserValidationException : Exception
    {
        public LocalUserValidationException(string message) : base(message)
        {
        }
    }

    /// <summary>Unknown user (maps to HTTP 404).</summary>
    public sealed class LocalUserNotFoundException : Exception
    {
        public LocalUserNotFoundException(string username) : base($"User '{username}' does not exist.")
        {
        }
    }

    /// <summary>The user already exists (maps to HTTP 409).</summary>
    public sealed class LocalUserConflictException : Exception
    {
        public LocalUserConflictException(string message) : base(message)
        {
        }
    }

    internal static class RoleList
    {
        /// <summary>Validated role strings as typed (trimmed), de-duplicated by meaning; throws on invalid input.</summary>
        public static IReadOnlyList<string> Normalize(IEnumerable<string> roles)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in roles ?? Enumerable.Empty<string>())
            {
                var role = raw?.Trim();
                if (string.IsNullOrEmpty(role)) continue;
                var status = AccessGrants.ParseRole(role, out var grant, out var reason);
                if (status != RoleParseStatus.Valid)
                    throw new LocalUserValidationException($"Role '{role}' is not valid: {reason ?? "use config:<read|write|admin>[:<app>[:<env>]]"}.");
                if (seen.Add(grant.ToRole())) result.Add(role);
            }
            return result;
        }
    }
}
