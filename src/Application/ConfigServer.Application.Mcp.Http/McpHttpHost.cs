using System.Net;
using System.Security.Cryptography;
using System.Text;
using ConfigServer.Mcp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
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

    /// <summary>
    /// Host header values accepted besides loopback (DNS rebinding protection): "name" (any port) or "name:port", for
    /// example the compose service name "mcp:8080" or the public name a reverse proxy forwards. "*" is refused.
    /// </summary>
    public IReadOnlyList<string> AllowedHosts { get; init; } = [];

    /// <summary>Browser origins accepted besides loopback ones, such as "https://app.example.com". "*" is refused.</summary>
    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];

    public const string AllowedHostsVariable = "CONFIG_SERVER_MCP_HTTP_ALLOWED_HOSTS";
    public const string AllowedOriginsVariable = "CONFIG_SERVER_MCP_HTTP_ALLOWED_ORIGINS";
    public const string AllowAnonymousVariable = "CONFIG_SERVER_MCP_HTTP_ALLOW_ANONYMOUS";

    public static McpHttpOptions FromEnvironment(Func<string, string?>? get = null)
    {
        get ??= Environment.GetEnvironmentVariable;
        return new McpHttpOptions
        {
            AccessToken = get("CONFIG_SERVER_MCP_HTTP_TOKEN")?.Trim() ?? "",
            AllowAnonymous = get(AllowAnonymousVariable) is "true" or "1",
            Stateless = get("CONFIG_SERVER_MCP_HTTP_STATELESS") is "true" or "1",
            AllowedHosts = List(get(AllowedHostsVariable)),
            AllowedOrigins = List(get(AllowedOriginsVariable)),
        };
    }

    /// <summary>True when /mcp is served without a token.</summary>
    public bool IsAnonymous => AllowAnonymous && AccessToken.Length == 0;

    private static string[] List(string? value)
        => (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public void Validate()
    {
        foreach (var host in AllowedHosts)
            if (!RequestGuard.TryParseHost(host, out _, out _))
                throw new InvalidOperationException($"{AllowedHostsVariable}: '{host}' is not a host name or host:port (\"*\" is not accepted; list each name).");
        foreach (var origin in AllowedOrigins)
            if (RequestGuard.NormalizeOrigin(origin) is null)
                throw new InvalidOperationException($"{AllowedOriginsVariable}: '{origin}' is not an origin such as https://app.example.com (\"*\" is not accepted).");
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
        if (httpOptions.IsAnonymous && RequestGuard.NonLoopbackBinding(builder.Configuration) is { } address)
            throw new InvalidOperationException($"{McpHttpOptions.AllowAnonymousVariable}=true is accepted only when the server listens on loopback addresses only, "
                + $"but it would listen on '{address}'. Bind to http://127.0.0.1:<port> (ASPNETCORE_URLS) or set CONFIG_SERVER_MCP_HTTP_TOKEN.");

        using var probeLogs = LoggerFactory.Create(l => l.AddStderrLogging());
        var writeTools = await McpStartup.ProbeWriteAccessAsync(options, probeLogs.CreateLogger("config-server-mcp"), apiHandler);
        if (writeTools && httpOptions.Stateless && !options.WriteNoConfirm)
            probeLogs.CreateLogger("config-server-mcp").LogWarning("Stateless mode cannot ask the user to confirm, so apply_override_changes will refuse every call.");

        builder.Services.AddConfigServerMcp(options, writeTools, apiHandler)
            .WithHttpTransport(o => o.Stateless = httpOptions.Stateless);

        var app = builder.Build();
        var guard = new RequestGuard(httpOptions);
        app.Use(async (context, next) =>
        {
            // /health reveals nothing and must answer orchestrator probes (Kubernetes sends the pod IP as Host).
            var refusal = context.Request.Path.StartsWithSegments("/health") ? null : guard.Refusal(context.Request);
            if (refusal is not null)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = refusal });
                return;
            }
            await next();
        });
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
        if (options.IsAnonymous) return true;
        var header = context.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        if (!header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(header[prefix.Length..].Trim()));
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(options.AccessToken));
        return CryptographicOperations.FixedTimeEquals(presented, expected);
    }
}

/// <summary>
/// DNS rebinding protection: a web page whose name resolves to this host can make the browser call /mcp, but the browser
/// then sends that page's Host and Origin. Requests are accepted only when Host is loopback or listed, and Origin (when
/// present) is a loopback origin or listed.
/// </summary>
public sealed class RequestGuard
{
    private readonly List<(string Host, int? Port)> _hosts = [];
    private readonly HashSet<string> _origins = new(StringComparer.OrdinalIgnoreCase);

    public RequestGuard(McpHttpOptions options)
    {
        foreach (var entry in options.AllowedHosts)
            if (TryParseHost(entry, out var host, out var port)) _hosts.Add((host, port));
        foreach (var entry in options.AllowedOrigins)
            if (NormalizeOrigin(entry) is { } origin) _origins.Add(origin);
    }

    /// <summary>Null when the request may go on, else the reason (returned as 403 {error}).</summary>
    public string? Refusal(HttpRequest request)
    {
        if (!HostAllowed(request.Host))
            return $"Host not allowed. Add it to {McpHttpOptions.AllowedHostsVariable} if this server is meant to be reached by that name.";
        var origin = request.Headers.Origin.ToString();
        if (origin.Length > 0 && !OriginAllowed(origin))
            return $"Origin not allowed. Add it to {McpHttpOptions.AllowedOriginsVariable} if a browser page there should use this server.";
        return null;
    }

    private bool HostAllowed(HostString value)
    {
        if (!value.HasValue || !TryParseHost(value.Value, out var host, out var port)) return false;
        return IsLoopbackHost(host)
               || _hosts.Any(h => string.Equals(h.Host, host, StringComparison.OrdinalIgnoreCase) && (h.Port is null || h.Port == port));
    }

    private bool OriginAllowed(string origin)
    {
        var normalized = NormalizeOrigin(origin);
        if (normalized is null) return false; // includes the opaque "null" origin
        return IsLoopbackHost(new Uri(normalized).Host) || _origins.Contains(normalized);
    }

    /// <summary>"name", "name:port", "[v6]" or "[v6]:port"; wildcards, paths and bad ports are refused.</summary>
    public static bool TryParseHost(string? value, out string host, out int? port)
    {
        host = "";
        port = null;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var v = value.Trim();
        string name;
        string? portText = null;
        if (v.StartsWith('['))
        {
            var end = v.IndexOf(']');
            if (end < 0) return false;
            name = v[..(end + 1)];
            var rest = v[(end + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':') return false;
                portText = rest[1..];
            }
            if (Uri.CheckHostName(name.Trim('[', ']')) != UriHostNameType.IPv6) return false;
        }
        else
        {
            var parts = v.Split(':');
            if (parts.Length > 2) return false;
            name = parts[0];
            if (parts.Length == 2) portText = parts[1];
            // DNS names, IPv4, and container names (compose allows "_").
            if (name.Length is 0 or > 253 || !char.IsAsciiLetterOrDigit(name[0]) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) return false;
        }
        if (portText is not null)
        {
            if (!int.TryParse(portText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) || n is < 1 or > 65535)
                return false;
            port = n;
        }
        host = name.ToLowerInvariant();
        return true;
    }

    /// <summary>"scheme://host[:port]" in lower case for an http(s) origin without path, query or wildcard; null otherwise.</summary>
    public static string? NormalizeOrigin(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Contains('*')) return null;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        if (uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.UserInfo.Length > 0) return null;
        return uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
    }

    public static bool IsLoopbackHost(string host)
    {
        var bare = host.Trim('[', ']');
        return string.Equals(bare, "localhost", StringComparison.OrdinalIgnoreCase)
               || (IPAddress.TryParse(bare, out var ip) && IPAddress.IsLoopback(ip));
    }

    /// <summary>
    /// The first address the server would listen on that is not loopback, or null when every one is (urls/ASPNETCORE_URLS,
    /// Kestrel:Endpoints, and ASPNETCORE_HTTP_PORTS/HTTPS_PORTS, which listen on every interface). With nothing configured
    /// Kestrel listens on http://localhost:5000.
    /// </summary>
    public static string? NonLoopbackBinding(IConfiguration configuration)
    {
        var addresses = configuration.GetSection("Kestrel:Endpoints").GetChildren().Select(e => e["Url"]).OfType<string>().ToList();
        var urls = configuration["urls"];
        if (!string.IsNullOrWhiteSpace(urls))
            addresses.AddRange(urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        else
            foreach (var key in new[] { "http_ports", "https_ports" })
                if (!string.IsNullOrWhiteSpace(configuration[key])) return $"port {configuration[key]} on every interface ({key.ToUpperInvariant()})";

        return addresses.FirstOrDefault(a => !IsLoopbackAddress(a));
    }

    private static bool IsLoopbackAddress(string url)
    {
        var rest = url.Contains("://", StringComparison.Ordinal) ? url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..] : url;
        if (rest.StartsWith("unix:", StringComparison.OrdinalIgnoreCase) || rest.StartsWith("pipe:", StringComparison.OrdinalIgnoreCase)) return true;
        var authority = rest.Split('/')[0];
        string host;
        if (authority.StartsWith('['))
            host = authority[..(authority.IndexOf(']') is var end and > 0 ? end + 1 : authority.Length)];
        else
            host = authority.Split(':')[0];
        return host.Length > 0 && host is not ("+" or "*") && IsLoopbackHost(host);
    }
}
