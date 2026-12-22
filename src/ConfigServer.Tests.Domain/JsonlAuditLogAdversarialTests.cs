using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ConfigServer.Domain.Audit;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ConfigServer.Tests.Domain
{
    /// <summary>
    /// Adversarial tests of <see cref="JsonlAuditLog"/>. Tests with a "Regression" description guard defects that were found
    /// by these tests and fixed.
    /// </summary>
    [TestClass]
    public class JsonlAuditLogAdversarialTests
    {
        private static readonly DateTimeOffset T0 = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        private string _dir;
        private string _path;

        [TestInitialize]
        public void Setup()
        {
            _dir = Path.Combine(Path.GetTempPath(), "jsonl-audit-adv-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _path = Path.Combine(_dir, "audit.jsonl");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        /// <summary>Every entry serializes to the same length (fixed time, 3-digit detail).</summary>
        private static AuditEntry Fixed(int i) => new AuditEntry
        {
            At = T0, Actor = "alice", Method = "PUT", Action = "api/apps/{app}/files/{fileName}", App = "web", Status = 204, Outcome = "ok",
            Detail = "n" + i.ToString("D3")
        };

        private static async Task<Exception> Capture(Func<Task> action)
        {
            try { await action(); return null; }
            catch (Exception ex) { return ex; }
        }

        [TestMethod]
        [Description("Regression: a torn last line (crash or full disk mid-write) swallowed the next entry by appending it to the same line.")]
        public async Task Append_after_a_torn_last_line_keeps_the_new_entry()
        {
            var log = new JsonlAuditLog(_path);
            await log.AppendAsync(Fixed(0));
            File.AppendAllText(_path, "{\"at\":\"2026-01-02T03:04:05+00:00\",\"actor\":\"al");

            await log.AppendAsync(Fixed(1));

            var details = (await log.QueryAsync(new AuditQuery { Limit = 500 })).Select(e => e.Detail).ToArray();
            CollectionAssert.AreEqual(new[] { "n001", "n000" }, details);
        }

        [TestMethod]
        [Description("Regression: QueryAsync only tolerated missing files; a directory at the path threw UnauthorizedAccessException (500 in the API).")]
        public async Task Query_when_the_path_is_a_directory_returns_empty_instead_of_throwing()
        {
            Directory.CreateDirectory(_path);
            var log = new JsonlAuditLog(_path);
            await log.AppendAsync(Fixed(0));
            Assert.AreEqual(1L, log.DroppedCount);

            IReadOnlyList<AuditEntry> result = null;
            var error = await Capture(async () => result = await log.QueryAsync(new AuditQuery()));

            Assert.IsNull(error, $"QueryAsync threw {error?.GetType().Name}: {error?.Message}");
            Assert.IsEmpty(result);
        }

        [TestMethod]
        [Description("Regression (Windows; on Unix FileShare.None is advisory): a file held without sharing by another process made QueryAsync throw IOException.")]
        public async Task Query_while_another_process_locks_the_file_does_not_throw()
        {
            var log = new JsonlAuditLog(_path);
            await log.AppendAsync(Fixed(0));
            using var locker = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

            var appendError = await Capture(() => log.AppendAsync(Fixed(1)));
            var queryError = await Capture(() => log.QueryAsync(new AuditQuery()));

            Assert.IsNull(appendError, "append must never throw");
            Assert.IsNull(queryError, $"QueryAsync threw {queryError?.GetType().Name}: {queryError?.Message}");
        }

        [TestMethod]
        public async Task Lone_surrogates_and_control_characters_never_throw_and_keep_one_line_per_entry()
        {
            var log = new JsonlAuditLog(_path);
            var entry = new AuditEntry
            {
                At = T0,
                Actor = "a\uD800b",
                Client = "\uDC00",
                Changes = new[] { "dev:\uD83D", "x\n\r\u2028\u0085" },
                Detail = "\u0000\u001b[31m",
                Status = 200,
                Outcome = "ok"
            };

            var error = await Capture(() => log.AppendAsync(entry));

            Assert.IsNull(error, $"AppendAsync threw {error?.GetType().Name}: {error?.Message}");
            var text = File.ReadAllText(_path);
            var lines = text.Split('\n');
            Assert.HasCount(2, lines, text);
            Assert.AreEqual("", lines[1]);
            using var doc = JsonDocument.Parse(lines[0]);
            Assert.HasCount(1, await log.QueryAsync(new AuditQuery()));
        }

        /// <summary>Runs <paramref name="total"/> concurrent appends while 4 readers query in a loop; returns the readers' problems.</summary>
        private static async Task<List<string>> AppendWhileQuerying(JsonlAuditLog log, int total, bool reportDuplicates)
        {
            var problems = new ConcurrentBag<string>();
            using var stop = new CancellationTokenSource();
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        var result = await log.QueryAsync(new AuditQuery { Limit = 500 });
                        var duplicates = result.GroupBy(e => e.Detail).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
                        if (reportDuplicates && duplicates.Count > 0) problems.Add("one query returned duplicates: " + string.Join(",", duplicates.Take(5)));
                    }
                    catch (Exception ex)
                    {
                        problems.Add($"{ex.GetType().Name}: {ex.Message}");
                    }
                }
            })).ToArray();

            await Task.WhenAll(Enumerable.Range(0, total).Select(i => Task.Run(() => log.AppendAsync(Fixed(i)))));
            stop.Cancel();
            await Task.WhenAll(readers);
            return problems.ToList();
        }

        [TestMethod]
        [Description("Regression (race, reproduced on every run before the fix): QueryAsync read the files without the lock, so a rotation between "
            + "reading file N and N+1 returned the same entries twice; on Windows opening a file that rotation was deleting also threw UnauthorizedAccessException.")]
        public async Task Queries_during_rotation_never_throw_or_return_the_same_entry_twice()
        {
            var log = new JsonlAuditLog(_path, maxBytesPerFile: 1024, maxFiles: 3);

            var problems = await AppendWhileQuerying(log, 400, reportDuplicates: true);

            Assert.IsEmpty(problems, string.Join("\n", problems.Distinct().Take(10)));
        }

        [TestMethod]
        public async Task Concurrent_appends_while_querying_and_rotating_lose_or_duplicate_nothing_on_disk()
        {
            const int total = 400;
            var log = new JsonlAuditLog(_path, maxBytesPerFile: 1024, maxFiles: 3);

            // Reader failures are covered by Queries_during_rotation_never_throw_or_return_the_same_entry_twice.
            await AppendWhileQuerying(log, total, reportDuplicates: false);

            Assert.AreEqual(0L, log.DroppedCount, "entries dropped while readers held the files open");
            var files = Directory.GetFiles(_dir);
            Assert.IsLessThanOrEqualTo(3, files.Length);
            var lineLength = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(Fixed(0), new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
            })) + 1;
            var perFile = 1024 / lineLength;
            var expected = ((total - 1) % perFile) + 1 + 2 * perFile;
            var retained = await log.QueryAsync(new AuditQuery { Limit = 500 });
            Assert.HasCount(expected, retained, $"line {lineLength} bytes, {perFile} per file");
            Assert.HasCount(retained.Count, retained.Select(e => e.Detail).Distinct());
            var onDisk = files.Sum(f => File.ReadAllText(f).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            Assert.AreEqual(expected, onDisk);
        }

        [TestMethod]
        public async Task Entry_larger_than_MaxBytes_is_written_alone_and_the_file_count_stays_bounded()
        {
            var log = new JsonlAuditLog(_path, maxBytesPerFile: 1024, maxFiles: 2);
            var big = new AuditEntry { At = T0, Status = 200, Outcome = "ok", Changes = Enumerable.Range(0, 50).Select(_ => "dev:" + new string('\u00e9', 196)).ToList() };

            for (var i = 0; i < 5; i++) await log.AppendAsync(big with { Detail = "big" + i });

            var files = Directory.GetFiles(_dir);
            Assert.HasCount(2, files);
            foreach (var file in files) Assert.HasCount(1, File.ReadAllText(file).Split('\n', StringSplitOptions.RemoveEmptyEntries), file);
            CollectionAssert.AreEqual(new[] { "big4", "big3" }, (await log.QueryAsync(new AuditQuery())).Select(e => e.Detail).ToArray());
            Assert.IsGreaterThan(1024L, files.Max(f => new FileInfo(f).Length), "documents that one entry can exceed MaxBytes (bound is max(MaxBytes, entry))");
        }

        [TestMethod]
        public async Task Rotation_survives_a_reader_holding_the_oldest_file_open()
        {
            var log = new JsonlAuditLog(_path, maxBytesPerFile: 1024, maxFiles: 2);
            for (var i = 0; i < 30; i++) await log.AppendAsync(Fixed(i));
            Assert.IsTrue(File.Exists(_path + ".1"));

            using (new FileStream(_path + ".1", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                for (var i = 30; i < 60; i++) await log.AppendAsync(Fixed(i));
            }

            Assert.AreEqual(0L, log.DroppedCount, "rotation failed while the oldest file was open for reading");
            Assert.AreEqual("n059", (await log.QueryAsync(new AuditQuery { Limit = 1 })).Single().Detail);
        }

        [TestMethod]
        public async Task Torn_last_line_followed_by_a_rotation_starts_the_new_file_without_a_blank_line()
        {
            var log = new JsonlAuditLog(_path, maxBytesPerFile: 1024, maxFiles: 2);
            File.WriteAllText(_path, "{\"at\":\"2026-01-02T03:04:05+00:00\",\"detail\":\"" + new string('x', 1000));

            await log.AppendAsync(Fixed(0));

            Assert.AreEqual(0L, log.DroppedCount);
            var current = File.ReadAllText(_path);
            Assert.StartsWith("{", current, "the rotated-in file is empty, so no separator is written first");
            Assert.HasCount(1, current.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            Assert.EndsWith("x", File.ReadAllText(_path + ".1"), "the rotated torn file is left as is");
            CollectionAssert.AreEqual(new[] { "n000" }, (await log.QueryAsync(new AuditQuery())).Select(e => e.Detail).ToArray());
        }

        [TestMethod]
        public async Task Failed_append_calls_onError_with_the_exception()
        {
            Directory.CreateDirectory(_path);
            var errors = new ConcurrentBag<Exception>();
            var log = new JsonlAuditLog(_path, onError: errors.Add);

            await log.AppendAsync(Fixed(0));

            Assert.AreEqual(1L, log.DroppedCount);
            Assert.HasCount(1, errors);
            Assert.IsNotNull(errors.Single());
        }

        [TestMethod]
        public async Task An_exception_thrown_by_onError_does_not_escape_AppendAsync()
        {
            Directory.CreateDirectory(_path);
            var calls = 0;
            var log = new JsonlAuditLog(_path, onError: _ => { calls++; throw new InvalidOperationException("callback failure"); });

            var error = await Capture(() => log.AppendAsync(Fixed(0)));
            var second = await Capture(() => log.AppendAsync(Fixed(1)));

            Assert.IsNull(error, $"AppendAsync threw {error?.GetType().Name}: {error?.Message}");
            Assert.IsNull(second, "the gate is released after a throwing callback");
            Assert.AreEqual(2, calls);
            Assert.AreEqual(2L, log.DroppedCount);
        }

        [TestMethod]
        public async Task Successful_append_does_not_call_onError()
        {
            var calls = 0;
            var log = new JsonlAuditLog(_path, onError: _ => calls++);

            await log.AppendAsync(Fixed(0));

            Assert.AreEqual(0, calls);
            Assert.AreEqual(0L, log.DroppedCount);
        }

        [TestMethod]
        public async Task Query_honours_cancellation_while_waiting_for_the_lock()
        {
            var log = new JsonlAuditLog(_path);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var error = await Capture(() => log.QueryAsync(new AuditQuery(), cts.Token));

            Assert.IsInstanceOfType<OperationCanceledException>(error);
        }
    }
}
