using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace ConfigServer.Domain.Audit
{
    /// <summary>
    /// File-backed audit log: one JSON object per line (camelCase, UTF-8 without BOM, LF), append-only, rotated by size
    /// (path, path.1 ... path.{maxFiles-1}, oldest dropped). Single process per file, in-process lock.
    /// Security: a line holds only the <see cref="AuditEntry"/> fields (who, route, app, environment, file, changed keys,
    /// outcome) and never configuration values, secrets, tokens or request bodies; nothing else is ever written.
    /// <see cref="AppendAsync"/> never throws for I/O failures: the entry is dropped and <see cref="DroppedCount"/> grows.
    /// </summary>
    public sealed class JsonlAuditLog : IAuditLog
    {
        private const FileShare SharedAccess = FileShare.ReadWrite | FileShare.Delete;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
        };

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private readonly string _path;
        private readonly long _maxBytesPerFile;
        private readonly int _maxFiles;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private long _dropped;
        private readonly Action<Exception> _onError;

        public JsonlAuditLog(string path, long maxBytesPerFile = 10 * 1024 * 1024, int maxFiles = 5, Action<Exception> onError = null)
        {
            _onError = onError;
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("An audit log path is required.", nameof(path));
            if (maxBytesPerFile < 1024)
                throw new ArgumentOutOfRangeException(nameof(maxBytesPerFile), maxBytesPerFile, "Must be at least 1024 bytes.");
            if (maxFiles < 1)
                throw new ArgumentOutOfRangeException(nameof(maxFiles), maxFiles, "Must be at least 1.");

            _path = Path.GetFullPath(path);
            _maxBytesPerFile = maxBytesPerFile;
            _maxFiles = maxFiles;
        }

        /// <summary>Entries that could not be written (I/O failure) and were dropped.</summary>
        public long DroppedCount => Interlocked.Read(ref _dropped);

        public async Task AppendAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (entry == null)
                throw new ArgumentNullException(nameof(entry));

            var line = Utf8NoBom.GetBytes(JsonSerializer.Serialize(entry, JsonOptions) + "\n");

            // The write itself ignores cancellation: an audited request must not lose its entry because it was aborted.
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                RotateIfNeeded(line.Length);
                using var stream = new FileStream(_path, AppendOptions());
                await stream.WriteAsync(line, CancellationToken.None).ConfigureAwait(false);
                await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                try { _onError?.Invoke(ex); } catch { /* the callback must not matter either */ }
                // Audit failures (disk full, permissions, locked file) must never break the request: drop the entry.
                Interlocked.Increment(ref _dropped);
            }
            finally
            {
                _gate.Release();
            }
        }

        public Task<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            if (query == null)
                throw new ArgumentNullException(nameof(query));

            var limit = InMemoryAuditLog.ClampLimit(query.Limit);
            var result = new List<AuditEntry>(Math.Min(limit, 64));

            for (var index = 0; index < _maxFiles && result.Count < limit; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var lines = ReadLines(FilePath(index));
                for (var i = lines.Length - 1; i >= 0 && result.Count < limit; i--)
                {
                    var entry = TryParse(lines[i]);
                    if (entry != null && InMemoryAuditLog.Matches(query, entry))
                        result.Add(entry);
                }
            }

            return Task.FromResult<IReadOnlyList<AuditEntry>>(result);
        }

        private string FilePath(int index) => index == 0 ? _path : _path + "." + index;

        private void RotateIfNeeded(int incomingBytes)
        {
            var current = new FileInfo(_path);
            if (!current.Exists || current.Length == 0 || current.Length + incomingBytes <= _maxBytesPerFile)
                return;

            var oldest = FilePath(_maxFiles - 1);
            if (File.Exists(oldest))
                File.Delete(oldest);
            for (var index = _maxFiles - 2; index >= 0; index--)
            {
                var source = FilePath(index);
                if (File.Exists(source))
                    File.Move(source, FilePath(index + 1));
            }
        }

        private static FileStreamOptions AppendOptions()
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.Append,
                Access = FileAccess.Write,
                Share = SharedAccess,
                Options = FileOptions.Asynchronous,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            return options;
        }

        private static string[] ReadLines(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, SharedAccess);
                using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd().Split('\n');
            }
            catch (FileNotFoundException)
            {
                return Array.Empty<string>();
            }
            catch (DirectoryNotFoundException)
            {
                return Array.Empty<string>();
            }
        }

        private static AuditEntry TryParse(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return null;
            try
            {
                return JsonSerializer.Deserialize<AuditEntry>(line, JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
