using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ConfigServer.Domain.Audit;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ConfigServer.Tests.Domain
{
    [TestClass]
    public class JsonlAuditLogTests
    {
        private static readonly DateTimeOffset T0 = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        private string _dir;
        private string _path;

        [TestInitialize]
        public void Setup()
        {
            _dir = Path.Combine(Path.GetTempPath(), "jsonl-audit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            _path = Path.Combine(_dir, "logs", "audit.jsonl");
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static AuditEntry Entry(int i, string actor = "alice", string app = "billing", string env = "dev", string outcome = "ok",
            string method = "GET", string action = "config/{application}/{environment}")
            => new AuditEntry
            {
                At = T0.AddMinutes(i),
                Actor = actor,
                Method = method,
                Action = action,
                App = app,
                Environment = env,
                Status = 200,
                Outcome = outcome,
                Detail = "n" + i,
            };

        private static async Task<IReadOnlyList<AuditEntry>> All(JsonlAuditLog log) => await log.QueryAsync(new AuditQuery { Limit = 500 });

        [TestMethod]
        public void Constructor_ValidatesArguments()
        {
            Assert.Throws<ArgumentException>(() => new JsonlAuditLog(""));
            Assert.Throws<ArgumentException>(() => new JsonlAuditLog("   "));
            Assert.Throws<ArgumentOutOfRangeException>(() => new JsonlAuditLog("a.jsonl", 1023));
            Assert.Throws<ArgumentOutOfRangeException>(() => new JsonlAuditLog("a.jsonl", 1024, 0));
            _ = new JsonlAuditLog("a.jsonl", 1024, 1);
        }

        [TestMethod]
        public async Task Append_NullEntry_Throws()
        {
            var log = new JsonlAuditLog(_path);
            await Assert.ThrowsAsync<ArgumentNullException>(() => log.AppendAsync(null));
        }

        [TestMethod]
        public async Task RoundTrip_AllFields()
        {
            var log = new JsonlAuditLog(_path);
            var original = new AuditEntry
            {
                At = new DateTimeOffset(2026, 5, 6, 7, 8, 9, 123, TimeSpan.FromHours(-3)),
                Actor = "Alice Ünïcode",
                Via = "oidc",
                ActorId = "key-1",
                Ip = "10.0.0.1",
                Client = "mcp/1.0",
                Method = "PUT",
                Action = "api/apps/{app}/overrides",
                App = "billing",
                Environment = "prod",
                File = "prod.json",
                Status = 409,
                Outcome = "conflict",
                Changes = new[] { "prod:Db:Host", "default:Line\nBreak" },
                Detail = "dryRun",
            };

            await log.AppendAsync(original);
            var back = (await All(log)).Single();

            Assert.AreEqual(original.At, back.At);
            Assert.AreEqual(original.At.Offset, back.At.Offset);
            Assert.AreEqual(original.Actor, back.Actor);
            Assert.AreEqual(original.Via, back.Via);
            Assert.AreEqual(original.ActorId, back.ActorId);
            Assert.AreEqual(original.Ip, back.Ip);
            Assert.AreEqual(original.Client, back.Client);
            Assert.AreEqual(original.Method, back.Method);
            Assert.AreEqual(original.Action, back.Action);
            Assert.AreEqual(original.App, back.App);
            Assert.AreEqual(original.Environment, back.Environment);
            Assert.AreEqual(original.File, back.File);
            Assert.AreEqual(original.Status, back.Status);
            Assert.AreEqual(original.Outcome, back.Outcome);
            CollectionAssert.AreEqual(original.Changes.ToList(), back.Changes.ToList());
            Assert.AreEqual(original.Detail, back.Detail);

            var text = File.ReadAllText(_path);
            Assert.AreEqual(1, text.Count(c => c == '\n'), "one entry is exactly one line");
            Assert.Contains("\"actorId\":", text);
            Assert.Contains("\"at\":\"2026-05-06T07:08:09.123-03:00\"", text);
        }

        [TestMethod]
        public async Task NullProperties_AreOmitted()
        {
            var log = new JsonlAuditLog(_path);
            await log.AppendAsync(new AuditEntry { At = T0, Status = 401, Outcome = "unauthenticated" });
            var text = File.ReadAllText(_path);
            Assert.DoesNotContain("actor", text);
            Assert.DoesNotContain("null", text);
            var back = (await All(log)).Single();
            Assert.IsNull(back.Actor);
            Assert.IsNull(back.Changes);
        }

        [TestMethod]
        public async Task Query_NewestFirst()
        {
            var log = new JsonlAuditLog(_path);
            for (var i = 0; i < 5; i++) await log.AppendAsync(Entry(i));
            var result = await All(log);
            CollectionAssert.AreEqual(new[] { "n4", "n3", "n2", "n1", "n0" }, result.Select(e => e.Detail).ToArray());
        }

        [TestMethod]
        public async Task Filters_AgreeWithInMemoryLog()
        {
            var log = new JsonlAuditLog(_path);
            var memory = new InMemoryAuditLog();
            var actors = new[] { "alice", "Bob", "carol" };
            var apps = new[] { "billing", "Billing", "shop" };
            var envs = new[] { "dev", "PROD", "qa" };
            var outcomes = new[] { "ok", "denied", "error" };
            var methods = new[] { "GET", "PUT", "DELETE" };
            var actions = new[] { "config/{application}/{environment}", "api/apps/{app}/overrides", "api/keys" };
            for (var i = 0; i < 40; i++)
            {
                var e = Entry(i, actors[i % 3], apps[(i / 3) % 3], envs[(i / 2) % 3], outcomes[(i / 5) % 3], methods[(i / 7) % 3], actions[(i / 4) % 3]);
                await log.AppendAsync(e);
                await memory.AppendAsync(e);
            }

            var queries = new[]
            {
                new AuditQuery(),
                new AuditQuery { Actor = "BOB" },
                new AuditQuery { App = "billing" },
                new AuditQuery { App = "Billing" },
                new AuditQuery { Environment = "prod" },
                new AuditQuery { Outcome = "DENIED" },
                new AuditQuery { Action = "overrides" },
                new AuditQuery { Action = "put api/apps" },
                new AuditQuery { From = T0.AddMinutes(10), To = T0.AddMinutes(20) },
                new AuditQuery { Actor = "alice", Environment = "dev", Limit = 3 },
                new AuditQuery { Actor = "nobody" },
            };
            foreach (var q in queries)
            {
                var expected = (await memory.QueryAsync(q)).Select(e => e.Detail).ToArray();
                var actual = (await log.QueryAsync(q)).Select(e => e.Detail).ToArray();
                CollectionAssert.AreEqual(expected, actual, $"query {q}");
            }
        }

        [TestMethod]
        public async Task Limit_IsAppliedAndClamped()
        {
            var log = new JsonlAuditLog(_path);
            for (var i = 0; i < 120; i++) await log.AppendAsync(Entry(i));

            var three = await log.QueryAsync(new AuditQuery { Limit = 3 });
            CollectionAssert.AreEqual(new[] { "n119", "n118", "n117" }, three.Select(e => e.Detail).ToArray());
            Assert.HasCount(100, await log.QueryAsync(new AuditQuery { Limit = 0 }));
            Assert.HasCount(100, await log.QueryAsync(new AuditQuery { Limit = -5 }));
            Assert.HasCount(120, await log.QueryAsync(new AuditQuery { Limit = 10_000 }));
        }

        [TestMethod]
        public async Task Limit_ClampsAt500()
        {
            var log = new JsonlAuditLog(_path);
            for (var i = 0; i < 510; i++) await log.AppendAsync(Entry(i));
            var result = await log.QueryAsync(new AuditQuery { Limit = 10_000 });
            Assert.HasCount(500, result);
            Assert.AreEqual("n509", result[0].Detail);
        }

        [TestMethod]
        public async Task Rotation_KeepsAtMostMaxFiles_DropsOldest_QuerySpansFilesInOrder()
        {
            var log = new JsonlAuditLog(_path, maxBytesPerFile: 1024, maxFiles: 3);
            var lineLength = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(Entry(10), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })) + 1;
            var perFile = 1024 / lineLength;
            var total = perFile * 6;
            for (var i = 0; i < total; i++) await log.AppendAsync(Entry(i + 10));

            Assert.IsTrue(File.Exists(_path));
            Assert.IsTrue(File.Exists(_path + ".1"));
            Assert.IsTrue(File.Exists(_path + ".2"));
            Assert.IsFalse(File.Exists(_path + ".3"));
            Assert.AreEqual(3, Directory.GetFiles(Path.GetDirectoryName(_path)).Length);
            foreach (var f in Directory.GetFiles(Path.GetDirectoryName(_path)))
                Assert.IsLessThanOrEqualTo(1024L, new FileInfo(f).Length, f);

            var result = await All(log);
            var numbers = result.Select(e => int.Parse(e.Detail.Substring(1))).ToList();
            Assert.AreEqual(total - 1 + 10, numbers[0], "newest entry first");
            for (var i = 1; i < numbers.Count; i++)
                Assert.AreEqual(numbers[i - 1] - 1, numbers[i], "contiguous, newest first, across files");
            Assert.IsGreaterThan(10, numbers[^1], "the oldest entries were dropped");
            Assert.IsGreaterThan(perFile * 2, numbers.Count, "entries from all three files are returned");
        }

        [TestMethod]
        public async Task Rotation_WithSingleFile_StartsOver()
        {
            var log = new JsonlAuditLog(_path, maxBytesPerFile: 1024, maxFiles: 1);
            for (var i = 0; i < 40; i++) await log.AppendAsync(Entry(i));
            Assert.IsFalse(File.Exists(_path + ".1"));
            Assert.IsLessThanOrEqualTo(1024L, new FileInfo(_path).Length);
            Assert.AreEqual("n39", (await All(log))[0].Detail);
        }

        [TestMethod]
        public async Task CorruptLineInTheMiddle_IsSkipped()
        {
            var log = new JsonlAuditLog(_path);
            await log.AppendAsync(Entry(0));
            File.AppendAllText(_path, "{not json at all\n\n   \n[1,2]\n{\"status\":\"abc\"}\n");
            await log.AppendAsync(Entry(1));

            CollectionAssert.AreEqual(new[] { "n1", "n0" }, (await All(log)).Select(e => e.Detail).ToArray());
        }

        [TestMethod]
        public async Task TruncatedLastLine_IsSkipped()
        {
            var log = new JsonlAuditLog(_path);
            await log.AppendAsync(Entry(0));
            await log.AppendAsync(Entry(1));
            File.AppendAllText(_path, "{\"at\":\"2026-01-02T03:04:05+00:00\",\"actor\":\"al");

            CollectionAssert.AreEqual(new[] { "n1", "n0" }, (await All(log)).Select(e => e.Detail).ToArray());
        }

        [TestMethod]
        public async Task MissingFile_GivesEmpty()
        {
            var log = new JsonlAuditLog(_path);
            Assert.IsEmpty(await All(log));
            Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(_path)), "querying does not create anything");
        }

        [TestMethod]
        public async Task Append_ToUnwritableLocation_DoesNotThrow_AndCountsDrop()
        {
            var blocker = Path.Combine(_dir, "blocker");
            File.WriteAllText(blocker, "a file, not a directory");
            var log = new JsonlAuditLog(Path.Combine(blocker, "audit.jsonl"));

            await log.AppendAsync(Entry(0));
            await log.AppendAsync(Entry(1));

            Assert.AreEqual(2L, log.DroppedCount);
            Assert.IsEmpty(await All(log));
        }

        [TestMethod]
        public async Task ConcurrentAppends_AllArriveExactlyOnce()
        {
            var log = new JsonlAuditLog(_path);
            await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(() => log.AppendAsync(Entry(i)))));

            Assert.AreEqual(0L, log.DroppedCount);
            var lines = File.ReadAllText(_path).Split('\n');
            Assert.AreEqual("", lines[^1]);
            var details = lines.Take(lines.Length - 1)
                .Select(l => JsonSerializer.Deserialize<AuditEntry>(l, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }).Detail)
                .OrderBy(d => d, StringComparer.Ordinal).ToArray();
            CollectionAssert.AreEqual(Enumerable.Range(0, 50).Select(i => "n" + i).OrderBy(d => d, StringComparer.Ordinal).ToArray(), details);
            Assert.HasCount(50, await All(log));
        }

        [TestMethod]
        public async Task File_HasNoBom_AndLfOnly()
        {
            var log = new JsonlAuditLog(_path);
            await log.AppendAsync(Entry(0));
            await log.AppendAsync(Entry(1));

            var bytes = File.ReadAllBytes(_path);
            Assert.AreEqual((byte)'{', bytes[0], "no BOM");
            Assert.DoesNotContain((byte)'\r', bytes);
            Assert.AreEqual(2, bytes.Count(b => b == (byte)'\n'));
            Assert.AreEqual((byte)'\n', bytes[^1]);
        }

        [TestMethod]
        public async Task File_IsOwnerOnly_OnUnix()
        {
            if (OperatingSystem.IsWindows())
                return;
            var log = new JsonlAuditLog(_path);
            await log.AppendAsync(Entry(0));
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_path));
        }
    }
}
