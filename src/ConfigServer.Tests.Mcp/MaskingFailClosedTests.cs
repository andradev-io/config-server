using System.Net;
using System.Text;
using ConfigServer.Mcp;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Protocol;

namespace ConfigServer.Tests.Mcp;

/// <summary>
/// An older API ignores maskSecrets=true and returns values in clear text without the X-Masked-Keys-Count confirmation.
/// Every tool and resource that asks for masked values must then refuse and never pass the body on.
/// </summary>
[TestClass]
public class MaskingFailClosedTests
{
    private const string Leak = "LEAKED-SECRET-VALUE";

    /// <summary>A config server that predates maskSecrets: same routes, values unmasked, no masking headers.</summary>
    private sealed class OldApi(List<string> seen) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.PathAndQuery;
            lock (seen) seen.Add(path);
            var p = request.RequestUri.AbsolutePath;
            string body;
            var type = "application/json";
            if (p == "/api/auth/me")
                body = "{\"name\":\"k\",\"via\":\"apikey\",\"grants\":[{\"permission\":\"write\",\"app\":\"*\",\"environment\":\"*\"}]}";
            else if (p.StartsWith("/config/web/", StringComparison.Ordinal))
                body = "{\"db\":{\"host\":\"h\",\"password\":\"" + Leak + "\"}}";
            else if (p == "/api/apps/web/files/default.json")
            {
                body = "{\"db\":{\"password\":\"" + Leak + "\"}}";
                type = "text/plain";
            }
            else if (p == "/api/apps/web/overrides")
                body = "{\"app\":\"web\",\"etag\":\"e1\",\"scopes\":[\"default\",\"dev\"],\"variables\":[{\"key\":\"db.password\",\"type\":null,\"secret\":false,\"declared\":false,"
                       + "\"values\":{\"dev\":{\"value\":\"" + Leak + "\",\"format\":\"json\",\"file\":\"dev.json\"}},\"effective\":{\"dev\":{\"value\":\"" + Leak + "\",\"from\":\"dev\"}}},"
                       + "{\"key\":\"db.host\",\"type\":null,\"secret\":false,\"declared\":false,\"values\":{},\"effective\":{}}],\"warnings\":[]}";
            else
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{\"error\":\"not found\"}") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, type) });
        }
    }

    private static async Task<(McpHarness H, List<string> Seen)> StartAsync()
    {
        var seen = new List<string>();
        return (await McpHarness.StartWithFakeApiAsync(() => new OldApi(seen)), seen);
    }

    private static void AssertRefused(CallToolResult result, string label)
    {
        Assert.IsTrue(result.IsError, label + ": " + McpHarness.Text(result));
        Assert.AreEqual(ConfigServerClient.MaskingUnsupportedMessage, McpHarness.Text(result), label);
        Assert.IsNull(result.StructuredContent, label);
        Assert.IsFalse(McpHarness.Text(result).Contains(Leak), label);
    }

    [TestMethod]
    [DataRow("get_config", "{\"app\":\"web\",\"environment\":\"dev\"}")]
    [DataRow("get_config", "{\"app\":\"web\",\"environment\":\"dev\",\"format\":\"yaml\"}")]
    [DataRow("get_config", "{\"app\":\"web\",\"environment\":\"dev\",\"format\":\"env\"}")]
    [DataRow("get_file", "{\"app\":\"web\",\"fileName\":\"default.json\"}")]
    [DataRow("compare_environments", "{\"app\":\"web\",\"left\":\"dev\",\"right\":\"prod\"}")]
    [DataRow("get_overrides_grid", "{\"app\":\"web\"}")]
    [DataRow("plan_override_changes", "{\"app\":\"web\",\"changes\":[{\"key\":\"db.host\",\"scope\":\"dev\",\"value\":\"x\"}]}")]
    public async Task Tools_refuse_an_api_that_ignores_maskSecrets(string tool, string argsJson)
    {
        var (h, seen) = await StartAsync();
        await using var _ = h;

        var args = System.Text.Json.JsonDocument.Parse(argsJson).RootElement;
        var result = await h.Call(tool, args);

        AssertRefused(result, tool);
        lock (seen) Assert.IsTrue(seen.Any(s => s.Contains("maskSecrets=true")), "the masked read must have been asked for");
    }

    [TestMethod]
    public async Task Merged_config_resource_refuses_an_api_that_ignores_maskSecrets()
    {
        var (h, _) = await StartAsync();
        await using var __ = h;

        var ex = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(async () => await h.Client.ReadResourceAsync("config://web/dev"));

        StringAssert.Contains(ex.Message, "API too old");
        Assert.IsFalse(ex.Message.Contains(Leak));
    }

    [TestMethod]
    public async Task Tools_without_values_still_work_against_the_old_api()
    {
        var (h, _) = await StartAsync();
        await using var __ = h;

        var who = await h.Call("whoami");

        Assert.IsTrue(who.IsError != true, McpHarness.Text(who));
    }

    [TestMethod]
    public async Task Current_api_confirms_masking_on_the_overrides_grid()
    {
        await using var h = await McpHarness.StartAsync();
        var http = h.Api.CreateClient();
        http.DefaultRequestHeaders.Add("X-Api-Key", h.ApiKey);

        var masked = await http.GetAsync("/api/apps/web/overrides?maskSecrets=true");
        var plain = await http.GetAsync("/api/apps/web/overrides");

        Assert.AreEqual(HttpStatusCode.OK, masked.StatusCode);
        Assert.IsTrue(masked.Headers.TryGetValues("X-Masked-Keys-Count", out var counts));
        Assert.IsTrue(int.Parse(counts!.Single()) >= 2, "db.password, vendor.blob and apiKey are masked");
        Assert.IsFalse(plain.Headers.Contains("X-Masked-Keys-Count"));
    }
}
