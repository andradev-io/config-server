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
    /// <see cref="AppendAsync"/> never throws for I/O failures: the entry is dropped, <see cref="DroppedCount"/> grows and
    /// the optional onError callback is told. A torn last line is terminated before the next entry is appended.
    /// <see cref="QueryAsync"/> reads under the same lock as appends (no rotation mid-query) and skips unreadable files.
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

        private static readonly byte[] LineFeed = { (byte)'\n' };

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
                // A torn last line (crash or full disk mid-write) must not swallow this entry: terminate it first.
                var bytes = EndsWithLineFeedOrIsEmpty(_path) ? line : Prepend(LineFeed, line);
                using var stream = new FileStream(_path, AppendOptions());
                await stream.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Audit failures (disk full, permissions, locked file) must never break the request: drop the entry.
                Interlocked.Increment(ref _dropped);
                try { _onError?.Invoke(ex); } catch { /* the callback must not matter either */ }
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
        {
            if (query == null)
                throw new ArgumentNullException(nameof(query));

            var limit = InMemoryAuditLog.ClampLimit(query.Limit);
            var result = new List<AuditEntry>(Math.Min(limit, 64));

            // Same gate as AppendAsync: a rotation cannot run between reading file N and N+1 (no duplicates, no file
            // vanishing mid-open).
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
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
            }
            finally
            {
                _gate.Release();
            }

            return result;
        }

        private string FilePath(int index) => index == 0 ? _path : _path + "." + index;

        /// <summary>True when the file is missing, empty or its last byte is LF.</summary>
        private static bool EndsWithLineFeedOrIsEmpty(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, SharedAccess);
                if (stream.Length == 0)
                    return true;
                stream.Seek(-1, SeekOrigin.End);
                return stream.ReadByte() == '\n';
            }
            catch (FileNotFoundException)
            {
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                return true;
            }
        }

        private static byte[] Prepend(byte[] head, byte[] tail)
        {
            var bytes = new byte[head.Length + tail.Length];
            head.CopyTo(bytes, 0);
            tail.CopyTo(bytes, head.Length);
            return bytes;
        }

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
            // Missing (FileNotFound/DirectoryNotFound are IOExceptions), locked by another process, or a directory at the
            // path: an unreadable file reads as empty so a query returns what can be read instead of failing.
            catch (IOException)
            {
                return Array.Empty<string>();
            }
            catch (UnauthorizedAccessException)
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
