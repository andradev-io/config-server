using System.Security.Cryptography;
using System.Text;
using ConfigServer.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ConfigServer.Application.Mcp.Http;

/// <summary>Settings of the HTTP host on top of <see cref="McpOptions"/>.</summary>
public sealed class McpHttpOptions
{
    /// <summary>
    /// Secret that callers of /mcp must send as "Authorization: Bearer ...". It is this host's own credential, checked here and
    /// never forwarded: the API is always called with the server-side API key (no token passthrough).
    /// </summary>
    public string AccessToken { get; init; } = "";

    /// <summary>Only for local use: serve /mcp without a token.</summary>
    public bool AllowAnonymous { get; init; }

    /// <summary>Stateless mode has no sessions, so the client cannot be asked to confirm writes (elicitation does not work).</summary>
    public bool Stateless { get; init; }

    public static McpHttpOptions FromEnvironment(Func<string, string?>? get = null)
    {
        get ??= Environment.GetEnvironmentVariable;
        return new McpHttpOptions
        {
            AccessToken = get("CONFIG_SERVER_MCP_HTTP_TOKEN")?.Trim() ?? "",
            AllowAnonymous = get("CONFIG_SERVER_MCP_HTTP_ALLOW_ANONYMOUS") is "true" or "1",
            Stateless = get("CONFIG_SERVER_MCP_HTTP_STATELESS") is "true" or "1",
        };
    }

    public void Validate()
    {
        if (AccessToken.Length == 0 && !AllowAnonymous)
            throw new InvalidOperationException("CONFIG_SERVER_MCP_HTTP_TOKEN is required: everyone who can reach /mcp acts with this server's API key. "
                + "Set a long random token (or CONFIG_SERVER_MCP_HTTP_ALLOW_ANONYMOUS=true for a local test).");
        if (AccessToken.Length is > 0 and < 24)
            throw new InvalidOperationException("CONFIG_SERVER_MCP_HTTP_TOKEN must be at least 24 characters.");
    }
}

public static class McpHttpHost
{
    /// <summary>Builds the app. <paramref name="configure"/> lets tests swap the server and the HTTP handler.</summary>
    public static async Task<WebApplication> CreateAsync(string[] args, McpOptions options, McpHttpOptions httpOptions,
        Func<HttpMessageHandler>? apiHandler = null, Action<WebApplicationBuilder>? configure = null)
    {
        options.Validate();
        httpOptions.Validate();

        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.ClearProviders();
        builder.Logging.AddStderrLogging();
        configure?.Invoke(builder);

        using var probeLogs = LoggerFactory.Create(l => l.AddStderrLogging());
        var writeTools = await McpStartup.ProbeWriteAccessAsync(options, probeLogs.CreateLogger("config-server-mcp"), apiHandler);
        if (writeTools && httpOptions.Stateless && !options.WriteNoConfirm)
            probeLogs.CreateLogger("config-server-mcp").LogWarning("Stateless mode cannot ask the user to confirm, so apply_override_changes will refuse every call.");

        builder.Services.AddConfigServerMcp(options, writeTools, apiHandler)
            .WithHttpTransport(o => o.Stateless = httpOptions.Stateless);

        var app = builder.Build();
        app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/mcp") && !Authorized(context, httpOptions))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                await context.Response.WriteAsJsonAsync(new { error = "A bearer token is required." });
                return;
            }
            await next();
        });
        app.MapMcp("/mcp");
        return app;
    }

    private static bool Authorized(HttpContext context, McpHttpOptions options)
    {
        if (options.AllowAnonymous && options.AccessToken.Length == 0) return true;
        var header = context.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(header[prefix.Length..].Trim()));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(options.AccessToken));
        return CryptographicOperations.FixedTimeEquals(presented, expected);
    }
}
