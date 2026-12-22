using System.Linq;
using System.Text.Json.Nodes;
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
    }
}
