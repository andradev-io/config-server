using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ConfigServer.Tests.Api
{
    [TestClass]
    public class MaskSecretsApiTests
    {
        private AuthTestHost _host;
        private string _reader;

        [TestInitialize]
        public void Setup()
        {
            _host = new AuthTestHost();
            _reader = _host.Token(new[] { "cfg-readers" });
            File.WriteAllText(Path.Combine(_host.Dir, "web", "default.json"),
                "{\"name\":\"web\",\"db\":{\"host\":\"h\",\"password\":\"p4ss\",\"url\":\"postgres://u:pw@h/db\"},\"clientSecret\":\"abc\",\"custom\":\"hidden-by-declaration\",\"empty\":{\"password\":\"${DB_PASSWORD}\"}}");
            File.WriteAllText(Path.Combine(_host.Dir, "web", "prod.json"), "{\"api_key\":\"k-123\",\"replicas\":3}");
            File.WriteAllText(Path.Combine(_host.Dir, "web", "_variables.json"),
                "{\"variables\":[{\"key\":\"custom\",\"type\":\"string\",\"secret\":true}]}");
        }

        [TestCleanup]
        public void Cleanup() => _host.Dispose();

        private Task<HttpResponseMessage> Get(string url)
            => _host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Get, url, bearer: _reader));

        [TestMethod]
        public async Task Without_the_flag_the_response_is_unchanged()
        {
            var response = await Get("/config/web/prod");
            var text = await response.Content.ReadAsStringAsync();

            StringAssert.Contains(text, "p4ss");
            StringAssert.Contains(text, "k-123");
            Assert.IsFalse(response.Headers.Contains("X-Masked-Keys"));
        }

        [TestMethod]
        public async Task Masks_declared_secrets_and_credential_names_and_lists_the_keys()
        {
            var response = await Get("/config/web/prod?maskSecrets=true");

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            Assert.AreEqual("***", root.GetProperty("db").GetProperty("password").GetString());
            Assert.AreEqual("***", root.GetProperty("clientSecret").GetString());
            Assert.AreEqual("***", root.GetProperty("custom").GetString()); // declared secret, harmless name
            Assert.AreEqual("***", root.GetProperty("api_key").GetString());
            Assert.AreEqual("***", root.GetProperty("db").GetProperty("url").GetString()); // URL with user:pass@, harmless name
            Assert.AreEqual("h", root.GetProperty("db").GetProperty("host").GetString());
            Assert.AreEqual(3, root.GetProperty("replicas").GetInt32());
            // Placeholders are not secret values.
            Assert.AreEqual("${DB_PASSWORD}", root.GetProperty("empty").GetProperty("password").GetString());

            var keys = response.Headers.GetValues("X-Masked-Keys").Single().Split(',').Select(System.Uri.UnescapeDataString).ToList();
            CollectionAssert.AreEquivalent(new[] { "db.password", "db.url", "clientSecret", "custom", "api_key" }, keys);
            Assert.AreEqual("5", response.Headers.GetValues("X-Masked-Keys-Count").Single());
        }

        private const string UrlSecretsJson =
            "{\"payments\":{\"gateway\":\"https://merchant:gw-pa55@pay.example.com/v1\",\"public\":\"https://pay.example.com/v1\"," +
            "\"user\":\"https://merchant@pay.example.com\",\"port\":\"http://pay:8080/x\",\"query\":\"https://pay/p?x=a:b@c\"}," +
            "\"queues\":[[{\"url\":\"amqp://q:nested-pw@rabbit\"}]]}";

        private void WriteUrlSecretFiles()
        {
            File.WriteAllText(Path.Combine(_host.Dir, "pay", "default.json"), UrlSecretsJson);
            File.WriteAllText(Path.Combine(_host.Dir, "pay", "prod.yaml"), "cache:\n  url: redis://:yaml-pw@cache:6379/0\n");
            File.WriteAllText(Path.Combine(_host.Dir, "pay", "dev.env"), "BROKER__URL=mongodb+srv://u:env-pw@cluster/db\nBROKER__NAME=b\n");
        }

        private static void AssertNoUrlSecrets(string text)
        {
            foreach (var leak in new[] { "gw-pa55", "nested-pw", "yaml-pw", "env-pw" })
                Assert.IsFalse(text.Contains(leak), $"{leak} leaked: {text}");
        }

        [TestMethod]
        public async Task Merged_config_masks_urls_with_a_password_in_every_format()
        {
            Directory.CreateDirectory(Path.Combine(_host.Dir, "pay"));
            WriteUrlSecretFiles();

            var response = await Get("/config/pay/prod?maskSecrets=true");
            var json = await response.Content.ReadAsStringAsync();
            var yaml = await (await Get("/config/pay/prod?maskSecrets=true&format=yaml")).Content.ReadAsStringAsync();
            var env = await (await Get("/config/pay/dev?maskSecrets=true&format=env")).Content.ReadAsStringAsync();
            var plain = await (await Get("/config/pay/prod")).Content.ReadAsStringAsync();

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, json);
            AssertNoUrlSecrets(json);
            AssertNoUrlSecrets(yaml);
            AssertNoUrlSecrets(env);
            StringAssert.Contains(plain, "gw-pa55"); // flag absent: unchanged
            using var doc = JsonDocument.Parse(json);
            var payments = doc.RootElement.GetProperty("payments");
            Assert.AreEqual("***", payments.GetProperty("gateway").GetString());
            Assert.AreEqual("https://pay.example.com/v1", payments.GetProperty("public").GetString());
            Assert.AreEqual("https://merchant@pay.example.com", payments.GetProperty("user").GetString());
            Assert.AreEqual("http://pay:8080/x", payments.GetProperty("port").GetString());
            Assert.AreEqual("https://pay/p?x=a:b@c", payments.GetProperty("query").GetString());
            Assert.AreEqual("***", doc.RootElement.GetProperty("cache").GetProperty("url").GetString());
            var keys = response.Headers.GetValues("X-Masked-Keys").Single().Split(',').Select(System.Uri.UnescapeDataString).ToList();
            CollectionAssert.AreEquivalent(new[] { "payments.gateway", "queues.url", "cache.url" }, keys);
        }

        [TestMethod]
        public async Task Raw_files_mask_urls_with_a_password_in_json_yaml_and_env()
        {
            Directory.CreateDirectory(Path.Combine(_host.Dir, "pay"));
            WriteUrlSecretFiles();

            var json = await Get("/api/apps/pay/files/default.json?maskSecrets=true");
            var yaml = await (await Get("/api/apps/pay/files/prod.yaml?maskSecrets=true")).Content.ReadAsStringAsync();
            var env = await (await Get("/api/apps/pay/files/dev.env?maskSecrets=true")).Content.ReadAsStringAsync();
            var jsonText = await json.Content.ReadAsStringAsync();

            Assert.AreEqual(HttpStatusCode.OK, json.StatusCode, jsonText);
            AssertNoUrlSecrets(jsonText);
            AssertNoUrlSecrets(yaml);
            AssertNoUrlSecrets(env);
            StringAssert.Contains(jsonText, "https://pay.example.com/v1");
            StringAssert.Contains(env, "BROKER__NAME=b");
        }

        [TestMethod]
        public async Task Overrides_grid_masks_rows_holding_a_url_with_a_password()
        {
            Directory.CreateDirectory(Path.Combine(_host.Dir, "pay"));
            WriteUrlSecretFiles();

            var plain = await (await Get("/api/apps/pay/overrides")).Content.ReadAsStringAsync();
            var response = await Get("/api/apps/pay/overrides?maskSecrets=true");
            var masked = await response.Content.ReadAsStringAsync();

            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, masked);
            StringAssert.Contains(plain, "gw-pa55");
            AssertNoUrlSecrets(masked);
            using var doc = JsonDocument.Parse(masked);
            var rows = doc.RootElement.GetProperty("variables").EnumerateArray().ToDictionary(v => v.GetProperty("key").GetString(), v => v);
            Assert.IsTrue(rows["payments.gateway"].GetProperty("secret").GetBoolean());
            Assert.IsTrue(rows["cache.url"].GetProperty("secret").GetBoolean());
            Assert.IsFalse(rows["payments.public"].GetProperty("secret").GetBoolean());
            StringAssert.Contains(masked, "https://pay.example.com/v1");
        }

        [TestMethod]
        public async Task Masks_yaml_and_env_output()
        {
            var yaml = await (await Get("/config/web/prod?maskSecrets=true&format=yaml")).Content.ReadAsStringAsync();
            var env = await (await Get("/config/web/prod?maskSecrets=true&format=env")).Content.ReadAsStringAsync();

            Assert.IsFalse(yaml.Contains("p4ss") || yaml.Contains("k-123"), yaml);
            Assert.IsFalse(env.Contains("p4ss") || env.Contains("k-123"), env);
            StringAssert.Contains(env, "***");
        }

        [TestMethod]
        public async Task Raw_file_read_can_be_masked_in_json_yaml_and_env()
        {
            File.WriteAllText(Path.Combine(_host.Dir, "web", "stg.yaml"), "# comment\ndb:\n  password: hunter2\n  host: h\n");
            File.WriteAllText(Path.Combine(_host.Dir, "web", "qa.env"), "DB__PASSWORD=hunter2\nDB__HOST=h\n");

            var json = await (await Get("/api/apps/web/files/default.json?maskSecrets=true")).Content.ReadAsStringAsync();
            var yaml = await (await Get("/api/apps/web/files/stg.yaml?maskSecrets=true")).Content.ReadAsStringAsync();
            var env = await (await Get("/api/apps/web/files/qa.env?maskSecrets=true")).Content.ReadAsStringAsync();
            var plain = await (await Get("/api/apps/web/files/stg.yaml")).Content.ReadAsStringAsync();

            Assert.IsFalse(json.Contains("p4ss") || json.Contains("hidden-by-declaration"), json);
            Assert.IsFalse(yaml.Contains("hunter2"), yaml);
            Assert.IsFalse(env.Contains("hunter2"), env);
            StringAssert.Contains(yaml, "host: h");
            StringAssert.Contains(plain, "hunter2"); // flag absent: raw
        }

        [TestMethod]
        public async Task A_file_that_does_not_parse_is_refused_not_returned_raw()
        {
            File.WriteAllText(Path.Combine(_host.Dir, "web", "bad.json"), "{\"password\": \"hunter2\",");

            var response = await Get("/api/apps/web/files/bad.json?maskSecrets=true");

            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("hunter2"));
        }

        [TestMethod]
        public async Task Scoped_key_still_gets_403_on_other_environments_with_the_flag()
        {
            var key = (await _host.CreateKeyAsync("web-dev", new[] { "web" }, new[] { "dev" })).Secret;

            var denied = await _host.Client.SendAsync(AuthTestHost.Request(HttpMethod.Get, "/config/web/prod?maskSecrets=true", apiKey: key));

            Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        [TestMethod]
        public async Task Overrides_grid_masks_credential_looking_keys_only_with_the_flag()
        {
            var plain = await (await Get("/api/apps/web/overrides")).Content.ReadAsStringAsync();
            var masked = await (await Get("/api/apps/web/overrides?maskSecrets=true")).Content.ReadAsStringAsync();

            StringAssert.Contains(plain, "k-123");
            Assert.IsFalse(masked.Contains("k-123") || masked.Contains("p4ss"), masked);
            StringAssert.Contains(masked, "db.host");
        }
    }
}
