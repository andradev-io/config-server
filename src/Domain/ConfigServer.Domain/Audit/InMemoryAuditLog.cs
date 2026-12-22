using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ConfigServer.Domain.Audit
{
    /// <summary>For tests and as the filter reference: keeps entries in memory. Its <see cref="Matches"/> defines the query semantics.</summary>
    public sealed class InMemoryAuditLog : IAuditLog
    {
        private readonly object _gate = new object();
        private readonly List<AuditEntry> _entries = new List<AuditEntry>();

        public IReadOnlyList<AuditEntry> Entries
        {
            get { lock (_gate) return _entries.ToList(); }
        }

        public Task AppendAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            lock (_gate) _entries.Add(entry);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            lock (_gate)
                return Task.FromResult<IReadOnlyList<AuditEntry>>(_entries.AsEnumerable().Reverse().Where(e => Matches(query, e)).Take(ClampLimit(query.Limit)).ToList());
        }

        public static int ClampLimit(int limit) => Math.Clamp(limit <= 0 ? 100 : limit, 1, 500);

        public static bool Matches(AuditQuery q, AuditEntry e)
            => (q.From == null || e.At >= q.From)
               && (q.To == null || e.At <= q.To)
               && (string.IsNullOrEmpty(q.Actor) || string.Equals(e.Actor, q.Actor, StringComparison.OrdinalIgnoreCase))
               && (string.IsNullOrEmpty(q.App) || string.Equals(e.App, q.App, StringComparison.Ordinal))
               && (string.IsNullOrEmpty(q.Environment) || string.Equals(e.Environment, q.Environment, StringComparison.OrdinalIgnoreCase))
               && (string.IsNullOrEmpty(q.Outcome) || string.Equals(e.Outcome, q.Outcome, StringComparison.OrdinalIgnoreCase))
               && (string.IsNullOrEmpty(q.Action) || ((e.Method ?? "") + " " + (e.Action ?? "")).IndexOf(q.Action, StringComparison.OrdinalIgnoreCase) >= 0);
    }
}
