using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ConfigServer.Application.Api.Audit;
using ConfigServer.Domain.Audit;
using ConfigServer.Domain.Security.ApiKeys;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ConfigServer.Tests.Api
{
    /// <summary>Audit trail: what the middleware records (and never records) and the admin-only api/audit endpoint. Uses InMemoryAuditLog.</summary>
    [TestClass]
    public class AuditApiTests
    {
        private const string FilesAction = "api/apps/{app}/files/{fileName}";
        private const string ForgeHeader = "X-Test-Forge-User-Agent";
        private static readonly string ForgedUserAgent = "mcp-client/1.0\r\n2026-01-01 ok admin DELETE everything\u0000\u001b[31m\u2028" + new string('x', 500);

        private AuthTestHost _host;
        private InMemoryAuditLog _log;

        [TestCleanup]
        public void Cleanup() => _host?.Dispose();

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

        private async Task<string> CreateKey(string name, string permission, string[] environments = null)
        {
            var manager = _host.Factory.Services.GetRequiredService<ApiKeyManager>();
            var issued = await manager.CreateAsync(new ApiKeyCreateRequest { Name = name, Permission = permission, Environments = environments });
            return issued.Secret;
        }

        private async Task<string> KeyId(string name)
            => (await _host.Keys.ListAsync()).Single(k => k.Name == name).Id;

        private Task<HttpResponseMessage> Send(HttpMethod method, string url, string apiKey = null, string bearer = null, string json = null)
            => _host.Client.SendAsync(AuthTestHost.Request(method, url, bearer: bearer, apiKey: apiKey, json: json));

        private static string Serialized(IEnumerable<AuditEntry> entries) => JsonSerializer.Serialize(entries);

        [TestMethod]
        public async Task Mutation_by_write_key_is_recorded_with_who_what_and_outcome()
        {
            Start();
            var secret = await CreateKey("ci-writer", "write");

            var updated = await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", apiKey: secret, json: "{\"content\":\"{\\\"debug\\\":false}\"}");
            var created = await Send(HttpMethod.Put, "/api/apps/web/files/qa.json", apiKey: secret, json: "{\"content\":\"{}\"}");

            Assert.AreEqual(HttpStatusCode.NoContent, updated.StatusCode);
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
            var entries = _log.Entries;
            Assert.AreEqual(2, entries.Count);
            var entry = entries[0];
            Assert.AreEqual("ci-writer", entry.Actor);
            Assert.AreEqual("apikey", entry.Via);
            Assert.AreEqual(await KeyId("ci-writer"), entry.ActorId);
            Assert.AreEqual("PUT", entry.Method);
            Assert.AreEqual(FilesAction, entry.Action);
            Assert.AreEqual("web", entry.App);
            Assert.IsNull(entry.Environment);
            Assert.AreEqual("dev.json", entry.File);
            Assert.AreEqual(204, entry.Status);
            Assert.AreEqual("ok", entry.Outcome);
            Assert.IsNull(entry.Changes);
            Assert.IsTrue((DateTimeOffset.UtcNow - entry.At).Duration() < TimeSpan.FromMinutes(1));
            Assert.AreEqual(201, entries[1].Status);
            Assert.AreEqual("qa.json", entries[1].File);
            Assert.AreEqual("ok", entries[1].Outcome);

            var json = Serialized(entries);
            Assert.IsFalse(json.Contains(secret), "API key leaked");
            Assert.IsFalse(json.Contains("debug"), "body leaked");
        }

        [TestMethod]
        public async Task Bearer_user_mutation_records_oidc_name_and_subject()
        {
            Start();
            var token = _host.Token(new[] { "cfg-writers" });

            var response = await Send(HttpMethod.Delete, "/api/apps/web/files/dev.json", bearer: token);

            Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
            var entry = _log.Entries.Single();
            Assert.AreEqual("Alice", entry.Actor);
            Assert.AreEqual("oidc", entry.Via);
            Assert.AreEqual("user-1", entry.ActorId);
            Assert.IsNull(entry.Target);
            Assert.AreEqual("DELETE", entry.Method);
            Assert.IsFalse(Serialized(_log.Entries).Contains(token), "token leaked");
        }

        [TestMethod]
        public async Task Overrides_put_records_scope_and_keys_but_never_values()
        {
            Start();
            var secret = await CreateKey("ci-writer", "write");
            const string body = "{\"changes\":[{\"key\":\"db.password\",\"scope\":\"dev\",\"value\":\"s3cr3t-value\"},"
                + "{\"key\":\"name\",\"scope\":\"default\",\"value\":\"s3cr3t-other\"},{\"key\":\"replicas\",\"scope\":\"prod\",\"remove\":true}]}";

            var response = await Send(HttpMethod.Put, "/api/apps/web/overrides", apiKey: secret, json: body);

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var entry = _log.Entries.Single();
            Assert.AreEqual("api/apps/{app}/overrides", entry.Action);
            Assert.AreEqual("web", entry.App);
            Assert.AreEqual("ok", entry.Outcome);
            Assert.IsNull(entry.Detail);
            CollectionAssert.AreEqual(new[] { "dev:db.password", "default:name", "prod:replicas" }, entry.Changes.ToArray());

            var json = Serialized(_log.Entries);
            Assert.IsFalse(json.Contains("s3cr3t"), "value leaked into the audit entry");

            var admin = _host.Token(new[] { "cfg-admins" });
            var listed = await (await Send(HttpMethod.Get, "/api/audit", bearer: admin)).Content.ReadAsStringAsync();
            Assert.IsTrue(listed.Contains("dev:db.password"), listed);
            Assert.IsFalse(listed.Contains("s3cr3t"), "value leaked through api/audit");
        }

        [TestMethod]
        public async Task Overrides_dry_run_is_recorded_with_detail_and_changes_are_capped_and_flagged()
        {
            Start();
            var secret = await CreateKey("ci-writer", "write");
            var changes = string.Join(",", Enumerable.Range(0, 60).Select(i => $"{{\"key\":\"k{i}\",\"scope\":\"dev\",\"value\":\"s3cr3t-{i}\"}}"));

            var response = await Send(HttpMethod.Put, "/api/apps/web/overrides?dryRun=true", apiKey: secret, json: "{\"changes\":[" + changes + "]}");

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var entry = _log.Entries.Single();
            Assert.AreEqual("dryRun,changesTruncated", entry.Detail);
            Assert.AreEqual("ok", entry.Outcome);
            Assert.AreEqual(AuditItems.MaxChanges, entry.Changes.Count);
            Assert.AreEqual("dev:k0", entry.Changes[0]);
            Assert.IsFalse(Serialized(_log.Entries).Contains("s3cr3t"));
            Assert.IsFalse(File.ReadAllText(Path.Combine(_host.Dir, "web", "dev.json")).Contains("k0"), "dry run wrote");
        }

        [TestMethod]
        public async Task Scoped_key_writing_another_environment_is_recorded_as_denied()
        {
            Start();
            var secret = await CreateKey("dev-only", "write", new[] { "dev" });

            var file = await Send(HttpMethod.Put, "/api/apps/web/files/prod.json", apiKey: secret, json: "{\"content\":\"{}\"}");
            var overrides = await Send(HttpMethod.Put, "/api/apps/web/overrides", apiKey: secret,
                json: "{\"changes\":[{\"key\":\"replicas\",\"scope\":\"prod\",\"value\":\"s3cr3t-value\"}]}");

            Assert.AreEqual(HttpStatusCode.Forbidden, file.StatusCode);
            Assert.AreEqual(HttpStatusCode.Forbidden, overrides.StatusCode);
            var entries = _log.Entries;
            Assert.AreEqual(2, entries.Count);
            Assert.AreEqual("denied", entries[0].Outcome);
            Assert.AreEqual(403, entries[0].Status);
            Assert.AreEqual("dev-only", entries[0].Actor);
            Assert.AreEqual("prod.json", entries[0].File);
            Assert.AreEqual("denied", entries[1].Outcome);
            CollectionAssert.AreEqual(new[] { "prod:replicas" }, entries[1].Changes.ToArray());
            Assert.IsFalse(Serialized(entries).Contains("s3cr3t"));
        }

        [TestMethod]
        public async Task Unauthenticated_requests_are_recorded_with_null_actor()
        {
            Start();

            var write = await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", json: "{\"content\":\"{}\"}");
            var read = await Send(HttpMethod.Get, "/config/web/prod");

            Assert.AreEqual(HttpStatusCode.Unauthorized, write.StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, read.StatusCode);
            var entries = _log.Entries;
            Assert.AreEqual(2, entries.Count);
            foreach (var entry in entries)
            {
                Assert.AreEqual("unauthenticated", entry.Outcome);
                Assert.AreEqual(401, entry.Status);
                Assert.IsNull(entry.Actor);
                Assert.IsNull(entry.Via);
                Assert.IsNull(entry.ActorId);
            }
            Assert.AreEqual("config/{application}/{environment}", entries[1].Action);
            Assert.AreEqual("GET", entries[1].Method);
        }

        [TestMethod]
        public async Task Bad_api_key_is_recorded_as_unauthenticated_without_the_key()
        {
            Start();
            const string bogus = "cfs_abcdefgh_bm90LWEtcmVhbC1rZXktYnV0LWxvbmctZW5vdWdoLXRvLWxvb2stcmVhbA";

            var response = await Send(HttpMethod.Post, "/api/environments", apiKey: bogus, json: "{\"name\":\"qa\"}");

            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            var entry = _log.Entries.Single();
            Assert.AreEqual("unauthenticated", entry.Outcome);
            Assert.IsNull(entry.Actor);
            Assert.IsFalse(Serialized(_log.Entries).Contains(bogus));
        }

        [TestMethod]
        public async Task Reads_are_not_recorded_by_default()
        {
            Start();
            var secret = await CreateKey("reader", "read");

            Assert.AreEqual(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/config/web/prod", apiKey: secret)).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/apps", apiKey: secret)).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/health")).StatusCode);

            Assert.IsEmpty(_log.Entries);
        }

        [TestMethod]
        public async Task Reads_are_recorded_with_IncludeReads_but_health_never()
        {
            Start(new Dictionary<string, string> { ["Audit:IncludeReads"] = "true" });
            var secret = await CreateKey("reader", "read");

            Assert.AreEqual(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/config/web/prod?format=yaml", apiKey: secret)).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/health")).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/health?probe=1")).StatusCode);

            var entry = _log.Entries.Single();
            Assert.AreEqual("GET", entry.Method);
            Assert.AreEqual("config/{application}/{environment}", entry.Action);
            Assert.AreEqual("web", entry.App);
            Assert.AreEqual("prod", entry.Environment);
            Assert.AreEqual(200, entry.Status);
            Assert.AreEqual("ok", entry.Outcome);
            Assert.AreEqual("reader", entry.Actor);
            Assert.IsFalse(Serialized(_log.Entries).Contains("yaml"), "query string leaked");
        }

        [TestMethod]
        public async Task Unmatched_get_and_preflight_are_not_recorded()
        {
            Start(new Dictionary<string, string> { ["Audit:IncludeReads"] = "true" });
            var admin = _host.Token(new[] { "cfg-admins" });

            await Send(HttpMethod.Get, "/api/no-such-route", bearer: admin);
            await Send(HttpMethod.Get, "/wp-admin");
            await Send(HttpMethod.Options, "/api/apps");

            Assert.IsEmpty(_log.Entries);
        }

        [TestMethod]
        public async Task A_failing_log_never_fails_the_request()
        {
            Start(log: new ThrowingAuditLog());
            var secret = await CreateKey("ci-writer", "write");

            var response = await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", apiKey: secret, json: "{\"content\":\"{}\"}");
            var denied = await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", json: "{\"content\":\"{}\"}");

            Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        }

        [TestMethod]
        public async Task A_log_that_cannot_be_constructed_never_fails_the_request()
        {
            Start(extra: services =>
            {
                services.RemoveAll<IAuditLog>();
                services.AddSingleton<IAuditLog>(_ => throw new NotImplementedException("log not available"));
            });
            var secret = await CreateKey("ci-writer", "write");

            var response = await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", apiKey: secret, json: "{\"content\":\"{}\"}");

            Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        }

        [TestMethod]
        public async Task Forged_user_agent_and_route_values_are_sanitised_and_truncated()
        {
            Start(extra: services => services.AddSingleton<IStartupFilter>(new ForgeUserAgentStartupFilter()));
            var secret = await CreateKey("ci-writer", "write");

            var request = AuthTestHost.Request(HttpMethod.Put, "/api/apps/web/files/dev.json", apiKey: secret, json: "{\"content\":\"{}\"}");
            request.Headers.Add(ForgeHeader, "1");
            Assert.AreEqual(HttpStatusCode.NoContent, (await _host.Client.SendAsync(request)).StatusCode);
            var forgedRoute = await Send(HttpMethod.Put, "/api/apps/web%0Aforged%0D%1B/files/dev.json", apiKey: secret, json: "{\"content\":\"{}\"}");

            var entries = _log.Entries;
            Assert.AreEqual(2, entries.Count);
            var client = entries[0].Client;
            Assert.IsNotNull(client);
            Assert.IsTrue(client.Length <= AuditSanitizer.MaxClientLength, client);
            StringAssert.StartsWith(client, "mcp-client/1.02026-01-01 ok admin DELETE everything[31m");
            Assert.IsFalse(client.Any(c => char.IsControl(c) || c == '\u2028'), "control character kept");

            Assert.AreEqual(HttpStatusCode.BadRequest, forgedRoute.StatusCode);
            Assert.AreEqual("webforged", entries[1].App);
            Assert.AreEqual("rejected", entries[1].Outcome);
        }

        [TestMethod]
        public void Sanitizer_strips_control_characters_and_truncates()
        {
            Assert.AreEqual("abcd", AuditSanitizer.Clean("a\r\nb\u0000c\u2028\u0085d"));
            // Format characters: bidi override/isolates, zero width space/joiner, BOM, a tag character (astral).
            Assert.AreEqual("malloryadmin", AuditSanitizer.Clean("mallory\u202E\u2066\u2069\u200B\u200D\uFEFFadmin\U000E0041"));
            Assert.AreEqual("a\uFFFDb", AuditSanitizer.Clean("a\uD800b"), "lone surrogate");
            Assert.AreEqual("ab", AuditSanitizer.Clean("ab\U0001F600", 3), "a surrogate pair is never split at the cut");
            Assert.AreEqual("ab\U0001F600", AuditSanitizer.Clean("ab\U0001F600", 4));
            Assert.IsNull(AuditSanitizer.Clean(null));
            Assert.IsNull(AuditSanitizer.Clean("\r\n"));
            Assert.AreEqual(AuditSanitizer.MaxLength, AuditSanitizer.Clean(new string('y', 1000)).Length);
            Assert.AreEqual(5, AuditSanitizer.Clean("12345678", 5).Length);
        }

        [TestMethod]
        public async Task Audit_endpoint_returns_newest_first_and_filters()
        {
            Start();
            await _log.AppendAsync(Entry("alice", "web", "dev", "ok", "PUT", FilesAction, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
            await _log.AppendAsync(Entry("bob", "api", "prod", "denied", "DELETE", FilesAction, new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero)));
            await _log.AppendAsync(Entry("ci", "web", null, "rejected", "PUT", "api/apps/{app}/overrides", new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero)));
            var admin = _host.Token(new[] { "cfg-admins" });

            async Task<(string[] Actors, int Limit)> Query(string query)
            {
                var response = await Send(HttpMethod.Get, "/api/audit" + query, bearer: admin);
                var text = await response.Content.ReadAsStringAsync();
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, text);
                using var doc = JsonDocument.Parse(text);
                var actors = doc.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("actor").GetString()).ToArray();
                return (actors, doc.RootElement.GetProperty("limit").GetInt32());
            }

            var all = await Query("");
            CollectionAssert.AreEqual(new[] { "ci", "bob", "alice" }, all.Actors);
            Assert.AreEqual(100, all.Limit);
            CollectionAssert.AreEqual(new[] { "alice" }, (await Query("?actor=ALICE")).Actors);
            CollectionAssert.AreEqual(new[] { "ci", "alice" }, (await Query("?app=web")).Actors);
            CollectionAssert.AreEqual(new[] { "bob" }, (await Query("?environment=prod")).Actors);
            CollectionAssert.AreEqual(new[] { "bob" }, (await Query("?outcome=denied")).Actors);
            CollectionAssert.AreEqual(new[] { "ci" }, (await Query("?action=overrides")).Actors);
            CollectionAssert.AreEqual(new[] { "bob" }, (await Query("?action=" + Uri.EscapeDataString("DELETE api/apps"))).Actors);
            CollectionAssert.AreEqual(new[] { "bob" },
                (await Query("?from=" + Uri.EscapeDataString("2026-01-15T00:00:00Z") + "&to=" + Uri.EscapeDataString("2026-02-15T00:00:00+00:00"))).Actors);
            var limited = await Query("?limit=2");
            CollectionAssert.AreEqual(new[] { "ci", "bob" }, limited.Actors);
            Assert.AreEqual(2, limited.Limit);
            Assert.AreEqual(500, (await Query("?limit=100000")).Limit);
            Assert.AreEqual(100, (await Query("?limit=0")).Limit);

            using var doc = JsonDocument.Parse(await (await Send(HttpMethod.Get, "/api/audit?limit=1", bearer: admin)).Content.ReadAsStringAsync());
            var first = doc.RootElement.GetProperty("entries")[0];
            foreach (var field in new[] { "at", "actor", "via", "actorId", "ip", "client", "method", "action", "app", "environment", "file", "status", "outcome", "changes", "detail" })
                Assert.IsTrue(first.TryGetProperty(field, out _), field);

            // Reading the audit trail is a GET: not recorded by default.
            Assert.AreEqual(3, _log.Entries.Count);
        }

        [TestMethod]
        [DataRow("?from=yesterday")]
        [DataRow("?to=2026-13-45")]
        [DataRow("?limit=many")]
        public async Task Audit_endpoint_rejects_bad_parameters_with_error(string query)
        {
            Start();
            var admin = _host.Token(new[] { "cfg-admins" });

            var response = await Send(HttpMethod.Get, "/api/audit" + query, bearer: admin);

            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.IsFalse(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
        }

        [TestMethod]
        public async Task Audit_endpoint_is_admin_only_and_never_reachable_with_an_api_key()
        {
            Start();
            var key = await CreateKey("ci-writer", "write");

            Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/api/audit", apiKey: key)).StatusCode);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/api/audit", bearer: _host.Token(new[] { "cfg-readers" }))).StatusCode);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await Send(HttpMethod.Get, "/api/audit", bearer: _host.Token(new[] { "cfg-writers" }))).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/api/audit")).StatusCode);

            // The denied attempts are themselves recorded.
            var outcomes = _log.Entries.Select(e => e.Outcome).ToArray();
            CollectionAssert.AreEqual(new[] { "denied", "denied", "denied", "unauthenticated" }, outcomes);
            Assert.IsTrue(_log.Entries.All(e => e.Action == "api/audit"));
        }

        [TestMethod]
        public async Task Disabled_audit_records_nothing_and_endpoint_answers_501()
        {
            Start(new Dictionary<string, string> { ["Audit:Enabled"] = "false" });
            var admin = _host.Token(new[] { "cfg-admins" });

            Assert.AreEqual(HttpStatusCode.NoContent, (await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", bearer: admin, json: "{\"content\":\"{}\"}")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Put, "/api/apps/web/files/dev.json", json: "{\"content\":\"{}\"}")).StatusCode);
            var response = await Send(HttpMethod.Get, "/api/audit", bearer: admin);

            Assert.AreEqual((HttpStatusCode)501, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.IsFalse(string.IsNullOrEmpty(doc.RootElement.GetProperty("error").GetString()));
            Assert.IsEmpty(_log.Entries);
        }

        private static AuditEntry Entry(string actor, string app, string environment, string outcome, string method, string action, DateTimeOffset at)
            => new AuditEntry { At = at, Actor = actor, Via = "oidc", App = app, Environment = environment, Outcome = outcome, Method = method, Action = action, Status = 200 };

        private sealed class ThrowingAuditLog : IAuditLog
        {
            public Task AppendAsync(AuditEntry entry, CancellationToken cancellationToken = default) => throw new IOException("disk full");

            public Task<IReadOnlyList<AuditEntry>> QueryAsync(AuditQuery query, CancellationToken cancellationToken = default) => throw new IOException("disk full");
        }

        /// <summary>Puts a User-Agent with CR/LF and other control characters on marked requests (HttpClient refuses to send one).</summary>
        private sealed class ForgeUserAgentStartupFilter : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (context, nextMiddleware) =>
                {
                    if (context.Request.Headers.ContainsKey(ForgeHeader)) context.Request.Headers.UserAgent = ForgedUserAgent;
                    await nextMiddleware();
                });
                next(app);
            };
        }
    }
}
