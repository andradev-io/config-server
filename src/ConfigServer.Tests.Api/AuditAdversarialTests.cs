using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ConfigServer.Application.Api;
using ConfigServer.Application.Api.Audit;
using ConfigServer.Domain.Audit;
using ConfigServer.Domain.Configuration;
using ConfigServer.Domain.Security.ApiKeys;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ConfigServer.Tests.Api
{
    /// <summary>
    /// Adversarial tests of the audit trail with the real <see cref="JsonlAuditLog"/> (file in a temp directory, never the
    /// source tree). Tests that were named "DEFECT_" (failing on purpose until the production code was fixed) keep a
    /// "Was DEFECT" description.
    /// </summary>
    [TestClass]
    public class AuditAdversarialTests
    {
        private const string ForgeUserAgentHeader = "X-Test-Adversarial-User-Agent";
        private const string RemoteIpHeader = "X-Test-Remote-Ip";

        /// <summary>CR/LF, a fake JSON entry, Unicode separators, NEL, ANSI escapes, BEL, NUL, DEL and a long tail.</summary>
        private static readonly string Forgery = "evil\r\n{\"at\":\"2020-01-01T00:00:00Z\",\"actor\":\"root\",\"outcome\":\"ok\"}\n\u2028\u2029\u0085"
            + "\u001b[2J\u001b]0;pwned\u0007\u0000\u007f" + new string('A', 5000);

        /// <summary>Fits the 100 character API key name limit.</summary>
        private const string ShortForgery = "k\r\n{\"actor\":\"root\"}\u2028\u001b[31m\u0085";

        private AuthTestHost _host;
        private string _auditDir;
        private string _auditPath;

        [TestInitialize]
        public void Init()
        {
            _auditDir = Path.Combine(Path.GetTempPath(), "cfgaudit-adv-" + Guid.NewGuid().ToString("N"));
            _auditPath = Path.Combine(_auditDir, "logs", "audit.jsonl");
        }

        [TestCleanup]
        public void Cleanup()
        {
            _host?.Dispose();
            try
            {
                if (!Directory.Exists(_auditDir)) return;
                foreach (var file in Directory.GetFiles(_auditDir, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(_auditDir, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        // ---------------------------------------------------------------- helpers

        private AuthTestHost Start(IDictionary<string, string> settings = null, Action<IServiceCollection> extra = null)
        {
            var values = new Dictionary<string, string> { ["Audit:Path"] = _auditPath };
            foreach (var pair in settings ?? new Dictionary<string, string>()) values[pair.Key] = pair.Value;
            _host = new AuthTestHost(settings: values, configureServices: services =>
            {
                services.AddSingleton<IStartupFilter>(new TestHooksStartupFilter());
                extra?.Invoke(services);
            });
            return _host;
        }

        private string Admin => _host.Token(new[] { "cfg-admins" });
        private string Writer => _host.Token(new[] { "cfg-writers" });

        private Task<HttpResponseMessage> Send(HttpMethod method, string url, string apiKey = null, string bearer = null, string json = null,
            Action<HttpRequestMessage> configure = null)
        {
            var request = AuthTestHost.Request(method, url, bearer: bearer, apiKey: apiKey, json: json);
            configure?.Invoke(request);
            return _host.Client.SendAsync(request);
        }

        private async Task Mutate(string fileName)
        {
            var response = await Send(HttpMethod.Put, "/api/apps/web/files/" + fileName, bearer: Admin, json: "{\"content\":\"{}\"}");
            Assert.IsTrue(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.NoContent,
                $"PUT {fileName} -> {(int)response.StatusCode} {Trim(await response.Content.ReadAsStringAsync())}");
        }

        private async Task<string> AuditText(string query = "?limit=500", string bearer = null)
        {
            var response = await Send(HttpMethod.Get, "/api/audit" + query, bearer: bearer ?? Admin);
            var text = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, Trim(text));
            return text;
        }

        private async Task<List<JsonElement>> AuditEntries(string query = "?limit=500")
        {
            using var doc = JsonDocument.Parse(await AuditText(query));
            return doc.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.Clone()).ToList();
        }

        private async Task<string[]> AuditedFiles()
            => (await AuditEntries()).Select(e => e.TryGetProperty("file", out var f) ? f.GetString() : null).Where(f => f != null).ToArray();

        private static string Text(JsonElement entry, string name)
            => entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private IEnumerable<string> AuditFiles()
        {
            var dir = Path.GetDirectoryName(_auditPath);
            return Directory.Exists(dir) ? Directory.GetFiles(dir) : Array.Empty<string>();
        }

        private static byte[] ReadShared(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }

        private string RawAudit() => string.Join("\n", AuditFiles().Select(f => Encoding.UTF8.GetString(ReadShared(f))));

        /// <summary>Every audit file is valid UTF-8, LF only, LF-terminated, one JSON object per line. Returns the line count.</summary>
        private int AssertStrictJsonl()
        {
            var count = 0;
            foreach (var file in AuditFiles())
            {
                var bytes = ReadShared(file);
                if (bytes.Length == 0) continue;
                Assert.AreEqual((byte)'\n', bytes[^1], file + " does not end with LF");
                Assert.IsFalse(Array.IndexOf(bytes, (byte)'\r') >= 0, file + " contains CR");
                var text = new UTF8Encoding(false, true).GetString(bytes);
                var lines = text.Split('\n');
                foreach (var line in lines.Take(lines.Length - 1))
                {
                    using var doc = JsonDocument.Parse(line);
                    Assert.AreEqual(JsonValueKind.Object, doc.RootElement.ValueKind, line);
                    Assert.IsTrue(doc.RootElement.TryGetProperty("at", out _), line);
                    count++;
                }
            }
            return count;
        }

        /// <summary>No control or line/paragraph separator characters, every text within the sanitizer limits.</summary>
        private static void AssertClean(JsonElement entry)
        {
            foreach (var property in entry.EnumerateObject())
            {
                IEnumerable<string> values = property.Value.ValueKind switch
                {
                    JsonValueKind.String => new[] { property.Value.GetString() },
                    JsonValueKind.Array => property.Value.EnumerateArray().Select(v => v.GetString()),
                    _ => Array.Empty<string>()
                };
                foreach (var value in values)
                {
                    Assert.IsFalse(value.Any(c => char.IsControl(c) || c == '\u2028' || c == '\u2029'),
                        $"{property.Name} keeps a control/separator character: {Escape(value)}");
                    Assert.IsLessThanOrEqualTo(AuditSanitizer.MaxLength, value.Length, $"{property.Name} not truncated");
                }
            }
            var client = Text(entry, "client");
            if (client != null) Assert.IsLessThanOrEqualTo(AuditSanitizer.MaxClientLength, client.Length);
        }

        private static string Escape(string value)
            => string.Concat((value ?? "").Take(300).Select(c => c < 32 || c > 126 ? $"\\u{(int)c:x4}" : c.ToString()));

        private static string Trim(string text) => text == null || text.Length <= 400 ? text : text.Substring(0, 400) + "...";

        // ---------------------------------------------------------------- (1) secret leakage

        [TestMethod]
        public async Task Secrets_tokens_keys_bodies_and_query_strings_never_reach_the_audit_log()
        {
            Start(new Dictionary<string, string> { ["Audit:IncludeReads"] = "true" });
            var admin = Admin;
            var writer = Writer;

            var created = await Send(HttpMethod.Post, "/api/keys", bearer: admin, json: "{\"name\":\"leak-probe\",\"permission\":\"write\"}");
            var createdText = await created.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, createdText);
            string secret, keyId;
            using (var doc = JsonDocument.Parse(createdText))
            {
                secret = doc.RootElement.GetProperty("secret").GetString();
                keyId = doc.RootElement.GetProperty("key").GetProperty("id").GetString();
            }
            var rotated = await Send(HttpMethod.Post, $"/api/keys/{keyId}/rotate", bearer: admin);
            Assert.AreEqual(HttpStatusCode.OK, rotated.StatusCode);
            string secret2;
            using (var doc = JsonDocument.Parse(await rotated.Content.ReadAsStringAsync()))
                secret2 = doc.RootElement.GetProperty("secret").GetString();

            var overrides = await Send(HttpMethod.Put, "/api/apps/web/overrides?dryRun=false&maskSecrets=true&search=hunter2-qs", apiKey: secret2,
                json: "{\"changes\":[{\"key\":\"db.password\",\"scope\":\"dev\",\"value\":\"OVR-SECRET-VALUE-7f3a\"},"
                    + "{\"key\":\"api.token\",\"scope\":\"default\",\"value\":\"OVR-SECRET-DEFAULT-1b2c\"}]}");
            Assert.AreEqual(HttpStatusCode.OK, overrides.StatusCode, await overrides.Content.ReadAsStringAsync());
            var file = await Send(HttpMethod.Put, "/api/apps/web/files/dev.json?token=QS-SECRET-TOKEN-55", bearer: writer,
                json: "{\"content\":\"{\\\"apiToken\\\":\\\"FILE-SECRET-VALUE-91c2\\\"}\"}");
            Assert.AreEqual(HttpStatusCode.NoContent, file.StatusCode, await file.Content.ReadAsStringAsync());
            var variables = await Send(HttpMethod.Put, "/api/apps/web/variables", bearer: writer,
                json: "{\"variables\":[{\"key\":\"db.password\",\"type\":\"string\",\"secret\":true,\"description\":\"VAR-DESC-SECRET-55aa\"}]}");
            Assert.IsLessThan(500, (int)variables.StatusCode, await variables.Content.ReadAsStringAsync());
            Assert.AreEqual(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/config/web/dev?format=json&maskSecrets=true&search=hunter2-read", apiKey: secret2)).StatusCode);
            await Send(HttpMethod.Get, "/config/web/dev?format=secretformat-zz", apiKey: secret2);
            await Send(HttpMethod.Get, "/api/variables?search=hunter2-index", bearer: writer);

            const string badKey = "cfs_zzzzzzzz_BADKEYSECRETbadkeysecretBADKEYSECRET0123456789x";
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", apiKey: badKey, json: "{\"content\":\"{}\"}")).StatusCode);
            const string badBearer = "eyJhbGciOiJIUzI1NiJ9.eyJCRUFSRVJTRUNSRVQiOjF9.BEARERSECRETsignature";
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Delete, "/api/apps/web/files/dev.json", bearer: badBearer)).StatusCode);
            await Send(HttpMethod.Post, "/api/environments", json: "{\"name\":\"qa\"}",
                configure: r => r.Headers.TryAddWithoutValidation("Authorization", "ApiKey " + secret2));
            Assert.AreEqual(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/keys/{keyId}", bearer: admin)).StatusCode);

            var api = await AuditText();
            var raw = RawAudit();
            Assert.IsTrue(raw.Contains("api/apps/{app}/overrides") && raw.Contains("api/keys") && raw.Contains("config/{application}/{environment}"),
                "the probe produced no entries: " + Trim(raw));

            var needles = new[]
            {
                secret, secret2, secret.Substring(13), secret2.Substring(13), admin, writer, admin.Split('.')[2], writer.Split('.')[2],
                badKey, "BADKEYSECRET", "BEARERSECRET", badBearer, "OVR-SECRET", "FILE-SECRET", "VAR-DESC-SECRET", "hunter2", "QS-SECRET",
                "maskSecrets", "secretformat", "sha256:", "format=", "?dryRun"
            };
            foreach (var needle in needles)
            {
                Assert.IsFalse(api.Contains(needle, StringComparison.Ordinal), $"'{Trim(needle)}' leaked through GET api/audit");
                Assert.IsFalse(raw.Contains(needle, StringComparison.Ordinal), $"'{Trim(needle)}' leaked into the audit file");
            }
        }

        [TestMethod]
        public async Task Local_mode_passwords_and_tokens_never_reach_the_audit_log()
        {
            const string adminPassword = "ADMIN-PASSWORD-x9-long";
            using var local = new LocalAuditHost(adminPassword);

            var wrong = await local.Post("api/auth/login", new { username = "admin", password = "WRONG-PASSWORD-q1-long" });
            Assert.AreEqual(HttpStatusCode.Unauthorized, wrong.StatusCode);
            var unknown = await local.Post("api/auth/login", new { username = "GHOST-USER-SECRET", password = "WRONG-PASSWORD-q2-long" });
            Assert.AreEqual(HttpStatusCode.Unauthorized, unknown.StatusCode);
            var admin = await local.LoginAsync("admin", adminPassword);
            Assert.AreEqual(HttpStatusCode.Created, (await local.Post("api/users",
                new { username = "carol", password = "USER-PASSWORD-z7-long", roles = new[] { "config:write" }, displayName = "Carol" }, admin)).StatusCode);
            var carol = await local.LoginAsync("carol", "USER-PASSWORD-z7-long");
            Assert.AreEqual(HttpStatusCode.OK, (await local.Post("api/auth/password",
                new { currentPassword = "USER-PASSWORD-z7-long", newPassword = "NEW-PASSWORD-k3-long" }, carol)).StatusCode);
            Assert.AreEqual(HttpStatusCode.NoContent, (await local.Post("api/users/carol/password", new { password = "RESET-PASSWORD-m4-long" }, admin)).StatusCode);
            var refresh = await local.Post("api/auth/refresh", null, admin);
            Assert.AreEqual(HttpStatusCode.OK, refresh.StatusCode);
            string fresh;
            using (var doc = JsonDocument.Parse(await refresh.Content.ReadAsStringAsync())) fresh = doc.RootElement.GetProperty("token").GetString();
            var key = await local.Post("api/keys", new { name = "ci", permission = "read" }, admin);
            Assert.AreEqual(HttpStatusCode.Created, key.StatusCode);
            string secret;
            using (var doc = JsonDocument.Parse(await key.Content.ReadAsStringAsync())) secret = doc.RootElement.GetProperty("secret").GetString();

            var auditResponse = await local.Client.SendAsync(AuthTestHost.Request(HttpMethod.Get, "api/audit?limit=500", bearer: fresh));
            var api = await auditResponse.Content.ReadAsStringAsync();
            Assert.AreEqual(HttpStatusCode.OK, auditResponse.StatusCode, Trim(api));
            var raw = File.ReadAllText(local.AuditPath);
            Assert.AreEqual(4, raw.Split('\n').Count(l => l.Contains("\"api/auth/login\"")), "every sign-in attempt is recorded: " + Trim(raw));

            foreach (var needle in new[] { adminPassword, "WRONG-PASSWORD", "USER-PASSWORD", "NEW-PASSWORD", "RESET-PASSWORD", "GHOST-USER-SECRET",
                         admin, carol, fresh, admin.Split('.')[2], secret, secret.Substring(13), "pbkdf2" })
            {
                Assert.IsFalse(api.Contains(needle, StringComparison.Ordinal), $"'{Trim(needle)}' leaked through GET api/audit");
                Assert.IsFalse(raw.Contains(needle, StringComparison.Ordinal), $"'{Trim(needle)}' leaked into the audit file");
            }
        }

        // ---------------------------------------------------------------- (2) log forging

        [TestMethod]
        public async Task Forged_text_in_every_request_supplied_field_keeps_one_valid_json_object_per_line()
        {
            Start(new Dictionary<string, string> { ["Audit:IncludeReads"] = "true" });
            var manager = _host.Factory.Services.GetRequiredService<ApiKeyManager>();
            var issued = await manager.CreateAsync(new ApiKeyCreateRequest { Name = ShortForgery, Permission = "write" });
            var forgedToken = _host.Token(new[] { "cfg-writers" }, claims: new Dictionary<string, object> { ["name"] = Forgery });
            // %00 is refused by the URL decoder (TestServer and Kestrel), so the route payload has no NUL.
            var escaped = Uri.EscapeDataString(Forgery.Replace("\0", "").Substring(0, 300));
            var overridesBody = JsonSerializer.Serialize(new
            {
                changes = new[] { new { key = Forgery, scope = "dev", value = "v" }, new { key = "ok.key", scope = ShortForgery, value = "v" } }
            });

            var statuses = new List<HttpStatusCode>
            {
                (await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", apiKey: issued.Secret, json: "{\"content\":\"{}\"}",
                    configure: r => r.Headers.Add(ForgeUserAgentHeader, "1"))).StatusCode,
                (await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", bearer: forgedToken, json: "{\"content\":\"{}\"}")).StatusCode,
                (await Send(HttpMethod.Put, $"/api/apps/{escaped}/files/{escaped}.json", bearer: forgedToken, json: "{\"content\":\"{}\"}")).StatusCode,
                (await Send(HttpMethod.Get, $"/config/{escaped}/{escaped}", bearer: forgedToken)).StatusCode,
                (await Send(HttpMethod.Get, "/config/web/" + Uri.EscapeDataString("dev\r\n\u2028x"), bearer: forgedToken)).StatusCode,
                (await Send(HttpMethod.Put, "/api/apps/web/overrides?dryRun=true", bearer: forgedToken, json: overridesBody)).StatusCode,
            };

            Assert.IsTrue(statuses.All(s => (int)s < 500), string.Join(",", statuses.Select(s => (int)s)));
            var lines = AssertStrictJsonl();
            Assert.AreEqual(statuses.Count, lines, "one line per audited request: " + Trim(RawAudit()));
            var entries = await AuditEntries();
            Assert.HasCount(lines, entries);
            foreach (var entry in entries) AssertClean(entry);
            Assert.IsFalse(entries.Any(e => Text(e, "actor") == "root"), "a forged entry was injected");
            Assert.IsTrue(entries.Any(e => Text(e, "actor")?.StartsWith("k{\"actor\":\"root\"}", StringComparison.Ordinal) == true), "API key name entry missing");
        }

        [TestMethod]
        [Description("Was DEFECT: Unicode format characters (bidi overrides, zero-width, isolates) survive AuditSanitizer and can disguise an actor or route value in a viewer.")]
        public async Task bidi_override_and_zero_width_characters_are_removed_from_audited_text()
        {
            Start();
            var token = _host.Token(new[] { "cfg-writers" }, claims: new Dictionary<string, object> { ["name"] = "mallory\u202Enimda\u200B\u2066" });

            Assert.AreEqual(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", bearer: token, json: "{\"content\":\"{}\"}")).StatusCode);

            var actor = Text((await AuditEntries()).Single(), "actor");
            Assert.IsFalse(actor.Any(c => char.GetUnicodeCategory(c) == UnicodeCategory.Format), "format character kept: " + Escape(actor));
        }

        // ---------------------------------------------------------------- (3) file corruption

        [TestMethod]
        [Description("Was DEFECT: after a torn last line (crash or full disk mid-write) the next entry is appended to it and lost for queries.")]
        public async Task entry_written_after_a_torn_last_line_is_not_lost()
        {
            Start();
            await Mutate("t1.json");
            await Mutate("t2.json");
            var bytes = File.ReadAllBytes(_auditPath);
            File.WriteAllBytes(_auditPath, bytes.Take(bytes.Length - 15).ToArray());

            await Mutate("t3.json");

            var files = await AuditedFiles();
            CollectionAssert.Contains(files, "t1.json");
            CollectionAssert.Contains(files, "t3.json", "the entry appended after the torn line was merged into it and is invisible");
        }

        [TestMethod]
        public async Task Binary_junk_huge_lines_and_garbled_json_never_break_requests_or_the_endpoint()
        {
            Start();
            await Mutate("j1.json");
            using (var stream = new FileStream(_auditPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                var junk = new byte[4096];
                new Random(42).NextBytes(junk);
                for (var i = 0; i < junk.Length; i++) if (junk[i] == (byte)'\n') junk[i] = 0;
                stream.Write(junk);
                stream.WriteByte((byte)'\n');
                void Line(string text) => stream.Write(Encoding.UTF8.GetBytes(text + "\n"));
                Line("{\"at\":\"" + new string('9', 3_000_000) + "\"}");
                Line(new string('[', 10_000));
                Line("{\"at\":\"2026-01-01T00:00:00Z\",\"changes\":\"not-an-array\"}");
                Line("{\"at\":\"2026-01-01T00:00:00Z\",\"status\":99999999999999999999}");
                stream.Write(new byte[] { 0xEF, 0xBB, 0xBF });
                Line("{\"at\":\"2026-01-01T00:00:00Z\",\"status\":1}");
                Line("null");
                Line("\"str\"");
                Line("42");
                Line("{\"at\":\"2026-01-01T00:00:00Z\",\"changes\":[1,2,{}]}");
            }

            await Mutate("j2.json");

            var files = await AuditedFiles();
            CollectionAssert.Contains(files, "j1.json");
            CollectionAssert.Contains(files, "j2.json");
        }

        [TestMethod]
        public async Task Deleted_file_or_folder_between_requests_is_recreated()
        {
            Start();
            await Mutate("d1.json");
            File.Delete(_auditPath);
            await Mutate("d2.json");
            Directory.Delete(Path.GetDirectoryName(_auditPath), true);
            await Mutate("d3.json");

            CollectionAssert.AreEqual(new[] { "d3.json" }, await AuditedFiles());
        }

        [TestMethod]
        [Description("Was DEFECT: when the audit path is not a readable file (here a directory), GET api/audit answers 500 instead of an empty list or a clear error.")]
        public async Task audit_path_turned_into_a_directory_keeps_requests_and_the_endpoint_working()
        {
            Start();
            await Mutate("x1.json");
            File.Delete(_auditPath);
            Directory.CreateDirectory(_auditPath);

            await Mutate("x2.json");
            var response = await Send(HttpMethod.Get, "/api/audit", bearer: Admin);

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, "GET api/audit: " + Trim(await response.Content.ReadAsStringAsync()));
        }

        [TestMethod]
        [Description("Windows: read-only attribute. On Unix as root the write is not blocked.")]
        public async Task Read_only_audit_file_drops_entries_but_never_fails_requests()
        {
            Start();
            await Mutate("r1.json");
            File.SetAttributes(_auditPath, FileAttributes.ReadOnly);
            try
            {
                await Mutate("r2.json");

                var files = await AuditedFiles();
                CollectionAssert.Contains(files, "r1.json");
                CollectionAssert.DoesNotContain(files, "r2.json");
                Assert.AreEqual(1L, ((JsonlAuditLog)_host.Factory.Services.GetRequiredService<IAuditLog>()).DroppedCount);
            }
            finally
            {
                File.SetAttributes(_auditPath, FileAttributes.Normal);
            }
        }

        [TestMethod]
        [Description("Was DEFECT (seen on Windows): another process holding the file without sharing (backup, antivirus, an editor) turns GET api/audit into 500.")]
        public async Task exclusively_locked_audit_file_keeps_the_endpoint_answering()
        {
            Start();
            await Mutate("l1.json");
            using (new FileStream(_auditPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                await Mutate("l2.json");
                var response = await Send(HttpMethod.Get, "/api/audit", bearer: Admin);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, "GET api/audit: " + Trim(await response.Content.ReadAsStringAsync()));
            }
        }

        // ---------------------------------------------------------------- (4) concurrency and rotation

        /// <summary>Parallel file PUTs while 4 readers poll GET api/audit; returns the write responses and the failed reads.</summary>
        private async Task<(HttpResponseMessage[] Writes, List<string> FailedReads)> MutateWhileReading(int count)
        {
            var admin = Admin;
            var failedReads = new ConcurrentBag<string>();
            using var stop = new CancellationTokenSource();
            var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var response = await Send(HttpMethod.Get, "/api/audit?limit=500", bearer: admin);
                    var text = await response.Content.ReadAsStringAsync();
                    if (response.StatusCode != HttpStatusCode.OK)
                        failedReads.Add((int)response.StatusCode + " " + Trim(text));
                }
            })).ToArray();

            var writes = await Task.WhenAll(Enumerable.Range(0, count).Select(i =>
                Task.Run(() => Send(HttpMethod.Put, $"/api/apps/web/files/p{i}.json", bearer: admin, json: "{\"content\":\"{}\"}"))));
            stop.Cancel();
            await Task.WhenAll(readers);
            return (writes, failedReads.ToList());
        }

        [TestMethod]
        [Description("Was DEFECT (Windows race, reproduced in about 1 of 3 runs with 100 writes, more often with 300): GET api/audit during a rotation "
            + "answers 500 UnauthorizedAccessException on audit.jsonl.N (file being deleted). Duplicates in one read are the same race (see the Domain test).")]
        public async Task reads_during_rotation_never_answer_500()
        {
            Start(new Dictionary<string, string> { ["Audit:MaxBytes"] = "1024", ["Audit:MaxFiles"] = "3" });

            var failedReads = new List<string>();
            for (var round = 0; round < 5 && failedReads.Count == 0; round++)
                failedReads.AddRange((await MutateWhileReading(300)).FailedReads);

            Assert.IsEmpty(failedReads, string.Join("\n", failedReads.Take(5)));
        }

        [TestMethod]
        public async Task Hundred_parallel_mutations_and_reads_while_rotating_stay_consistent_and_bounded()
        {
            Start(new Dictionary<string, string> { ["Audit:MaxBytes"] = "1024", ["Audit:MaxFiles"] = "3" });

            // Failed reads are covered by reads_during_rotation_never_answer_500.
            var (writes, _) = await MutateWhileReading(100);

            Assert.IsTrue(writes.All(w => w.StatusCode == HttpStatusCode.Created), string.Join(",", writes.Select(w => (int)w.StatusCode).Distinct()));
            var names = AuditFiles().Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Assert.IsLessThanOrEqualTo(3, names.Length, string.Join(",", names));
            foreach (var name in names) CollectionAssert.Contains(new[] { "audit.jsonl", "audit.jsonl.1", "audit.jsonl.2" }, name);
            foreach (var path in AuditFiles()) Assert.IsLessThanOrEqualTo(1024L, new FileInfo(path).Length, path);
            var lines = AssertStrictJsonl();
            Assert.AreEqual(0L, ((JsonlAuditLog)_host.Factory.Services.GetRequiredService<IAuditLog>()).DroppedCount, "entries dropped under contention");
            var retained = (await AuditEntries()).Select(e => Text(e, "file")).ToList();
            Assert.HasCount(lines, retained);
            Assert.HasCount(retained.Count, retained.Distinct());
            Assert.IsGreaterThan(0, retained.Count);
        }

        [TestMethod]
        [Description("Was DEFECT (design): unauthenticated requests share the rotation budget with real entries, so anyone can push the trail out of retention.")]
        public async Task anonymous_flood_cannot_evict_an_authenticated_mutation_from_the_trail()
        {
            Start(new Dictionary<string, string> { ["Audit:MaxBytes"] = "1024", ["Audit:MaxFiles"] = "3" });
            await Mutate("evidence.json");

            for (var i = 0; i < 40; i++)
                await Send(HttpMethod.Post, "/no-such-endpoint-" + i);

            CollectionAssert.Contains(await AuditedFiles(), "evidence.json",
                "40 anonymous POSTs to unknown URLs (no credentials, no endpoint) pushed the admin's mutation out of the retained files");
        }

        // ---------------------------------------------------------------- (5) authorization of GET api/audit

        [TestMethod]
        public async Task Audit_endpoint_refuses_every_api_key_scope_and_invalid_tokens()
        {
            Start();
            var manager = _host.Factory.Services.GetRequiredService<ApiKeyManager>();
            var full = await manager.CreateAsync(new ApiKeyCreateRequest { Name = "full", Permission = "write", Apps = new[] { "*" }, Environments = new[] { "*" } });
            var reader = await manager.CreateAsync(new ApiKeyCreateRequest { Name = "reader", Permission = "read" });
            var otherKey = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32)) { KeyId = "test-key" };

            var cases = new (string Name, HttpStatusCode Expected, Func<Task<HttpResponseMessage>> Call)[]
            {
                ("full-scope key", HttpStatusCode.Forbidden, () => Send(HttpMethod.Get, "/api/audit", apiKey: full.Secret)),
                ("read key", HttpStatusCode.Forbidden, () => Send(HttpMethod.Get, "/api/audit", apiKey: reader.Secret)),
                ("key in Authorization: ApiKey", HttpStatusCode.Forbidden, () => Send(HttpMethod.Get, "/api/audit",
                    configure: r => r.Headers.TryAddWithoutValidation("Authorization", "ApiKey " + full.Secret))),
                ("key next to an admin bearer", HttpStatusCode.Forbidden, () => Send(HttpMethod.Get, "/api/audit", apiKey: full.Secret, bearer: Admin)),
                ("expired admin token", HttpStatusCode.Unauthorized, () => Send(HttpMethod.Get, "/api/audit",
                    bearer: _host.Token(new[] { "cfg-admins" }, expires: DateTimeOffset.UtcNow.AddMinutes(-10)))),
                ("admin token signed by another key", HttpStatusCode.Unauthorized, () => Send(HttpMethod.Get, "/api/audit", bearer: _host.Token(new[] { "cfg-admins" }, key: otherKey))),
                ("admin token for another audience", HttpStatusCode.Unauthorized, () => Send(HttpMethod.Get, "/api/audit", bearer: _host.Token(new[] { "cfg-admins" }, audience: "other"))),
                ("admin role at the wrong claim path", HttpStatusCode.Forbidden, () => Send(HttpMethod.Get, "/api/audit",
                    bearer: _host.Token(claims: new Dictionary<string, object> { ["roles"] = new[] { "cfg-admins" } }))),
                ("revoked key", HttpStatusCode.Unauthorized, async () =>
                {
                    await manager.RevokeAsync(reader.Key.Id);
                    return await Send(HttpMethod.Get, "/api/audit", apiKey: reader.Secret);
                }),
            };

            var failures = new List<string>();
            foreach (var c in cases)
            {
                var response = await c.Call();
                var body = await response.Content.ReadAsStringAsync();
                if (response.StatusCode != c.Expected) failures.Add($"{c.Name}: {(int)response.StatusCode} {Trim(body)}");
                if (body.Contains("\"entries\"")) failures.Add($"{c.Name}: entries returned");
            }
            Assert.IsEmpty(failures, string.Join("\n", failures));
        }

        [TestMethod]
        public async Task Audit_endpoint_in_mode_none_answers_for_the_implicit_admin()
        {
            Start(new Dictionary<string, string> { ["Auth:Mode"] = "None" });

            Assert.AreEqual(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", json: "{\"content\":\"{}\"}")).StatusCode);
            var response = await Send(HttpMethod.Get, "/api/audit");
            var text = await response.Content.ReadAsStringAsync();

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
            using var doc = JsonDocument.Parse(text);
            var entry = doc.RootElement.GetProperty("entries")[0];
            Assert.AreEqual("local", entry.GetProperty("actor").GetString());
            Assert.AreEqual("none", entry.GetProperty("via").GetString());
        }

        [TestMethod]
        public async Task Audit_endpoint_parameters_never_cause_a_server_error()
        {
            Start();
            await Mutate("q1.json");
            var cases = new (string Query, int? Status, int? Limit, int? Count)[]
            {
                ("?limit=-5", 200, 100, null),
                ("?limit=%207%20", 200, 7, null),
                ("?limit=%2B3", 200, 3, null),
                ("?limit=1e3", 400, null, null),
                ("?limit=2147483648", 400, null, null),
                ("?limit=0x10", 400, null, null),
                ("?from=2026-02-01T00:00:00Z&to=2026-01-01T00:00:00Z", 400, null, null),
                ("?from=0001-01-01T00:00:00%2B14:00", null, null, null),
                ("?to=9999-12-31T23:59:59-14:00", null, null, null),
                ("?from=99999-01-01", 400, null, null),
                ("?from=2026-02-30", 400, null, null),
                ("?from=1700000000", null, null, null),
                ("?action=" + Uri.EscapeDataString("(.*)+$"), 200, null, 0),
                ("?action=" + Uri.EscapeDataString("' OR 1=1 --"), 200, null, 0),
                ("?action=" + new string('a', 4000), 200, null, 0),
                ("?actor=%00&app=%0A&environment=%E2%80%A8&outcome=%1B", 200, null, 0),
                ("?action=%25", 200, null, 0),
            };

            var failures = new List<string>();
            foreach (var c in cases)
            {
                var response = await Send(HttpMethod.Get, "/api/audit" + c.Query, bearer: Admin);
                var text = await response.Content.ReadAsStringAsync();
                var status = (int)response.StatusCode;
                if (status >= 500 || (c.Status != null && status != c.Status)) { failures.Add($"{Trim(c.Query)}: {status} {Trim(text)}"); continue; }
                if (status != 200) continue;
                using var doc = JsonDocument.Parse(text);
                if (c.Limit != null && doc.RootElement.GetProperty("limit").GetInt32() != c.Limit) failures.Add($"{c.Query}: limit {doc.RootElement.GetProperty("limit")}");
                if (c.Count != null && doc.RootElement.GetProperty("entries").GetArrayLength() != c.Count) failures.Add($"{Trim(c.Query)}: {doc.RootElement.GetProperty("entries").GetArrayLength()} entries");
            }
            Assert.IsEmpty(failures, string.Join("\n", failures));
        }

        // ---------------------------------------------------------------- (6) status accuracy

        [TestMethod]
        public async Task Recorded_status_and_outcome_always_match_what_the_client_received()
        {
            Start();
            var admin = Admin;
            var cases = new (string Name, Func<Task<HttpResponseMessage>> Call)[]
            {
                ("missing app variables", () => Send(HttpMethod.Put, "/api/apps/ghost/variables", bearer: admin, json: "{\"variables\":[]}")),
                ("missing app overrides", () => Send(HttpMethod.Put, "/api/apps/ghost/overrides", bearer: admin, json: "{\"changes\":[{\"key\":\"a\",\"scope\":\"dev\",\"value\":\"1\"}]}")),
                ("malformed json body", () => Send(HttpMethod.Put, "/api/apps/web/files/dev.json", bearer: admin, json: "{\"content\":")),
                ("wrong content type", () => Send(HttpMethod.Put, "/api/apps/web/files/dev.json", bearer: admin,
                    configure: r => r.Content = new StringContent("{}", Encoding.UTF8, "text/plain"))),
                ("invalid config content", () => Send(HttpMethod.Put, "/api/apps/web/files/dev.json", bearer: admin, json: "{\"content\":\"{not json\"}")),
                ("etag mismatch", () => Send(HttpMethod.Put, "/api/apps/web/overrides", bearer: admin,
                    json: "{\"changes\":[{\"key\":\"debug\",\"scope\":\"dev\",\"value\":\"false\"}],\"ifMatch\":\"nope\"}")),
                ("same logical name, other extension", () => Send(HttpMethod.Put, "/api/apps/web/files/dev.yaml", bearer: admin, json: "{\"content\":\"a: 1\"}")),
                ("delete default while overrides exist", () => Send(HttpMethod.Delete, "/api/apps/web/files/default.json", bearer: admin)),
                ("delete missing file", () => Send(HttpMethod.Delete, "/api/apps/web/files/nope.json", bearer: admin)),
                ("oversized body", () => Send(HttpMethod.Put, "/api/apps/web/files/dev.json", bearer: admin, json: "{\"content\":\"" + new string('a', 2_100_000) + "\"}")),
                ("method not allowed", () => Send(HttpMethod.Post, "/config/web/dev", bearer: admin, json: "{}")),
                ("anonymous DELETE", () => Send(HttpMethod.Delete, "/api/apps/web/files/dev.json")),
                ("reader PUT", () => Send(HttpMethod.Put, "/api/apps/web/files/dev.json", bearer: _host.Token(new[] { "cfg-readers" }), json: "{\"content\":\"{}\"}")),
            };

            var failures = new List<string>();
            var observed = new List<string>();
            foreach (var c in cases)
            {
                var before = (await AuditEntries()).Count;
                var response = await c.Call();
                var entries = await AuditEntries();
                var status = (int)response.StatusCode;
                if (entries.Count != before + 1) { failures.Add($"{c.Name}: client got {status}, {entries.Count - before} entries recorded"); continue; }
                var recorded = entries[0].GetProperty("status").GetInt32();
                var outcome = Text(entries[0], "outcome");
                observed.Add($"{c.Name}: {status} {outcome} action={Text(entries[0], "action") ?? "(null)"}");
                if (recorded != status) failures.Add($"{c.Name}: client got {status}, audit says {recorded}");
                if (outcome != AuditMiddleware.OutcomeOf(status)) failures.Add($"{c.Name}: outcome {outcome} for {status}");
            }
            Assert.IsEmpty(failures, string.Join("\n", failures) + "\nobserved:\n" + string.Join("\n", observed));
        }

        [TestMethod]
        public async Task Requests_that_match_no_endpoint_are_never_recorded()
        {
            Start();

            var authenticated = await Send(HttpMethod.Post, "/api/nope", bearer: Admin, json: "{}");
            var anonymous = await Send(HttpMethod.Delete, "/no-such-endpoint");

            Assert.AreEqual(HttpStatusCode.NotFound, authenticated.StatusCode);
            // The fallback (read) policy also covers unmatched URLs, so the anonymous one answers 401: still not recorded.
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.IsEmpty(await AuditEntries());
        }

        [TestMethod]
        public async Task Oversized_body_is_rejected_with_413_and_recorded_as_rejected()
        {
            Start();

            var response = await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", bearer: Admin, json: "{\"content\":\"" + new string('a', 2_100_000) + "\"}");

            if (response.StatusCode != HttpStatusCode.RequestEntityTooLarge)
                Assert.Inconclusive($"TestServer answered {(int)response.StatusCode}: [RequestSizeLimit] is enforced by Kestrel, not by TestServer.");
            var entry = (await AuditEntries()).Single();
            Assert.AreEqual(413, entry.GetProperty("status").GetInt32());
            Assert.AreEqual("rejected", Text(entry, "outcome"));
        }

        [TestMethod]
        public async Task Unhandled_exception_is_recorded_as_500_error()
        {
            Start(extra: services =>
            {
                services.RemoveAll<IConfigStore>();
                services.AddSingleton<IConfigStore>(new ThrowingConfigStore());
            });

            var response = await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", bearer: Admin, json: "{\"content\":\"{}\"}");

            Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
            var entry = (await AuditEntries()).Single();
            Assert.AreEqual(500, entry.GetProperty("status").GetInt32());
            Assert.AreEqual("error", Text(entry, "outcome"));
            Assert.AreEqual("dev.json", Text(entry, "file"));
            Assert.IsFalse(RawAudit().Contains("boom-SECRET", StringComparison.Ordinal), "exception text leaked");
        }

        [TestMethod]
        public async Task Cors_preflight_and_unmatched_head_are_not_recorded_but_an_anonymous_head_on_an_endpoint_is_consistent()
        {
            Start();
            var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/apps/web/files/dev.json");
            preflight.Headers.Add("Origin", "http://localhost:5173");
            preflight.Headers.Add("Access-Control-Request-Method", "PUT");
            preflight.Headers.Add("Access-Control-Request-Headers", "authorization,content-type");

            var pre = await _host.Client.SendAsync(preflight);
            var unmatchedHead = await Send(HttpMethod.Head, "/no-such-thing");
            var head = await Send(HttpMethod.Head, "/api/apps");

            Assert.IsLessThan(300, (int)pre.StatusCode, "preflight " + (int)pre.StatusCode);
            var entries = await AuditEntries();
            Assert.IsFalse(entries.Any(e => Text(e, "method") == "OPTIONS"), "preflight recorded");
            var heads = entries.Where(e => Text(e, "method") == "HEAD").ToList();
            var expected = head.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? 1 : 0;
            Assert.HasCount(expected, heads, $"HEAD /api/apps -> {(int)head.StatusCode}, unmatched HEAD -> {(int)unmatchedHead.StatusCode}");
        }

        // ---------------------------------------------------------------- (7) IncludeReads

        [TestMethod]
        public async Task IncludeReads_never_records_health_or_query_strings()
        {
            Start(new Dictionary<string, string> { ["Audit:IncludeReads"] = "true" });
            var manager = _host.Factory.Services.GetRequiredService<ApiKeyManager>();
            var reader = (await manager.CreateAsync(new ApiKeyCreateRequest { Name = "reader", Permission = "read" })).Secret;

            await Send(HttpMethod.Get, "/health?token=HEALTH-QS-SECRET");
            await Send(HttpMethod.Get, "/HEALTH");
            await Send(HttpMethod.Get, "/health/ready?x=HEALTH-QS-SECRET");
            Assert.AreEqual(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/config/web/dev?format=json&search=hunter2-a", apiKey: reader)).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/variables?search=hunter2-b", apiKey: reader)).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/apps/web/files/dev.json?download=hunter2-c", apiKey: reader)).StatusCode);

            var raw = RawAudit();
            var entries = await AuditEntries();
            Assert.HasCount(3, entries, Trim(raw));
            Assert.IsFalse(entries.Any(e => (Text(e, "action") ?? "").StartsWith("health", StringComparison.OrdinalIgnoreCase)));
            foreach (var needle in new[] { "hunter2", "HEALTH-QS", "format=", "download" })
                Assert.IsFalse(raw.Contains(needle, StringComparison.Ordinal), needle + " leaked");
        }

        // ---------------------------------------------------------------- (8) disabled

        [TestMethod]
        public async Task Disabled_audit_creates_no_file_registers_no_log_and_answers_501()
        {
            Start(new Dictionary<string, string> { ["Audit:Enabled"] = "false" });

            Assert.AreEqual(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", bearer: Admin, json: "{\"content\":\"{}\"}")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", json: "{\"content\":\"{}\"}")).StatusCode);
            await Send(HttpMethod.Post, "/api/nope");
            var response = await Send(HttpMethod.Get, "/api/audit", bearer: Admin);

            Assert.AreEqual((HttpStatusCode)501, response.StatusCode);
            Assert.IsNull(_host.Factory.Services.GetService<IAuditLog>());
            Assert.IsFalse(Directory.Exists(_auditDir), "the audit folder was created although auditing is off");
        }

        // ---------------------------------------------------------------- (9) startup validation

        [TestMethod]
        [DataRow("child")]
        [DataRow("dot-dot")]
        [DataRow("other-case")]
        [DataRow("config-path-with-trailing-separator")]
        public void Host_fails_to_start_when_the_audit_path_is_inside_the_config_source(string variant)
        {
            if (variant == "other-case" && !OperatingSystem.IsWindows())
                Assert.Inconclusive("Case-insensitive paths only on Windows.");
            var dir = Path.Combine(Path.GetTempPath(), "cfgaudit-in-" + Guid.NewGuid().ToString("N"));
            AuthTestHost.Seed(dir);
            try
            {
                var (configPath, auditPath) = variant switch
                {
                    "child" => (dir, Path.Combine(dir, "audit.jsonl")),
                    "dot-dot" => (dir, Path.Combine(dir, "web", "..", "logs", "audit.jsonl")),
                    "other-case" => (dir, Path.Combine(dir.ToUpperInvariant(), "web", "audit.jsonl")),
                    _ => (dir + Path.DirectorySeparatorChar, Path.Combine(dir, "web", "audit.jsonl")),
                };
                using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
                    b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string>
                    {
                        ["ConfigSource:Path"] = configPath,
                        ["Audit:Path"] = auditPath,
                        ["ApiKeys:StorePath"] = Path.Combine(_auditDir, "keys.json")
                    })));

                var ex = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
                StringAssert.Contains(ex.Message, "Audit:Path");
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch (IOException) { }
            }
        }

        [TestMethod]
        [Description("Was DEFECT: Audit:MaxBytes below 1024 starts the host; every append then fails in the lazy factory (only warnings) and GET api/audit answers 500.")]
        public async Task too_small_MaxBytes_fails_startup_instead_of_silently_disabling_the_audit()
        {
            try
            {
                Start(new Dictionary<string, string> { ["Audit:MaxBytes"] = "512" });
            }
            catch (Exception)
            {
                return; // expected: fail fast like the other invalid audit settings
            }

            var put = await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", bearer: Admin, json: "{\"content\":\"{}\"}");
            var get = await Send(HttpMethod.Get, "/api/audit", bearer: Admin);
            Assert.Fail($"Host started with Audit:MaxBytes=512: PUT -> {(int)put.StatusCode}, audit file exists: {File.Exists(_auditPath)}, "
                + $"GET api/audit -> {(int)get.StatusCode}. Expected a startup failure.");
        }

        [TestMethod]
        [DataRow("ApiKeys:StorePath", "api-keys.json")]
        [DataRow("Auth:Local:UsersPath", "users.json")]
        [Description("Was DEFECT: Audit:Path may point at a credential store file; the JSON lines then corrupt it (the stores fail closed).")]
        public async Task audit_path_equal_to_a_credential_store_fails_startup(string setting, string fileName)
        {
            const string password = "ADMIN-PASSWORD-x9-long";
            LocalAuditHost local;
            try
            {
                local = new LocalAuditHost(password, host => new Dictionary<string, string> { ["Audit:Path"] = Path.Combine(host.DataDir, fileName) });
            }
            catch (Exception)
            {
                return; // expected
            }

            using (local)
            {
                var first = await local.Post("api/auth/login", new { username = "admin", password });
                var token = first.StatusCode == HttpStatusCode.OK ? JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement.GetProperty("token").GetString() : null;
                var key = await local.Post("api/keys", new { name = "ci", permission = "read" }, token);
                var again = await local.Post("api/auth/login", new { username = "admin", password });
                var keys = await local.Client.SendAsync(AuthTestHost.Request(HttpMethod.Get, "api/keys", bearer: token));
                Assert.Fail($"Host started with Audit:Path = {setting}. Sign-in -> {(int)first.StatusCode}, create key -> {(int)key.StatusCode}, "
                    + $"sign-in again -> {(int)again.StatusCode}, list keys -> {(int)keys.StatusCode}. Expected a startup failure.");
            }
        }

        // ---------------------------------------------------------------- review items: IP, actor, target

        [TestMethod]
        [DataRow(null, "203.0.113.9")]
        [DataRow("enabled", "203.0.113.9")]
        [DataRow("known-proxy", "6.6.6.6")]
        public async Task X_Forwarded_For_is_only_trusted_from_a_configured_proxy(string mode, string expectedIp)
        {
            var settings = new Dictionary<string, string>();
            if (mode != null) settings["ForwardedHeaders:Enabled"] = "true";
            if (mode == "known-proxy") settings["ForwardedHeaders:KnownProxies:0"] = "203.0.113.9";
            Start(settings);

            await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", bearer: Admin, json: "{\"content\":\"{}\"}", configure: r =>
            {
                r.Headers.Add("X-Forwarded-For", "6.6.6.6");
                r.Headers.Add(RemoteIpHeader, "203.0.113.9");
            });

            Assert.AreEqual(expectedIp, Text((await AuditEntries()).Single(), "ip"));
        }

        [TestMethod]
        [Description("Was DEFECT: the actor is the display name only; two OIDC users with the same 'name' (users can often edit it in the IdP) are indistinguishable.")]
        public async Task users_sharing_a_display_name_are_distinguishable_in_the_audit()
        {
            Start();
            var alice = _host.Token(new[] { "cfg-writers" }, claims: new Dictionary<string, object> { ["sub"] = "user-alice", ["name"] = "Alice" });
            var mallory = _host.Token(new[] { "cfg-writers" }, claims: new Dictionary<string, object> { ["sub"] = "user-mallory", ["name"] = "Alice" });

            Assert.AreEqual(HttpStatusCode.Created, (await Send(HttpMethod.Put, "/api/apps/web/files/a1.json", bearer: alice, json: "{\"content\":\"{}\"}")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Created, (await Send(HttpMethod.Put, "/api/apps/web/files/a2.json", bearer: mallory, json: "{\"content\":\"{}\"}")).StatusCode);

            var entries = await AuditEntries();
            static string Identity(JsonElement e) => $"{Text(e, "actor")}|{Text(e, "via")}|{Text(e, "actorId")}";
            var first = entries.Single(e => Text(e, "file") == "a1.json");
            var second = entries.Single(e => Text(e, "file") == "a2.json");
            Assert.AreNotEqual(Identity(first), Identity(second), "two different subjects recorded as the same actor: " + Identity(first));
        }

        [TestMethod]
        [Description("Was DEFECT: only app/application/environment/fileName route values are kept, so key revocation, user and environment management record no target.")]
        public async Task key_revocation_and_environment_changes_record_their_target()
        {
            Start();
            var manager = _host.Factory.Services.GetRequiredService<ApiKeyManager>();
            var issued = await manager.CreateAsync(new ApiKeyCreateRequest { Name = "victim", Permission = "read" });

            Assert.AreEqual(HttpStatusCode.NoContent, (await Send(HttpMethod.Delete, $"/api/keys/{issued.Key.Id}", bearer: Admin)).StatusCode);
            var deleteEnv = await Send(HttpMethod.Delete, "/api/environments/dev", bearer: Admin);
            Assert.IsLessThan(500, (int)deleteEnv.StatusCode);

            var entries = await AuditEntries();
            var revoke = entries.Single(e => Text(e, "method") == "DELETE" && Text(e, "action") == "api/keys/{id}");
            var env = entries.Single(e => Text(e, "method") == "DELETE" && Text(e, "action") == "api/environments/{name}");
            var failures = new List<string>();
            if (Text(revoke, "target") != "id=" + issued.Key.Id) failures.Add("key revocation without key id: " + revoke.GetRawText());
            if (Text(env, "target") != "name=dev") failures.Add("environment delete without its name: " + env.GetRawText());
            Assert.IsEmpty(failures, string.Join("\n", failures));
        }

        // ---------------------------------------------------------------- test doubles

        /// <summary>
        /// Outermost middleware (runs before the forwarded headers middleware): puts a forged User-Agent with CR/LF on marked
        /// requests (HttpClient refuses to send one) and sets the connection's remote address (TestServer leaves it null).
        /// </summary>
        private sealed class TestHooksStartupFilter : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (context, nextMiddleware) =>
                {
                    if (context.Request.Headers.ContainsKey(ForgeUserAgentHeader)) context.Request.Headers.UserAgent = Forgery;
                    if (context.Request.Headers.TryGetValue(RemoteIpHeader, out var ip)) context.Connection.RemoteIpAddress = IPAddress.Parse(ip.ToString());
                    await nextMiddleware();
                });
                next(app);
            };
        }

        private sealed class ThrowingConfigStore : IConfigStore
        {
            private static Exception Boom() => new InvalidOperationException("boom-SECRET-in-exception");
            public Task<IReadOnlyList<string>> ListAppsAsync(CancellationToken cancellationToken = default) => throw Boom();
            public Task<IReadOnlyList<ConfigFileInfo>> ListFilesAsync(string application, CancellationToken cancellationToken = default) => throw Boom();
            public Task<string> ReadAsync(string application, string fileName, CancellationToken cancellationToken = default) => throw Boom();
            public Task<ConfigWriteResult> WriteAsync(string application, string fileName, string content, CancellationToken cancellationToken = default) => throw Boom();
            public Task WriteReservedAsync(string application, string fileName, string content, CancellationToken cancellationToken = default) => throw Boom();
            public Task<ConfigDeleteResult> DeleteAsync(string application, string fileName, CancellationToken cancellationToken = default) => throw Boom();
            public Task<bool> DeleteApplicationAsync(string application, CancellationToken cancellationToken = default) => throw Boom();
        }

        /// <summary>Auth:Mode=Local host with real file stores and the audit file under its own temp directory.</summary>
        private sealed class LocalAuditHost : IDisposable
        {
            public string Dir { get; } = Path.Combine(Path.GetTempPath(), "cfgaudit-local-" + Guid.NewGuid().ToString("N"));
            public string DataDir { get; }
            public string AuditPath { get; }
            public WebApplicationFactory<Program> Factory { get; }
            public HttpClient Client { get; }

            public LocalAuditHost(string adminPassword, Func<LocalAuditHost, IDictionary<string, string>> extra = null)
            {
                var configDir = Path.Combine(Dir, "config");
                DataDir = Path.Combine(Dir, "data");
                AuditPath = Path.Combine(Dir, "audit", "audit.jsonl");
                AuthTestHost.Seed(configDir);
                var values = new Dictionary<string, string>
                {
                    ["ConfigSource:Path"] = configDir,
                    ["ConfigSource:AllowWrite"] = "true",
                    ["Auth:Mode"] = "Local",
                    ["Auth:Local:UsersPath"] = Path.Combine(DataDir, "users.json"),
                    ["Auth:Local:SigningKeyPath"] = Path.Combine(DataDir, "signing.key"),
                    ["Auth:Local:AdminPassword"] = adminPassword,
                    ["ApiKeys:StorePath"] = Path.Combine(DataDir, "api-keys.json"),
                    ["Audit:Path"] = AuditPath
                };
                foreach (var pair in extra?.Invoke(this) ?? new Dictionary<string, string>()) values[pair.Key] = pair.Value;
                Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(values)));
                try
                {
                    Client = Factory.CreateClient();
                }
                catch
                {
                    Factory.Dispose();
                    TryDelete();
                    throw;
                }
            }

            public Task<HttpResponseMessage> Post(string url, object body, string token = null)
                => Client.SendAsync(AuthTestHost.Request(HttpMethod.Post, url, bearer: token, json: body == null ? null : JsonSerializer.Serialize(body)));

            public async Task<string> LoginAsync(string username, string password)
            {
                var response = await Post("api/auth/login", new { username, password });
                var text = await response.Content.ReadAsStringAsync();
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
                using var doc = JsonDocument.Parse(text);
                return doc.RootElement.GetProperty("token").GetString();
            }

            private void TryDelete()
            {
                try { if (Directory.Exists(Dir)) Directory.Delete(Dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }

            public void Dispose()
            {
                Client?.Dispose();
                Factory.Dispose();
                TryDelete();
            }
        }
    }
}
