using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ConfigServer.Tests.Api
{
    /// <summary>Creating and deleting applications (POST api/apps, DELETE api/apps/{app}).</summary>
    [TestClass]
    public class ApplicationsApiTests
    {
        private static readonly string[] Writer = { "config:write" };

        private AuthTestHost _host;

        [TestInitialize]
        public void Setup()
        {
            _host = new AuthTestHost();
            var app = Path.Combine(_host.Dir, "source");
            Directory.CreateDirectory(app);
            File.WriteAllText(Path.Combine(app, "default.yaml"), "# keep me\nname: source\ntimeout: 30\n");
            File.WriteAllText(Path.Combine(app, "prd.yaml"), "timeout: 60\n");
            File.WriteAllText(Path.Combine(app, "_variables.json"), "{\"variables\":[{\"key\":\"timeout\",\"type\":\"number\"}]}");
        }

        [TestCleanup]
        public void Cleanup() => _host.Dispose();

        private Task<HttpResponseMessage> Send(HttpMethod method, string url, string[] roles, object body = null)
            => _host.Client.SendAsync(AuthTestHost.Request(method, url, bearer: _host.Token(roles),
                json: body == null ? null : JsonSerializer.Serialize(body)));

        private Task<HttpResponseMessage> Create(object body, string[] roles = null)
            => Send(HttpMethod.Post, "/api/apps", roles ?? Writer, body);

        private string Read(string app, string file) => File.ReadAllText(Path.Combine(_host.Dir, app, file));

        private bool Exists(string app) => Directory.Exists(Path.Combine(_host.Dir, app));

        [TestMethod]
        public async Task Create_writes_default_and_empty_environment_files()
        {
            var response = await Create(new { name = "orders", format = "yaml", environments = new[] { "dev", "prd", "DEV" } });

            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            CollectionAssert.AreEquivalent(new[] { "default.yaml", "dev.yaml", "prd.yaml" },
                Directory.GetFiles(Path.Combine(_host.Dir, "orders")).Select(Path.GetFileName).ToArray());
            var merged = await Send(HttpMethod.Get, "/config/orders/dev", Writer);
            Assert.AreEqual(HttpStatusCode.OK, merged.StatusCode);
        }

        [TestMethod]
        [DataRow("json")]
        [DataRow("env")]
        public async Task Create_empty_app_serves_config_in_each_format(string format)
        {
            var response = await Create(new { name = "orders", format, environments = new[] { "dev" } });

            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            Assert.AreEqual(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/config/orders/dev", Writer)).StatusCode);
        }

        [TestMethod]
        public async Task Create_from_content()
        {
            var response = await Create(new { name = "orders", content = "{\"a\":1}" });

            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            Assert.AreEqual("{\"a\":1}", Read("orders", "default.json"));
        }

        [TestMethod]
        public async Task Create_copying_keeps_text_and_variables_but_no_overrides()
        {
            var response = await Create(new { name = "orders", format = "yaml", copyFrom = "source" });

            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
            StringAssert.Contains(Read("orders", "default.yaml"), "# keep me");
            StringAssert.Contains(Read("orders", "_variables.json"), "timeout");
            Assert.IsFalse(File.Exists(Path.Combine(_host.Dir, "orders", "prd.yaml")));
        }

        [TestMethod]
        public async Task Create_copying_converts_the_format()
        {
            var response = await Create(new { name = "orders", format = "json", copyFrom = "source" });

            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            using var doc = JsonDocument.Parse(Read("orders", "default.json"));
            Assert.AreEqual(30, doc.RootElement.GetProperty("timeout").GetInt32());
        }

        [TestMethod]
        [DataRow("source")]
        [DataRow("SOURCE")]
        public async Task Create_existing_name_conflicts_and_changes_nothing(string name)
        {
            var response = await Create(new { name, content = "{}" });

            Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
            Assert.IsFalse(File.Exists(Path.Combine(_host.Dir, "source", "default.json")));
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("a/b")]
        [DataRow("..")]
        [DataRow("source.")]
        [DataRow("_hidden")]
        public async Task Create_rejects_bad_names(string name)
            => Assert.AreEqual(HttpStatusCode.BadRequest, (await Create(new { name })).StatusCode);

        [TestMethod]
        public async Task Create_rejects_bad_requests_without_writing()
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Create(new { name = "orders", format = "xml" })).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Create(new { name = "orders", content = "{" })).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Create(new { name = "orders", content = "{}", copyFrom = "source" })).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Create(new { name = "orders", copyFrom = "nope" })).StatusCode);
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Create(new { name = "orders", environments = new[] { "default" } })).StatusCode);
            Assert.IsFalse(Exists("orders"));
        }

        [TestMethod]
        public async Task Create_needs_write_on_every_environment_of_the_new_name()
        {
            var denied = new[] { "config:write:orders:dev", "config:write:source" };
            Assert.AreEqual(HttpStatusCode.Forbidden, (await Create(new { name = "orders" }, denied)).StatusCode);
            Assert.AreEqual(HttpStatusCode.Forbidden, (await Create(new { name = "orders" }, new[] { "config:read" })).StatusCode);
            Assert.IsFalse(Exists("orders"));
            Assert.AreEqual(HttpStatusCode.Created, (await Create(new { name = "orders" }, new[] { "config:write:orders" })).StatusCode);
        }

        [TestMethod]
        public async Task Create_cannot_copy_an_application_the_caller_cannot_read()
        {
            var response = await Create(new { name = "orders", copyFrom = "source" }, new[] { "config:write:orders" });

            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.IsFalse(Exists("orders"));
        }

        [TestMethod]
        public async Task Delete_removes_the_directory()
        {
            var response = await Send(HttpMethod.Delete, "/api/apps/source", new[] { "config:write:source" });

            Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
            Assert.IsFalse(Exists("source"));
            Assert.AreEqual(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, "/api/apps/source", Writer)).StatusCode);
        }

        [TestMethod]
        public async Task Delete_needs_write_on_every_environment()
        {
            var response = await Send(HttpMethod.Delete, "/api/apps/source", new[] { "config:write:source:prd", "config:read" });

            Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.IsTrue(Exists("source"));
        }

        [TestMethod]
        public async Task Delete_matches_the_name_exactly_and_skips_unrelated_folders()
        {
            Directory.CreateDirectory(Path.Combine(_host.Dir, "notes"));
            File.WriteAllText(Path.Combine(_host.Dir, "notes", "readme.txt"), "x");

            Assert.AreEqual(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, "/api/apps/Source", Writer)).StatusCode);
            Assert.AreEqual(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, "/api/apps/notes", Writer)).StatusCode);
            Assert.IsTrue(Exists("source"));
            Assert.IsTrue(Exists("notes"));
        }
    }
}
