using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ConfigServer.Application.Mcp.Http;
using ConfigServer.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace ConfigServer.Tests.Mcp;

[TestClass]
public class HttpHostTests
{
    private const string Token = "a-long-random-token-for-the-mcp-endpoint";

    private sealed class Recorder(HttpMessageHandler inner, List<HttpRequestMessage> seen) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            seen.Add(request);
            return base.SendAsync(request, cancellationToken);
        }
    }

    private static async Task<(WebApplication App, HttpClient Http)> StartAsync(McpHarness api, McpHttpOptions http)
    {
        var app = await McpHttpHost.CreateAsync([], api.Options, http,
            () => new Recorder(api.Api.Server.CreateHandler(), api.UpstreamRequests), b => b.WebHost.UseTestServer());
        await app.StartAsync();
        return (app, app.GetTestClient());
    }

    private static async Task<McpClient> ConnectAsync(HttpClient http, string? token = Token, McpClientOptions? options = null)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp"),
            AdditionalHeaders = token is null ? null : new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
        }, http);
        return await McpClient.CreateAsync(transport, options);
    }

    [TestMethod]
    public async Task Endpoint_needs_its_own_token_and_health_does_not()
    {
        await using var api = await McpHarness.StartApiOnlyAsync();
        var (app, http) = await StartAsync(api, new McpHttpOptions { AccessToken = Token });
        await using var _ = app;

        Assert.AreEqual(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
        var denied = await http.PostAsync("/mcp", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        var wrong = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("{}") };
        wrong.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "nope");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await http.SendAsync(wrong)).StatusCode);
    }

    [TestMethod]
    public void Options_refuse_to_start_without_a_token_or_with_a_short_one()
    {
        Assert.Throws<InvalidOperationException>(() => new McpHttpOptions().Validate());
        Assert.Throws<InvalidOperationException>(() => new McpHttpOptions { AccessToken = "short" }.Validate());
        new McpHttpOptions { AllowAnonymous = true }.Validate();
        new McpHttpOptions { AccessToken = Token }.Validate();
    }

    [TestMethod]
    public async Task Tools_work_over_http_with_the_server_key_and_the_inbound_token_is_never_forwarded()
    {
        await using var api = await McpHarness.StartApiOnlyAsync();
        var (app, http) = await StartAsync(api, new McpHttpOptions { AccessToken = Token });
        await using var _ = app;
        await using var client = await ConnectAsync(http);

        var result = await client.CallToolAsync("get_config", new Dictionary<string, object?> { ["app"] = "web", ["environment"] = "dev" });

        Assert.IsTrue(result.IsError != true, McpHarness.Text(result));
        Assert.IsFalse(McpHarness.Text(result).Contains(McpHarness.Secret));
        Assert.IsTrue(api.UpstreamRequests.Count > 0);
        foreach (var request in api.UpstreamRequests)
        {
            Assert.IsNull(request.Headers.Authorization, "the caller's bearer token must not reach the API");
            Assert.IsTrue(request.Headers.Contains("X-Api-Key"));
        }
    }

    [TestMethod]
    public async Task Stateful_http_supports_confirmation_for_writes()
    {
        await using var api = await McpHarness.StartApiOnlyAsync("write");
        var (app, http) = await StartAsync(api, new McpHttpOptions { AccessToken = Token });
        await using var _ = app;
        var asked = new List<string>();
        await using var client = await ConnectAsync(http, options: new McpClientOptions
        {
            Capabilities = new ClientCapabilities { Elicitation = new ElicitationCapability { Form = new FormElicitationCapability() } },
            Handlers = new McpClientHandlers
            {
                ElicitationHandler = (request, _) =>
                {
                    asked.Add(request!.Message);
                    return ValueTask.FromResult(new ElicitResult { Action = "accept", Content = new Dictionary<string, JsonElement> { ["confirm"] = JsonDocument.Parse("true").RootElement.Clone() } });
                },
            },
        });
        var plan = await client.CallToolAsync("plan_override_changes", new Dictionary<string, object?>
        {
            ["app"] = "web",
            ["changes"] = new[] { new { key = "db.host", scope = "dev", value = "http-host" } },
        });
        Assert.IsTrue(plan.IsError != true, McpHarness.Text(plan));
        var id = (string)McpHarness.Data(plan)["planId"]!;

        var applied = await client.CallToolAsync("apply_override_changes", new Dictionary<string, object?> { ["planId"] = id });

        Assert.IsTrue(applied.IsError != true, McpHarness.Text(applied));
        Assert.AreEqual(1, asked.Count);
        StringAssert.Contains(File.ReadAllText(Path.Combine(api.Dir, "web", "dev.json")), "http-host");
    }

    [TestMethod]
    public async Task Stateless_http_cannot_confirm_so_apply_refuses_and_writes_nothing()
    {
        await using var api = await McpHarness.StartApiOnlyAsync("write");
        var (app, http) = await StartAsync(api, new McpHttpOptions { AccessToken = Token, Stateless = true });
        await using var _ = app;
        await using var client = await ConnectAsync(http);
        var before = File.ReadAllText(Path.Combine(api.Dir, "web", "dev.json"));

        var plan = await client.CallToolAsync("plan_override_changes", new Dictionary<string, object?>
        {
            ["app"] = "web",
            ["changes"] = new[] { new { key = "db.host", scope = "dev", value = "x" } },
        });
        var applied = await client.CallToolAsync("apply_override_changes", new Dictionary<string, object?> { ["planId"] = McpHarness.Data(plan).TryGetPropertyValue("planId", out var id) ? (string)id! : "" });

        Assert.IsTrue(applied.IsError);
        Assert.AreEqual(before, File.ReadAllText(Path.Combine(api.Dir, "web", "dev.json")));
    }
}
