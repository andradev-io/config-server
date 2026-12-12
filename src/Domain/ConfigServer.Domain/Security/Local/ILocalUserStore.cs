using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ConfigServer.Domain.Security.Local
{
    /// <summary>Storage of the built-in users. Usernames are case-insensitive.</summary>
    public interface ILocalUserStore
    {
        Task<IReadOnlyList<LocalUser>> ListAsync(CancellationToken cancellationToken = default);

        /// <summary>Null when the user does not exist.</summary>
        Task<LocalUser> GetAsync(string username, CancellationToken cancellationToken = default);

        /// <summary>Throws <see cref="LocalUserConflictException"/> when the username is taken.</summary>
        Task AddAsync(LocalUser user, CancellationToken cancellationToken = default);

        /// <summary>
        /// Atomic read-modify-write of one user. <paramref name="update"/> may throw to abort; it receives all users so it can
        /// enforce cross-user rules (for example "keep one administrator"). Throws <see cref="LocalUserNotFoundException"/>.
        /// </summary>
        Task<LocalUser> UpdateAsync(string username, Func<LocalUser, IReadOnlyList<LocalUser>, LocalUser> update, CancellationToken cancellationToken = default);

        /// <summary>Same atomicity as <see cref="UpdateAsync"/>; <paramref name="check"/> may throw to refuse. False when the user did not exist.</summary>
        Task<bool> DeleteAsync(string username, Action<LocalUser, IReadOnlyList<LocalUser>> check = null, CancellationToken cancellationToken = default);
    }
}
