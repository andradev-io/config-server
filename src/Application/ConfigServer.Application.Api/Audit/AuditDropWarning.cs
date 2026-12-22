using System;
using System.Threading;
using ConfigServer.Domain.Audit;
using Microsoft.Extensions.Logging;

namespace ConfigServer.Application.Api.Audit
{
    /// <summary>
    /// onError callback of <see cref="JsonlAuditLog"/>: a warning with the exception message (never the entry), at most
    /// once per minute; the ones in between are only counted and reported with the next warning.
    /// </summary>
    public sealed class AuditDropWarning
    {
        private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
        private readonly ILogger _logger;
        private readonly TimeProvider _time;
        private long _nextAllowedTicks;
        private long _skipped;

        public AuditDropWarning(ILogger logger, TimeProvider time)
        {
            _logger = logger;
            _time = time;
        }

        public void Report(Exception exception)
        {
            if (_logger == null) return;
            var now = _time.GetUtcNow().UtcTicks;
            var next = Interlocked.Read(ref _nextAllowedTicks);
            if (now < next || Interlocked.CompareExchange(ref _nextAllowedTicks, now + Interval.Ticks, next) != next)
            {
                Interlocked.Increment(ref _skipped);
                return;
            }
            var skipped = Interlocked.Exchange(ref _skipped, 0);
            _logger.LogWarning("An audit entry could not be written and was dropped ({Reason}); {Skipped} more dropped since the last warning. "
                + "Further failures are reported at most once a minute.", exception?.Message, skipped);
        }
    }
}
