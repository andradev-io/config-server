using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using ConfigServer.Domain.Security;
using ConfigServer.Domain.Security.Local;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace ConfigServer.Application.Api.Authentication
{
    /// <summary>Issues and validates the tokens of Auth:Mode=Local (HS256, the server's own key). Roles are not in the token: they come from the user store.</summary>
    public sealed class LocalTokenService
    {
        public const string Issuer = "config-server";
        public const string Audience = "config-server";

        private readonly LocalAuthOptions _options;
        private readonly TimeProvider _time;

        public LocalTokenService(LocalAuthOptions options, string contentRoot, TimeProvider time)
        {
            _options = options;
            _time = time ?? TimeProvider.System;
            Key = new SymmetricSecurityKey(LoadKey(options, contentRoot)) { KeyId = "local" };
        }

        public SymmetricSecurityKey Key { get; }

        public TimeSpan Lifetime => TimeSpan.FromMinutes(_options.TokenLifetimeMinutes);

        public (string Token, DateTimeOffset ExpiresAt) Issue(LocalUser user)
        {
            var now = _time.GetUtcNow();
            var expires = now + Lifetime;
            var descriptor = new SecurityTokenDescriptor
            {
                Issuer = Issuer,
                Audience = Audience,
                NotBefore = now.UtcDateTime,
                Expires = expires.UtcDateTime,
                Subject = new ClaimsIdentity(new[]
                {
                    new Claim("sub", user.Username),
                    new Claim("name", string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName),
                    new Claim("jti", Guid.NewGuid().ToString("N"))
                }),
                SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256)
            };
            return (new JsonWebTokenHandler().CreateToken(descriptor), expires);
        }

        public TokenValidationParameters ValidationParameters(TokenValidationParameters template)
        {
            template.ValidateIssuerSigningKey = true;
            template.IssuerSigningKey = Key;
            template.ValidIssuer = Issuer;
            template.ValidAudience = Audience;
            template.ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 };
            template.ClockSkew = TimeSpan.FromSeconds(30);
            template.NameClaimType = "name";
            template.RoleClaimType = ConfigClaimTypes.Role;
            return template;
        }

        private static byte[] LoadKey(LocalAuthOptions options, string contentRoot)
        {
            if (!string.IsNullOrWhiteSpace(options.SigningKey)) return Convert.FromBase64String(options.SigningKey);

            var path = Path.GetFullPath(options.SigningKeyPath ?? LocalAuthOptions.DefaultSigningKeyPath, contentRoot ?? Directory.GetCurrentDirectory());
            if (File.Exists(path))
            {
                byte[] existing;
                try { existing = Convert.FromBase64String(File.ReadAllText(path).Trim()); }
                catch (FormatException) { throw new InvalidOperationException($"The signing key file '{path}' is not base64. Delete it to create a new key (signs everyone out)."); }
                if (existing.Length < 32) throw new InvalidOperationException($"The signing key file '{path}' holds fewer than 32 bytes.");
                return existing;
            }

            var key = RandomNumberGenerator.GetBytes(48);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var stream = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) stream.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            try
            {
                using var writer = new StreamWriter(path, stream);
                writer.Write(Convert.ToBase64String(key));
            }
            catch (IOException) when (File.Exists(path))
            {
                // another instance created it first: use theirs
                return Convert.FromBase64String(File.ReadAllText(path).Trim());
            }
            return key;
        }
    }

    /// <summary>Counts failed sign-ins per username + client address and locks them out for a while. In memory, one process.</summary>
    public sealed class LoginThrottle
    {
        private sealed class Entry
        {
            public int Failures;
            public DateTimeOffset LockedUntil;
        }

        private readonly ConcurrentDictionary<string, Entry> _entries = new ConcurrentDictionary<string, Entry>(StringComparer.Ordinal);
        private readonly int _maxFailures;
        private readonly TimeSpan _lockout;
        private readonly TimeProvider _time;

        public LoginThrottle(LocalAuthOptions options, TimeProvider time)
        {
            _maxFailures = options.MaxFailedAttempts;
            _lockout = TimeSpan.FromMinutes(options.LockoutMinutes);
            _time = time ?? TimeProvider.System;
        }

        /// <summary>Seconds until the next attempt is allowed, or 0.</summary>
        public int RetryAfterSeconds(string username, string client)
        {
            if (!_entries.TryGetValue(Key(username, client), out var entry)) return 0;
            lock (entry)
            {
                var left = entry.LockedUntil - _time.GetUtcNow();
                return left > TimeSpan.Zero ? (int)Math.Ceiling(left.TotalSeconds) : 0;
            }
        }

        public void Failed(string username, string client)
        {
            var entry = _entries.GetOrAdd(Key(username, client), _ => new Entry());
            lock (entry)
            {
                var now = _time.GetUtcNow();
                if (entry.LockedUntil != default && entry.LockedUntil <= now)
                {
                    entry.Failures = 0;
                    entry.LockedUntil = default;
                }
                entry.Failures++;
                if (entry.Failures >= _maxFailures) entry.LockedUntil = now + _lockout;
            }
            if (_entries.Count > 10_000) Prune();
        }

        public void Succeeded(string username, string client) => _entries.TryRemove(Key(username, client), out _);

        private void Prune()
        {
            var now = _time.GetUtcNow();
            foreach (var pair in _entries.Where(p => p.Value.LockedUntil <= now).ToList()) _entries.TryRemove(pair.Key, out _);
        }

        private static string Key(string username, string client) => (username ?? string.Empty).Trim().ToLowerInvariant() + "|" + client;
    }

    /// <summary>On first start without users, creates the administrator (password from Auth:Local:AdminPassword, else random and logged once).</summary>
    public sealed class LocalUserBootstrap : IHostedService
    {
        private readonly LocalUserManager _users;
        private readonly LocalAuthOptions _options;
        private readonly LocalTokenService _tokens;
        private readonly ILogger<LocalUserBootstrap> _logger;

        public LocalUserBootstrap(LocalUserManager users, AuthOptions options, LocalTokenService tokens, ILogger<LocalUserBootstrap> logger)
        {
            _users = users;
            _options = options.Local;
            _tokens = tokens;
            _logger = logger;
        }

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            _ = _tokens.Key; // creates the signing key now, so a bad path or key fails at startup
            if (await _users.CountAsync(cancellationToken) > 0) return;

            var password = _options.AdminPassword;
            var generated = string.IsNullOrEmpty(password);
            if (generated) password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', 'x').Replace('/', 'y');

            var username = LocalUserManager.NormalizeUsername(_options.AdminUsername);
            await _users.CreateAsync(username, password, new[] { ConfigRoles.Admin }, "Administrator", cancellationToken);
            if (generated)
                _logger.LogWarning(
                    "Created the first administrator '{Username}' with the generated password '{Password}'. It is shown only now: sign in and change it " +
                    "(or set Auth:Local:AdminPassword before the first start).", username, password);
            else
                _logger.LogInformation("Created the first administrator '{Username}' from Auth:Local:AdminPassword.", username);
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
