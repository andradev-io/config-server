using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ConfigServer.Application.Api;
using ConfigServer.Application.Api.Audit;
using ConfigServer.Domain.Audit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ConfigServer.Tests.Api
{
    /// <summary>
    /// Audit hardening: the unauthenticated budget and its summary, the stable actor id, the target route values, the
    /// throttled drop warning, the 400/503 answers of api/audit and the startup validation of the Audit settings.
    /// </summary>
    [TestClass]
    public class AuditHardeningTests
    {
        private const string FileUrl = "/api/apps/web/files/dev.json";
        private const string EmptyFile = "{\"content\":\"{}\"}";

        private AuthTestHost _host;
        private InMemoryAuditLog _log;
        private readonly List<string> _dirs = new List<string>();

        [TestCleanup]
        public void Cleanup()
        {
            _host?.Dispose();
            foreach (var dir in _dirs)
                try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private AuthTestHost Start(IDictionary<string, string> settings = null, IAuditLog log = null, Action<IServiceCollection> extra = null)
        {
            _log = new InMemoryAuditLog();
            var registered = log ?? _log;
            _host = new AuthTestHost(settings: settings, configureServices: services =>
            {
                services.RemoveAll<IAuditLog>();
                services.AddSingleton(registered);
                extra?.Invoke(services);
            });
            return _host;
        }

        private string Admin => _host.Token(new[] { "cfg-admins" });

        private Task<HttpResponseMessage> Send(HttpMethod method, string url, string bearer = null, string json = null)
            => _host.Client.SendAsync(AuthTestHost.Request(method, url, bearer: bearer, json: json));

        private string TempDir(string prefix)
        {
            var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            _dirs.Add(dir);
            return dir;
        }

        // ---------------------------------------------------------------- unauthenticated budget

        [TestMethod]
        public void Budget_allows_the_limit_per_rolling_minute_and_summarises_the_rest_once()
        {
            var time = new ManualTime();
            var budget = new UnauthenticatedAuditBudget(time, limit: 3);

            Assert.IsTrue(budget.TryConsume());
            time.Advance(TimeSpan.FromSeconds(30));
            Assert.IsTrue(budget.TryConsume());
            Assert.IsTrue(budget.TryConsume());
            Assert.IsFalse(budget.TryConsume());
            Assert.IsFalse(budget.TryConsume());
            Assert.AreEqual(2L, budget.Suppressed);
            Assert.IsNull(budget.TakeDueSummary(), "no summary before the window has passed");

            // The first entry leaves the rolling window: one slot frees up, the others are still in it.
            time.Advance(TimeSpan.FromSeconds(30));
            Assert.IsTrue(budget.TryConsume());
            Assert.IsFalse(budget.TryConsume());
            Assert.IsNull(budget.TakeDueSummary(), "the suppression window started 30 s ago");

            time.Advance(TimeSpan.FromSeconds(31));
            var summary = budget.TakeDueSummary();
            Assert.IsNotNull(summary);
            Assert.AreEqual("3 more unauthenticated requests not recorded", summary.Detail);
            Assert.AreEqual("unauthenticated", summary.Outcome);
            Assert.AreEqual(401, summary.Status);
            Assert.IsNull(summary.Method);
            Assert.IsNull(summary.Action);
            Assert.IsNull(summary.Actor);
            Assert.AreEqual(time.GetUtcNow(), summary.At);
            Assert.IsNull(budget.TakeDueSummary(), "one summary per window");
            Assert.AreEqual(0L, budget.Suppressed);
        }

        [TestMethod]
        public async Task Budget_is_thread_safe_and_never_admits_more_than_the_limit()
        {
            var budget = new UnauthenticatedAuditBudget(new ManualTime(), limit: 60);
            var admitted = 0;

            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
            {
                for (var i = 0; i < 1000; i++)
                    if (budget.TryConsume()) Interlocked.Increment(ref admitted);
            })));

            Assert.AreEqual(60, admitted);
            Assert.AreEqual(8000L - 60, budget.Suppressed);
        }

        [TestMethod]
        public async Task Anonymous_failures_are_capped_at_60_a_minute_authenticated_entries_never_and_a_summary_follows()
        {
            var time = new ManualTime();
            Start(extra: services =>
            {
                services.RemoveAll<UnauthenticatedAuditBudget>();
                services.AddSingleton(new UnauthenticatedAuditBudget(time));
            });

            for (var i = 0; i < 63; i++)
                Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Put, FileUrl, json: EmptyFile)).StatusCode);
            Assert.AreEqual(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, FileUrl, bearer: Admin, json: EmptyFile)).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/config/web/dev")).StatusCode);

            Assert.HasCount(61, _log.Entries);
            Assert.AreEqual(60, _log.Entries.Count(e => e.Outcome == "unauthenticated"));
            Assert.AreEqual("Alice", _log.Entries[^1].Actor, "authenticated entries are never budgeted");

            time.Advance(TimeSpan.FromSeconds(61));
            await Send(HttpMethod.Get, "/health");
            await Send(HttpMethod.Get, "/health");

            Assert.HasCount(62, _log.Entries);
            var summary = _log.Entries[^1];
            Assert.AreEqual("4 more unauthenticated requests not recorded", summary.Detail);
            Assert.AreEqual("unauthenticated", summary.Outcome);
            Assert.IsNull(summary.Method);
            Assert.IsNull(summary.Action);

            // The rolling minute has passed: anonymous failures are recorded again.
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Delete, FileUrl)).StatusCode);
            Assert.HasCount(63, _log.Entries);
            Assert.AreEqual("DELETE", _log.Entries[^1].Method);
        }

        // ---------------------------------------------------------------- actor id

        [TestMethod]
        public async Task Mode_none_records_no_actor_id()
        {
            Start(new Dictionary<string, string> { ["Auth:Mode"] = "None" });

            Assert.AreEqual(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, FileUrl, json: EmptyFile)).StatusCode);

            var entry = _log.Entries.Single();
            Assert.AreEqual("none", entry.Via);
            Assert.IsNull(entry.ActorId);
        }

        [TestMethod]
        public async Task Local_users_are_recorded_with_their_username_and_user_admin_with_its_target()
        {
            const string password = "ADMIN-PASSWORD-x9-long";
            var dir = TempDir("cfgaudit-hard-local-");
            AuthTestHost.Seed(Path.Combine(dir, "config"));
            var log = new InMemoryAuditLog();
            using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            {
                b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["ConfigSource:Path"] = Path.Combine(dir, "config"),
                    ["ConfigSource:AllowWrite"] = "true",
                    ["Auth:Mode"] = "Local",
                    ["Auth:Local:UsersPath"] = Path.Combine(dir, "data", "users.json"),
                    ["Auth:Local:SigningKeyPath"] = Path.Combine(dir, "data", "signing.key"),
                    ["Auth:Local:AdminPassword"] = password,
                    ["ApiKeys:StorePath"] = Path.Combine(dir, "data", "api-keys.json")
                }));
                b.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IAuditLog>();
                    services.AddSingleton<IAuditLog>(log);
                });
            });
            using var client = factory.CreateClient();
            Task<HttpResponseMessage> Call(HttpMethod method, string url, object body = null, string token = null)
                => client.SendAsync(AuthTestHost.Request(method, url, bearer: token, json: body == null ? null : JsonSerializer.Serialize(body)));

            var login = await Call(HttpMethod.Post, "api/auth/login", new { username = "admin", password });
            Assert.AreEqual(HttpStatusCode.OK, login.StatusCode);
            string token;
            using (var doc = JsonDocument.Parse(await login.Content.ReadAsStringAsync())) token = doc.RootElement.GetProperty("token").GetString();
            Assert.AreEqual(HttpStatusCode.NoContent, (await Call(HttpMethod.Put, "api/apps/web/files/dev.json", new { content = "{}" }, token)).StatusCode);
            Assert.AreEqual(HttpStatusCode.Created, (await Call(HttpMethod.Post, "api/users",
                new { username = "carol", password = "USER-PASSWORD-z7-long", roles = new[] { "config:read" } }, token)).StatusCode);
            Assert.IsLessThan(300, (int)(await Call(HttpMethod.Delete, "api/users/carol", token: token)).StatusCode);

            var put = log.Entries.Single(e => e.File == "dev.json");
            Assert.AreEqual("local", put.Via);
            Assert.AreEqual("admin", put.ActorId);
            var delete = log.Entries.Single(e => e.Method == "DELETE");
            Assert.AreEqual("username=carol", delete.Target);
            Assert.AreEqual("admin", delete.ActorId);
            Assert.IsNull(log.Entries.Single(e => e.Action == "api/auth/login").ActorId, "a sign-in has no authenticated caller yet");
        }

        // ---------------------------------------------------------------- target

        [TestMethod]
        public async Task Subject_routes_record_type_and_id_as_target_and_file_routes_none()
        {
            Start();

            var response = await Send(HttpMethod.Post, "/api/access/subjects/user/abc-123/grants", bearer: Admin, json: "{\"permission\":\"config:read\"}");
            Assert.AreEqual(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, FileUrl, bearer: Admin, json: EmptyFile)).StatusCode);

            var grant = _log.Entries.Single(e => e.Action == "api/access/subjects/{type}/{id}/grants");
            Assert.AreEqual("id=abc-123;type=user", grant.Target, "status " + (int)response.StatusCode);
            Assert.IsNull(_log.Entries.Single(e => e.File == "dev.json").Target);
        }

        [TestMethod]
        public async Task Target_is_sanitised_and_truncated()
        {
            Start();
            var id = Uri.EscapeDataString("k\r\n\u202E" + new string('x', 400));

            await Send(HttpMethod.Delete, "/api/keys/" + id, bearer: Admin);

            var target = _log.Entries.Single().Target;
            StringAssert.StartsWith(target, "id=kxxx");
            Assert.HasCount(AuditSanitizer.MaxLength, target);
        }

        // ---------------------------------------------------------------- drop warning

        [TestMethod]
        public void Drop_warning_is_logged_at_most_once_a_minute_with_the_reason_only()
        {
            var time = new ManualTime();
            var logger = new ListLogger();
            var warning = new AuditDropWarning(logger, time);

            warning.Report(new IOException("disk full"));
            warning.Report(new IOException("disk full"));
            warning.Report(new IOException("disk full"));
            time.Advance(TimeSpan.FromSeconds(59));
            warning.Report(new IOException("disk full"));
            Assert.HasCount(1, logger.Messages);
            StringAssert.Contains(logger.Messages[0], "disk full");

            time.Advance(TimeSpan.FromSeconds(2));
            warning.Report(new UnauthorizedAccessException("read-only"));
            Assert.HasCount(2, logger.Messages);
            StringAssert.Contains(logger.Messages[1], "read-only");
            StringAssert.Contains(logger.Messages[1], "3 more dropped");
            Assert.IsTrue(logger.Levels.All(l => l == LogLevel.Warning));
        }

        // ---------------------------------------------------------------- api/audit

        [TestMethod]
        public async Task From_later_than_to_is_400()
        {
            Start();

            var response = await Send(HttpMethod.Get, "/api/audit?from=2026-02-01T00:00:00Z&to=2026-01-01T00:00:00Z", bearer: Admin);

            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.IsFalse(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
        }

        [TestMethod]
        public async Task A_log_that_fails_to_read_answers_503_without_exception_text()
        {
            Start(log: new UnreadableAuditLog());

            var response = await Send(HttpMethod.Get, "/api/audit", bearer: Admin);
            var text = await response.Content.ReadAsStringAsync();

            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode, text);
            using var doc = JsonDocument.Parse(text);
            Assert.IsFalse(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
            Assert.IsFalse(text.Contains("SECRET-PATH", StringComparison.Ordinal), "exception text leaked");
        }

        [TestMethod]
        public async Task A_log_that_cannot_be_constructed_answers_503()
        {
            Start(extra: services =>
            {
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAuditLog>(_ => throw new InvalidOperationException("SECRET-PATH broken"));
            });

            var response = await Send(HttpMethod.Get, "/api/audit", bearer: Admin);
            var text = await response.Content.ReadAsStringAsync();

            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode, text);
            Assert.IsFalse(text.Contains("SECRET-PATH", StringComparison.Ordinal));
        }

        // ---------------------------------------------------------------- startup validation

        private WebApplicationFactory<Program> Factory(IDictionary<string, string> settings)
        {
            var dir = TempDir("cfgaudit-hard-start-");
            AuthTestHost.Seed(Path.Combine(dir, "config"));
            var values = new Dictionary<string, string>
            {
                ["ConfigSource:Path"] = Path.Combine(dir, "config"),
                ["ApiKeys:StorePath"] = Path.Combine(dir, "data", "api-keys.json"),
                ["Audit:Path"] = Path.Combine(dir, "audit", "audit.jsonl")
            };
            foreach (var pair in settings) values[pair.Key] = pair.Value?.Replace("{dir}", dir);
            return new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(values)));
        }

        [TestMethod]
        [DataRow("Audit:MaxBytes", "1023", "Audit:MaxBytes")]
        [DataRow("Audit:MaxBytes", "0", "Audit:MaxBytes")]
        [DataRow("Audit:MaxFiles", "0", "Audit:MaxFiles")]
        [DataRow("Audit:MaxFiles", "-1", "Audit:MaxFiles")]
        public void Invalid_rotation_settings_fail_startup(string setting, string value, string expected)
        {
            using var factory = Factory(new Dictionary<string, string> { [setting] = value });

            var ex = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
            StringAssert.Contains(ex.Message, expected);
        }

        [TestMethod]
        [DataRow("ApiKeys:StorePath")]
        [DataRow("Auth:Local:UsersPath")]
        [DataRow("Auth:Local:SigningKeyPath")]
        public void Audit_path_equal_to_a_credential_file_fails_startup_in_any_mode(string setting)
        {
            var file = Path.Combine("{dir}", "data", "secret.file");
            var audit = OperatingSystem.IsWindows() ? Path.Combine("{dir}", "DATA", ".", "SECRET.FILE") : Path.Combine("{dir}", "data", ".", "secret.file");
            using var factory = Factory(new Dictionary<string, string> { [setting] = file, ["Audit:Path"] = audit });

            var ex = Assert.Throws<InvalidOperationException>(() => factory.CreateClient());
            StringAssert.Contains(ex.Message, "Audit:Path");
            StringAssert.Contains(ex.Message, setting);
        }

        [TestMethod]
        public void Disabled_audit_ignores_its_other_settings()
        {
            using var factory = Factory(new Dictionary<string, string> { ["Audit:Enabled"] = "false", ["Audit:MaxBytes"] = "1", ["Audit:MaxFiles"] = "0" });

            using var client = factory.CreateClient();
        }

        // ---------------------------------------------------------------- test doubles

        private sealed class ManualTime : TimeProvider
        {
            private DateTimeOffset _now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
            public override DateTimeOffset GetUtcNow() => _now;
            public void Advance(TimeSpan by) => _now += by;
        }

        private sealed class ListLogger : ILogger
        {
            public List<string> Messages { get; } = new List<string>();
            public List<LogLevel> Levels { get; } = new List<LogLevel>();
            public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
            {
                Levels.Add(logLevel);
                Messages.Add(formatter(state, exception));
            }
        }

        private sealed class UnreadableAuditLog : IAuditLog
        {
            public Task AppendAsync(AuditEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;

            public Task<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default)
                => throw new UnauthorizedAccessException("Access to SECRET-PATH denied");
        }
    }
}
