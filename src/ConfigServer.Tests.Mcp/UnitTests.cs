using System.Text.Json.Nodes;
using ConfigServer.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ConfigServer.Tests.Mcp;

[TestClass]
public class UnitTests
{
    [TestMethod]
    public void Options_require_a_key_and_https_unless_loopback()
    {
        Assert.Throws<InvalidOperationException>(() => new McpOptions().Validate());
        Assert.Throws<InvalidOperationException>(() => new McpOptions { ApiKey = "k", BaseUrl = new Uri("http://config.example.com") }.Validate());
        new McpOptions { ApiKey = "k", BaseUrl = new Uri("http://localhost:5000") }.Validate();
        new McpOptions { ApiKey = "k", BaseUrl = new Uri("https://config.example.com") }.Validate();
    }

    [TestMethod]
    public void Plain_http_to_another_host_needs_the_explicit_opt_in()
    {
        var insecure = new McpOptions { ApiKey = "k", BaseUrl = new Uri("http://api:8080") };
        var ex = Assert.Throws<InvalidOperationException>(insecure.Validate);
        StringAssert.Contains(ex.Message, McpOptions.AllowInsecureUrlVariable);

        new McpOptions { ApiKey = "k", BaseUrl = new Uri("http://api:8080"), AllowInsecureUrl = true }.Validate();
        new McpOptions { ApiKey = "k", BaseUrl = new Uri("https://api:8443") }.Validate();
        new McpOptions { ApiKey = "k", BaseUrl = new Uri("http://127.0.0.1:5000") }.Validate();
        new McpOptions { ApiKey = "k", BaseUrl = new Uri("http://[::1]:5000") }.Validate();
        Assert.Throws<InvalidOperationException>(() => new McpOptions { ApiKey = "k", BaseUrl = new Uri("ftp://api"), AllowInsecureUrl = true }.Validate());

        McpOptions Env(string? flag) => McpOptions.FromEnvironment(k => k switch
        {
            "CONFIG_SERVER_URL" => "http://api:8080",
            "CONFIG_SERVER_API_KEY" => "k",
            "CONFIG_SERVER_MCP_ALLOW_INSECURE_URL" => flag,
            _ => null,
        });
        Assert.Throws<InvalidOperationException>(Env(null).Validate);
        Assert.Throws<InvalidOperationException>(Env("false").Validate);
        Env("true").Validate();
        Env("1").Validate();
    }

    [TestMethod]
    public void Values_that_differ_only_by_type_compare_equal()
    {
        var left = JsonNode.Parse("{\"max\":\"20\",\"min\":\"20\",\"on\":\"True\",\"ratio\":\"1.0\",\"name\":\"20\",\"n\":null}");
        var right = JsonNode.Parse("{\"max\":20,\"min\":50,\"on\":true,\"ratio\":1,\"name\":\"020\",\"n\":\"null\"}");

        var diff = TreeTools.Diff(left, right, new HashSet<string>(), 100);

        CollectionAssert.AreEqual(new[] { "max", "on" }, diff.TypeOnly.Select(k => (string)k!).ToArray());
        CollectionAssert.AreEqual(new[] { "min", "n", "name", "ratio" }, diff.Changed.Select(c => (string)c!["key"]!).ToArray());
        Assert.IsFalse(TreeTools.SameText(JsonNode.Parse("\"20\""), JsonNode.Parse("\"20 \"")), "two strings are compared as they are");
        Assert.IsTrue(TreeTools.SameText(JsonNode.Parse("false"), JsonNode.Parse("\"false\"")));
    }

    [TestMethod]
    public void Options_read_the_environment()
    {
        var env = new Dictionary<string, string?>
        {
            ["CONFIG_SERVER_URL"] = "https://c.example.com", ["CONFIG_SERVER_API_KEY"] = " cfs_ab12cd34_x ", ["CONFIG_SERVER_MCP_READ_ONLY"] = "true",
            ["CONFIG_SERVER_MCP_MAX_BYTES"] = "2048", ["CONFIG_SERVER_MCP_CALLS_PER_HOUR"] = "5",
        };
        var o = McpOptions.FromEnvironment(k => env.GetValueOrDefault(k));

        Assert.AreEqual("cfs_ab12cd34_x", o.ApiKey);
        Assert.IsTrue(o.ReadOnly);
        Assert.AreEqual(2048, o.MaxBytes);
        Assert.AreEqual(5, o.CallsPerHour);
        Assert.IsFalse(o.WriteNoConfirm);
    }

    [TestMethod]
    [DataRow("billing-service")]
    [DataRow("a.b_c-1")]
    public void Valid_app_names_pass(string name) => Assert.AreEqual(name, Names.App(name));

    [TestMethod]
    [DataRow("")]
    [DataRow("..")]
    [DataRow("a..b")]
    [DataRow("a/b")]
    [DataRow("-a")]
    public void Invalid_app_names_fail(string name) => Assert.Throws<ToolInputException>(() => Names.App(name));

    [TestMethod]
    public void Scope_accepts_default_but_environment_does_not()
    {
        Assert.AreEqual("default", Names.Scope("default"));
        Assert.Throws<ToolInputException>(() => Names.Environment("default"));
        Assert.AreEqual("dev", Names.Scope("dev"));
        Assert.Throws<ToolInputException>(() => Names.Scope("../x"));
    }

    [TestMethod]
    public void Diff_compares_leaves_and_hides_masked_values()
    {
        var left = JsonNode.Parse("{\"a\":1,\"s\":\"***\",\"o\":{\"x\":1,\"y\":[1,2]},\"gone\":true}");
        var right = JsonNode.Parse("{\"a\":2,\"s\":\"***\",\"o\":{\"x\":1,\"y\":[1,3]},\"new\":\"v\"}");

        var diff = TreeTools.Diff(left, right, new HashSet<string> { "s" }, 100);

        CollectionAssert.AreEqual(new[] { "a", "o.y" }, diff.Changed.Select(c => (string)c!["key"]!).ToArray());
        CollectionAssert.AreEqual(new[] { "new" }, diff.Added.Select(c => (string)c!["key"]!).ToArray());
        CollectionAssert.AreEqual(new[] { "gone" }, diff.Removed.Select(c => (string)c!["key"]!).ToArray());
        CollectionAssert.AreEqual(new[] { "s" }, diff.HiddenSecrets.Select(c => (string)c!).ToArray());
        Assert.IsFalse(diff.Truncated);
    }

    [TestMethod]
    public void Key_prefix_never_echoes_the_secret_part()
    {
        Assert.AreEqual("cfs_ab12cd34", ToolRunner.KeyPrefix("cfs_ab12cd34_SECRETPART"));
        Assert.AreEqual("unknown", ToolRunner.KeyPrefix("something-else"));
    }

    [TestMethod]
    public async Task Client_does_not_follow_redirects_and_shortens_error_bodies()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden) { Content = new StringContent("{\"error\":\"" + new string('x', 2000) + "\"}") });
        var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        var client = new ConfigServerClient(http);

        var ex = await Assert.ThrowsAsync<ApiException>(() => client.GetJsonAsync("api/apps", CancellationToken.None));

        Assert.AreEqual(403, ex.Status);
        Assert.IsTrue(ex.Message.Length < 700);
        StringAssert.Contains(ex.Message, "not allowed");

        var redirect = new HttpClient(new StubHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.Found))) { BaseAddress = new Uri("http://localhost") };
        var rex = await Assert.ThrowsAsync<ApiException>(() => new ConfigServerClient(redirect).GetJsonAsync("x", CancellationToken.None));
        StringAssert.Contains(rex.Message, "redirect");
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
