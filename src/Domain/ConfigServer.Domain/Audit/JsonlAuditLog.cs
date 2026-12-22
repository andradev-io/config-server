using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ConfigServer.Domain.Audit
{
    /// <summary>
    /// File-backed audit log: one JSON object per line (camelCase, UTF-8, LF), append-only, rotated by size
    /// (path, path.1 ... path.{maxFiles-1}, oldest dropped). Single process per file, in-process lock.
    /// SKELETON: the implementation is package P1.
    /// </summary>
    public sealed class JsonlAuditLog : IAuditLog
    {
        public JsonlAuditLog(string path, long maxBytesPerFile = 10 * 1024 * 1024, int maxFiles = 5)
        {
            throw new NotImplementedException();
        }

        public Task AppendAsync(AuditEntry entry, CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public Task<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
