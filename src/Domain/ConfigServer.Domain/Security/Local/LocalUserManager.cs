using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ConfigServer.Domain.Security.Local
{
    /// <summary>Create, authenticate and maintain the built-in users on top of an <see cref="ILocalUserStore"/>.</summary>
    public sealed class LocalUserManager
    {
        public const int MinPasswordLength = 10;
        public const int MaxPasswordLength = 128;
        public const int MaxDisplayNameLength = 100;

        private static readonly Regex UsernamePattern = new Regex("^[a-z0-9][a-z0-9._@-]{0,63}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly ILocalUserStore _store;
        private readonly TimeProvider _time;

        public LocalUserManager(ILocalUserStore store, TimeProvider time = null)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _time = time ?? TimeProvider.System;
        }

        public Task<IReadOnlyList<LocalUser>> ListAsync(CancellationToken cancellationToken = default) => _store.ListAsync(cancellationToken);

        public Task<LocalUser> GetAsync(string username, CancellationToken cancellationToken = default)
            => string.IsNullOrWhiteSpace(username) ? Task.FromResult<LocalUser>(null) : _store.GetAsync(username.Trim(), cancellationToken);

        public async Task<LocalUser> CreateAsync(string username, string password, IEnumerable<string> roles, string displayName = null, CancellationToken cancellationToken = default)
        {
            var name = NormalizeUsername(username);
            ValidatePassword(password);
            var user = new LocalUser
            {
                Username = name,
                DisplayName = NormalizeDisplayName(displayName),
                PasswordHash = PasswordHasher.Hash(password),
                Roles = RoleList.Normalize(roles),
                CreatedAt = _time.GetUtcNow(),
                PasswordChangedAt = _time.GetUtcNow()
            };
            await _store.AddAsync(user, cancellationToken);
            return user;
        }

        /// <summary>The user when the password is right and the account is enabled; otherwise null (same work either way).</summary>
        public async Task<LocalUser> AuthenticateAsync(string username, string password, CancellationToken cancellationToken = default)
        {
            var user = string.IsNullOrWhiteSpace(username) || password == null || password.Length > MaxPasswordLength
                ? null
                : await _store.GetAsync(username.Trim(), cancellationToken);
            if (user == null)
            {
                PasswordHasher.VerifyDummy(password ?? string.Empty);
                return null;
            }
            if (!PasswordHasher.Verify(password, user.PasswordHash) || user.IsDisabled) return null;

            var now = _time.GetUtcNow();
            try
            {
                return await _store.UpdateAsync(user.Username, (current, _) => current with { LastLoginAt = now }, cancellationToken);
            }
            catch (LocalUserNotFoundException)
            {
                return null;
            }
        }

        /// <summary>The user changes their own password; the current one must match.</summary>
        public async Task ChangePasswordAsync(string username, string currentPassword, string newPassword, CancellationToken cancellationToken = default)
        {
            ValidatePassword(newPassword);
            var user = await _store.GetAsync(username ?? string.Empty, cancellationToken) ?? throw new LocalUserNotFoundException(username);
            if (!PasswordHasher.Verify(currentPassword ?? string.Empty, user.PasswordHash))
                throw new LocalUserValidationException("The current password is not correct.");
            await SetPasswordAsync(user.Username, newPassword, cancellationToken);
        }

        /// <summary>Administrator sets a new password without knowing the old one.</summary>
        public async Task SetPasswordAsync(string username, string newPassword, CancellationToken cancellationToken = default)
        {
            ValidatePassword(newPassword);
            var hash = PasswordHasher.Hash(newPassword);
            var now = _time.GetUtcNow();
            await _store.UpdateAsync(username, (current, _) => current with { PasswordHash = hash, PasswordChangedAt = now }, cancellationToken);
        }

        /// <summary>Changes the given fields only (null = unchanged). Refuses to leave the server without an enabled administrator.</summary>
        public Task<LocalUser> UpdateAsync(string username, IEnumerable<string> roles, bool? disabled, string displayName, bool setDisplayName = false, CancellationToken cancellationToken = default)
        {
            var newRoles = roles == null ? null : RoleList.Normalize(roles);
            var name = setDisplayName ? NormalizeDisplayName(displayName) : null;
            var now = _time.GetUtcNow();
            return _store.UpdateAsync(username, (current, all) =>
            {
                var updated = current with
                {
                    Roles = newRoles ?? current.Roles,
                    DisplayName = setDisplayName ? name : current.DisplayName,
                    DisabledAt = disabled == null ? current.DisabledAt : disabled.Value ? current.DisabledAt ?? now : null
                };
                EnsureAdminRemains(all, current, updated);
                return updated;
            }, cancellationToken);
        }

        public Task<bool> DeleteAsync(string username, CancellationToken cancellationToken = default)
            => _store.DeleteAsync(username, (current, all) => EnsureAdminRemains(all, current, null), cancellationToken);

        /// <summary>Number of users; used to seed the first administrator.</summary>
        public async Task<int> CountAsync(CancellationToken cancellationToken = default) => (await _store.ListAsync(cancellationToken)).Count;

        public static string NormalizeUsername(string username)
        {
            var name = username?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(name) || !UsernamePattern.IsMatch(name))
                throw new LocalUserValidationException("Username must be 1-64 characters: lowercase letters, digits, '.', '_', '-' or '@', starting with a letter or digit.");
            return name;
        }

        public static void ValidatePassword(string password)
        {
            if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
                throw new LocalUserValidationException($"Password must be at least {MinPasswordLength} characters.");
            if (password.Length > MaxPasswordLength)
                throw new LocalUserValidationException($"Password must be at most {MaxPasswordLength} characters.");
        }

        private static string NormalizeDisplayName(string displayName)
        {
            var name = displayName?.Trim();
            if (string.IsNullOrEmpty(name)) return null;
            if (name.Length > MaxDisplayNameLength) throw new LocalUserValidationException($"Display name must be at most {MaxDisplayNameLength} characters.");
            return name;
        }

        /// <summary>The change from <paramref name="before"/> to <paramref name="after"/> (null = deleted) must keep one enabled global admin.</summary>
        private static void EnsureAdminRemains(IReadOnlyList<LocalUser> all, LocalUser before, LocalUser after)
        {
            var wasActiveAdmin = before.IsGlobalAdmin && !before.IsDisabled;
            var staysActiveAdmin = after != null && after.IsGlobalAdmin && !after.IsDisabled;
            if (!wasActiveAdmin || staysActiveAdmin) return;
            var others = all.Count(u => !string.Equals(u.Username, before.Username, StringComparison.OrdinalIgnoreCase) && u.IsGlobalAdmin && !u.IsDisabled);
            if (others == 0)
                throw new LocalUserValidationException("At least one enabled user with the global config:admin role must remain.");
        }
    }
}
