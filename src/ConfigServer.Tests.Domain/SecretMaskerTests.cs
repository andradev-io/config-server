using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using ConfigServer.Domain.Configuration.Formats;
using ConfigServer.Domain.Configuration.Management;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ConfigServer.Tests.Domain
{
    [TestClass]
    public class SecretMaskerTests
    {
        [TestMethod]
        [DataRow("DB_PASSWORD")]
        [DataRow("clientSecret")]
        [DataRow("accessKey")]
        [DataRow("api_key")]
        [DataRow("private_key")]
        [DataRow("key")]
        [DataRow("ConnectionStrings.Default")]
        [DataRow("auth.apiToken")]
        [DataRow("db.pwd")]
        [DataRow("storage.dsn")]
        [DataRow("secrets.anything")]
        public void Detects_credential_names(string path) => Assert.IsTrue(SecretMasker.LooksSecret(path), path);

        [TestMethod]
        [DataRow("host")]
        [DataRow("primaryKey")]
        [DataRow("sortKey")]
        [DataRow("sasl.mechanism")]
        [DataRow("thesaurus")]
        [DataRow("bypass")]
        [DataRow("replicas")]
        public void Leaves_harmless_names(string path) => Assert.IsFalse(SecretMasker.LooksSecret(path), path);

        [TestMethod]
        public void Masks_in_place_lists_paths_and_keeps_placeholders()
        {
            var tree = JsonNode.Parse("{\"a\":{\"password\":\"x\",\"host\":\"h\"},\"decl\":{\"inner\":\"y\"},\"empty\":{\"token\":\"${T}\"},\"list\":[{\"secret\":\"z\"}],\"n\":null}");

            var masked = SecretMasker.MaskTree(tree, new[] { "decl" });

            CollectionAssert.AreEqual(new[] { "a.password", "decl.inner", "list.secret" }, masked.ToArray());
            Assert.AreEqual("***", (string)tree["a"]["password"]);
            Assert.AreEqual("h", (string)tree["a"]["host"]);
            Assert.AreEqual("***", (string)tree["decl"]["inner"]);
            Assert.AreEqual("${T}", (string)tree["empty"]["token"]);
            Assert.AreEqual("***", (string)tree["list"][0]["secret"]);
        }

        private static string MaskJson(string json, out IReadOnlyList<string> keys, params string[] declared)
        {
            var tree = JsonNode.Parse(json);
            keys = SecretMasker.MaskTree(tree, declared);
            return tree.ToJsonString();
        }

        // ---- A) arrays at any depth -------------------------------------------------------------------------------------

        [TestMethod]
        public void Objects_in_arrays_of_arrays_are_walked()
        {
            var output = MaskJson("{\"list\":[[{\"password\":\"x1\",\"host\":\"h\"}],[[{\"token\":\"x2\"}]]]}", out var keys);

            Assert.IsFalse(output.Contains("x1") || output.Contains("x2"), output);
            StringAssert.Contains(output, "\"host\":\"h\"");
            CollectionAssert.AreEqual(new[] { "list.password", "list.token" }, keys.ToArray());
        }

        [TestMethod]
        public void Root_level_nested_arrays_are_walked()
        {
            var output = MaskJson("{\"a\":[[[{\"b\":[{\"c\":[[{\"secret\":\"deep\"}]]}]}]]]}", out var keys);

            Assert.IsFalse(output.Contains("deep"), output);
            CollectionAssert.AreEqual(new[] { "a.b.c.secret" }, keys.ToArray());
        }

        [TestMethod]
        public void Arrays_in_objects_in_arrays_are_walked()
        {
            var output = MaskJson("{\"servers\":[{\"name\":\"s1\",\"auth\":[{\"apiKey\":\"k1\"},{\"apiKey\":\"k2\"}],\"tags\":[\"a\",\"b\"]}]}", out var keys);

            Assert.IsFalse(output.Contains("k1") || output.Contains("k2"), output);
            StringAssert.Contains(output, "\"name\":\"s1\"");
            StringAssert.Contains(output, "\"tags\":[\"a\",\"b\"]");
            CollectionAssert.AreEqual(new[] { "servers.auth.apiKey" }, keys.ToArray(), "reported once");
        }

        [TestMethod]
        [DataRow("{\"password\":[\"a1\",\"a2\"]}")]
        [DataRow("{\"password\":[[\"a1\"],[\"a2\",[\"x\"]]]}")]
        [DataRow("{\"password\":[{\"inner\":\"a1\"},[{\"x\":\"a2\"}]]}")]
        public void Secret_named_array_masks_everything_below_it(string json)
        {
            var output = MaskJson(json, out var keys);

            Assert.AreEqual("{\"password\":\"***\"}", output);
            CollectionAssert.AreEqual(new[] { "password" }, keys.ToArray());
        }

        [TestMethod]
        public void Secret_named_object_masks_every_leaf_and_array_below_it()
        {
            var output = MaskJson("{\"credentials\":{\"user\":\"u1\",\"list\":[[\"a1\"],[{\"v\":\"a2\"}]],\"nested\":{\"deep\":[\"a3\"],\"n\":5}}}", out var keys);

            foreach (var leak in new[] { "u1", "a1", "a2", "a3", "5" }) Assert.IsFalse(output.Contains(leak), output);
            CollectionAssert.AreEqual(new[] { "credentials.user", "credentials.list", "credentials.nested.deep", "credentials.nested.n" }, keys.ToArray());
        }

        [TestMethod]
        public void Declared_path_inside_nested_arrays_is_masked()
        {
            var output = MaskJson("{\"jobs\":[[{\"target\":\"t1\",\"name\":\"n\"}]]}", out var keys, "jobs.target");

            Assert.IsFalse(output.Contains("t1"), output);
            CollectionAssert.AreEqual(new[] { "jobs.target" }, keys.ToArray());
        }

        [TestMethod]
        public void Yaml_nested_arrays_are_masked()
        {
            var yaml = "groups:\n  - - name: g1\n      password: y1\n    - - token: y2\n  - users:\n      - - secret: y3\n";

            var output = SecretMasker.MaskText(ConfigFormat.Yaml, yaml, null, out var keys);

            Assert.IsFalse(output.Contains("y1") || output.Contains("y2") || output.Contains("y3"), output);
            StringAssert.Contains(output, "g1");
            CollectionAssert.AreEquivalent(new[] { "groups.password", "groups.token", "groups.users.secret" }, keys.ToArray());
        }

        // ---- B) credentials in URL userinfo -----------------------------------------------------------------------------

        [TestMethod]
        [DataRow("https://user:pass@host/path")]
        [DataRow("postgres://app:s3cr3t@db.internal:5432/main")]
        [DataRow("amqp://guest:guest@rabbit")]
        [DataRow("redis://:onlypass@cache:6379/0")]
        [DataRow("mongodb+srv://u:p@cluster0.example.net/db?retryWrites=true")]
        [DataRow("Host=x; Url=amqp://u:p@h; Other=1")]
        [DataRow("first http://plain/ then https://u:p@h")]
        [DataRow("https://u:p@ss@host/x")]
        [DataRow("https://u:p@host?x=1")]
        [DataRow("https://u:p@host#frag")]
        public void Detects_urls_with_a_password(string value) => Assert.IsTrue(SecretNames.ContainsUrlCredentials(value), value);

        [TestMethod]
        [DataRow("https://host/path")]
        [DataRow("https://user@host")]
        [DataRow("https://user@host:8443/x")]
        [DataRow("http://host:8080/x")]
        [DataRow("a@b.com")]
        [DataRow("user:pass@host")]
        [DataRow("https://host/path?x=a:b@c")]
        [DataRow("https://host/p/a:b@c")]
        [DataRow("https://host#a:b@c")]
        [DataRow("https://user:@host")]
        [DataRow("postgres://user:${DB_PASSWORD}@db/main")]
        [DataRow("://u:p@h")]
        [DataRow("plain text")]
        [DataRow("")]
        public void Ignores_urls_without_a_password(string value) => Assert.IsFalse(SecretNames.ContainsUrlCredentials(value), value);

        [TestMethod]
        public void Url_with_password_is_masked_under_any_name()
        {
            var output = MaskJson(
                "{\"payments\":{\"gateway\":\"https://merchant:pa55@pay.example.com/v1\",\"public\":\"https://pay.example.com/v1\",\"user\":\"https://merchant@pay.example.com\"}," +
                "\"broker\":\"amqp://u:p@rabbit\",\"port\":\"http://host:8080/x\",\"mail\":\"a@b.com\",\"query\":\"https://host/path?x=a:b@c\"," +
                "\"placeholder\":\"${BROKER_URL}\",\"ref\":\"secret://vault/broker\",\"hosts\":[\"redis://:pw@c1\",\"redis://c2\"],\"n\":42}",
                out var keys);

            using var doc = System.Text.Json.JsonDocument.Parse(output);
            var root = doc.RootElement;
            Assert.AreEqual("***", root.GetProperty("payments").GetProperty("gateway").GetString());
            Assert.AreEqual("https://pay.example.com/v1", root.GetProperty("payments").GetProperty("public").GetString());
            Assert.AreEqual("https://merchant@pay.example.com", root.GetProperty("payments").GetProperty("user").GetString());
            Assert.AreEqual("***", root.GetProperty("broker").GetString());
            Assert.AreEqual("http://host:8080/x", root.GetProperty("port").GetString());
            Assert.AreEqual("a@b.com", root.GetProperty("mail").GetString());
            Assert.AreEqual("https://host/path?x=a:b@c", root.GetProperty("query").GetString());
            Assert.AreEqual("${BROKER_URL}", root.GetProperty("placeholder").GetString());
            Assert.AreEqual("secret://vault/broker", root.GetProperty("ref").GetString());
            Assert.AreEqual("***", root.GetProperty("hosts")[0].GetString());
            Assert.AreEqual("redis://c2", root.GetProperty("hosts")[1].GetString());
            CollectionAssert.AreEqual(new[] { "payments.gateway", "broker", "hosts" }, keys.ToArray());
        }

        [TestMethod]
        public void Url_with_password_inside_nested_arrays_is_masked()
        {
            var output = MaskJson("{\"clusters\":[[{\"nodes\":[[\"mongodb://u:p1@n1\"]]}]]}", out var keys);

            Assert.IsFalse(output.Contains("p1"), output);
            CollectionAssert.AreEqual(new[] { "clusters.nodes" }, keys.ToArray());
        }

        [TestMethod]
        public void Url_with_password_is_masked_in_yaml_and_env()
        {
            var yaml = SecretMasker.MaskText(ConfigFormat.Yaml, "payments:\n  gateway: https://m:yp@pay\n  public: https://pay/v1\n", null, out var yamlKeys);
            var env = SecretMasker.MaskText(ConfigFormat.Env, "PAYMENTS__GATEWAY=postgres://m:ep@db/x\nPAYMENTS__PUBLIC=https://pay/v1\nLIST__0=amqp://u:lp@r\n", null, out var envKeys);

            Assert.IsFalse(yaml.Contains("yp@"), yaml);
            StringAssert.Contains(yaml, "https://pay/v1");
            CollectionAssert.AreEqual(new[] { "payments.gateway" }, yamlKeys.ToArray());
            Assert.IsFalse(env.Contains("ep@") || env.Contains("lp@"), env);
            StringAssert.Contains(env, "https://pay/v1");
            CollectionAssert.AreEqual(new[] { "PAYMENTS.GATEWAY", "LIST" }, envKeys.ToArray());
        }

        [TestMethod]
        public void ContainsUrlCredentials_walks_nodes_and_ignores_placeholders()
        {
            Assert.IsTrue(SecretMasker.ContainsUrlCredentials(JsonNode.Parse("[[{\"a\":\"https://u:p@h\"}]]")));
            Assert.IsFalse(SecretMasker.ContainsUrlCredentials(JsonNode.Parse("[\"https://h\",1,null,{\"a\":\"secret://x\"}]")));
            Assert.IsFalse(SecretMasker.ContainsUrlCredentials(null));
        }
    }
}
