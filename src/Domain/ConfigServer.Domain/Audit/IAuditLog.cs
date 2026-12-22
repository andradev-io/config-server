using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ConfigServer.Domain.Audit
{
    /// <summary>Append-only record of who did what. Implementations must never throw from <see cref="AppendAsync"/> for I/O problems the caller cannot fix (log and drop).</summary>
    public interface IAuditLog
    {
        Task AppendAsync(AuditEntry entry, CancellationToken cancellationToken = default);

        /// <summary>Entries matching the query, newest first, at most <see cref="AuditQuery.Limit"/> (clamped to 1..500).</summary>
        Task<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default);
    }
}
