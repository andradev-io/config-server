using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using ConfigServer.Domain.Audit;
using Microsoft.AspNetCore.Http;

namespace ConfigServer.Application.Api.Audit
{
    /// <summary>
    /// Caps the audit entries of requests without an authenticated caller (401s, failed sign-ins), so anonymous traffic
    /// cannot push real entries out of the rotated files: at most <see cref="Limit"/> per rolling <see cref="Window"/> across
    /// the process. Further ones are counted, not written; once the minute that started with the first of them has passed,
    /// one summary entry (outcome unauthenticated, detail "N more unauthenticated requests not recorded") is handed out by
    /// <see cref="TakeDueSummary"/>, which the middleware calls on every request.
    /// State is bounded (at most <see cref="Limit"/> timestamps and two counters) and guarded by a lock.
    /// </summary>
    public sealed class UnauthenticatedAuditBudget
    {
        public const int DefaultLimit = 60;
        public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

        private readonly object _lock = new object();
        private readonly Queue<DateTimeOffset> _recent;
        private readonly TimeProvider _time;
        private long _suppressed;
        private DateTimeOffset _suppressedSince;

        public UnauthenticatedAuditBudget(TimeProvider time = null, int limit = DefaultLimit)
        {
            if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit), limit, "Must be at least 1.");
            _time = time ?? TimeProvider.System;
            Limit = limit;
            _recent = new Queue<DateTimeOffset>(limit);
        }

        public int Limit { get; }

        /// <summary>Requests not recorded since the last summary.</summary>
        public long Suppressed => Interlocked.Read(ref _suppressed);

        /// <summary>True when this unauthenticated entry may be written; false when the budget is spent (it is counted instead).</summary>
        public bool TryConsume()
        {
            var now = _time.GetUtcNow();
            lock (_lock)
            {
                while (_recent.Count > 0 && now - _recent.Peek() >= Window) _recent.Dequeue();
                if (_recent.Count < Limit)
                {
                    _recent.Enqueue(now);
                    return true;
                }
                if (Interlocked.Increment(ref _suppressed) == 1) _suppressedSince = now;
                return false;
            }
        }

        /// <summary>
        /// The summary entry of the requests not recorded, once a full window has passed since the first of them; null
        /// otherwise. At most one summary per window; the count restarts after it.
        /// </summary>
        public AuditEntry TakeDueSummary()
        {
            if (Interlocked.Read(ref _suppressed) == 0) return null;
            var now = _time.GetUtcNow();
            long count;
            lock (_lock)
            {
                if (_suppressed == 0 || now - _suppressedSince < Window) return null;
                count = _suppressed;
                Interlocked.Exchange(ref _suppressed, 0);
            }
            return new AuditEntry
            {
                At = now,
                Status = StatusCodes.Status401Unauthorized,
                Outcome = AuditMiddleware.OutcomeOf(StatusCodes.Status401Unauthorized),
                Detail = count.ToString(CultureInfo.InvariantCulture) + " more unauthenticated requests not recorded"
            };
        }
    }
}
