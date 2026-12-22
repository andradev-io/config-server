using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using ConfigServer.Application.Mcp.Http;
using ConfigServer.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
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

    private static async Task<(WebApplication App, HttpClient Http)> StartAsync(McpHarness api, McpHttpOptions http, string[]? args = null)
    {
        var app = await McpHttpHost.CreateAsync(args ?? [], api.Options, http,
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

    private static async Task<HttpResponseMessage> PostMcp(HttpClient http, string url, string? origin = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
        if (origin is not null) request.Headers.Add("Origin", origin);
        return await http.SendAsync(request);
    }

    private static async Task AssertForbiddenJson(HttpResponseMessage response, string expected)
    {
        Assert.AreEqual(HttpStatusCode.Forbidden, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        StringAssert.Contains(doc.RootElement.GetProperty("error").GetString(), expected);
    }

    [TestMethod]
    public async Task Foreign_host_or_origin_is_refused_before_authentication()
    {
        await using var api = await McpHarness.StartApiOnlyAsync();
        var (app, http) = await StartAsync(api, new McpHttpOptions { AccessToken = Token });
        await using var _ = app;

        await AssertForbiddenJson(await PostMcp(http, "http://attacker.example.com/mcp"), "Host not allowed");
        await AssertForbiddenJson(await PostMcp(http, "http://localhost/mcp", "http://attacker.example.com"), "Origin not allowed");
        await AssertForbiddenJson(await PostMcp(http, "http://localhost/mcp", "null"), "Origin not allowed");

        // Passing the guard means reaching the token check (401), on any loopback name and port.
        foreach (var url in new[] { "http://localhost/mcp", "http://127.0.0.1:8090/mcp", "http://[::1]:5000/mcp" })
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await PostMcp(http, url)).StatusCode, url);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await PostMcp(http, "http://localhost/mcp", "http://localhost:6274")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await PostMcp(http, "http://localhost/mcp", "https://127.0.0.1")).StatusCode);
    }

    [TestMethod]
    public async Task Configured_hosts_and_origins_are_allowed()
    {
        await using var api = await McpHarness.StartApiOnlyAsync();
        var (app, http) = await StartAsync(api, new McpHttpOptions
        {
            AccessToken = Token, AllowedHosts = ["mcp:8080", "mcp.example.com"], AllowedOrigins = ["https://app.example.com"],
        });
        await using var _ = app;

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await PostMcp(http, "http://mcp:8080/mcp")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await PostMcp(http, "https://MCP.example.com/mcp", "https://app.example.com")).StatusCode);
        await AssertForbiddenJson(await PostMcp(http, "http://mcp:9999/mcp"), "Host not allowed");
        await AssertForbiddenJson(await PostMcp(http, "https://mcp.example.com/mcp", "http://app.example.com"), "Origin not allowed");

        var ok = new HttpRequestMessage(HttpMethod.Get, "http://mcp:8080/health");
        Assert.AreEqual(HttpStatusCode.OK, (await http.SendAsync(ok)).StatusCode);
    }

    [TestMethod]
    public async Task Health_answers_any_host_and_origin_for_probes()
    {
        await using var api = await McpHarness.StartApiOnlyAsync();
        var (app, http) = await StartAsync(api, new McpHttpOptions { AccessToken = Token });
        await using var _ = app;

        var probe = new HttpRequestMessage(HttpMethod.Get, "http://10.42.0.17:8080/health");
        probe.Headers.Add("Origin", "http://attacker.example.com");

        Assert.AreEqual(HttpStatusCode.OK, (await http.SendAsync(probe)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
    }

    [TestMethod]
    [DataRow("*")]
    [DataRow("*.example.com")]
    [DataRow("mcp:notaport")]
    [DataRow("mcp:0")]
    [DataRow("http://mcp")]
    public void Wildcard_or_malformed_allowed_hosts_fail_startup(string host)
        => Assert.Throws<InvalidOperationException>(() => new McpHttpOptions { AccessToken = Token, AllowedHosts = [host] }.Validate());

    [TestMethod]
    [DataRow("*")]
    [DataRow("app.example.com")]
    [DataRow("https://app.example.com/path")]
    [DataRow("null")]
    public void Wildcard_or_malformed_allowed_origins_fail_startup(string origin)
        => Assert.Throws<InvalidOperationException>(() => new McpHttpOptions { AccessToken = Token, AllowedOrigins = [origin] }.Validate());

    [TestMethod]
    public void Allowed_lists_are_read_from_the_environment()
    {
        var env = new Dictionary<string, string?>
        {
            ["CONFIG_SERVER_MCP_HTTP_ALLOWED_HOSTS"] = " mcp:8080 , mcp.example.com,",
            ["CONFIG_SERVER_MCP_HTTP_ALLOWED_ORIGINS"] = "https://app.example.com",
        };
        var o = McpHttpOptions.FromEnvironment(k => env.GetValueOrDefault(k));

        CollectionAssert.AreEqual(new[] { "mcp:8080", "mcp.example.com" }, o.AllowedHosts.ToArray());
        CollectionAssert.AreEqual(new[] { "https://app.example.com" }, o.AllowedOrigins.ToArray());
    }

    [TestMethod]
    [DataRow("--urls", "http://0.0.0.0:8080")]
    [DataRow("--urls", "http://+:8080")]
    [DataRow("--urls", "http://*:8080")]
    [DataRow("--urls", "http://[::]:8080")]
    [DataRow("--urls", "http://127.0.0.1:5000;http://mcp.example.com:5001")]
    [DataRow("--http_ports", "8080")]
    public async Task Anonymous_mode_is_refused_unless_every_address_is_loopback(string key, string value)
    {
        var options = new McpOptions { ApiKey = "k", BaseUrl = new Uri("http://localhost:5999") };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            McpHttpHost.CreateAsync([key, value], options, new McpHttpOptions { AllowAnonymous = true }, configure: b => b.WebHost.UseTestServer()));

        StringAssert.Contains(ex.Message, "CONFIG_SERVER_MCP_HTTP_ALLOW_ANONYMOUS");
    }

    [TestMethod]
    [DataRow("http://127.0.0.1:5055")]
    [DataRow("http://localhost:5055;http://[::1]:5056")]
    public async Task Anonymous_mode_starts_on_loopback_only_bindings(string urls)
    {
        await using var api = await McpHarness.StartApiOnlyAsync();
        var (app, http) = await StartAsync(api, new McpHttpOptions { AllowAnonymous = true }, ["--urls", urls]);
        await using var _ = app;
        await using var client = await ConnectAsync(http, token: null);

        Assert.IsTrue((await client.CallToolAsync("list_apps")).IsError != true);
    }

    [TestMethod]
    public void A_token_makes_the_binding_check_unnecessary()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["urls"] = "http://+:8080" }).Build();

        Assert.AreEqual("http://+:8080", RequestGuard.NonLoopbackBinding(config));
        Assert.IsFalse(new McpHttpOptions { AllowAnonymous = true, AccessToken = Token }.IsAnonymous);
        Assert.IsNull(RequestGuard.NonLoopbackBinding(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()), "Kestrel's default is localhost:5000");
    }

    [TestMethod]
    public async Task Http_server_info_reports_the_assembly_version()
    {
        await using var api = await McpHarness.StartApiOnlyAsync();
        var (app, http) = await StartAsync(api, new McpHttpOptions { AccessToken = Token });
        await using var _ = app;
        await using var client = await ConnectAsync(http);

        Assert.AreEqual(ServiceCollectionExtensions.Version, client.ServerInfo!.Version);
        Assert.AreNotEqual("1.0.0", client.ServerInfo!.Version);
    }
}
