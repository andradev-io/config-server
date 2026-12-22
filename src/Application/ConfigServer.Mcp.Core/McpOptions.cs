namespace ConfigServer.Mcp;

/// <summary>Settings of the MCP server. All come from environment variables (no config file, nothing from tool arguments).</summary>
public sealed class McpOptions
{
    public const string UrlVariable = "CONFIG_SERVER_URL";
    public const string KeyVariable = "CONFIG_SERVER_API_KEY";
    public const string AllowInsecureUrlVariable = "CONFIG_SERVER_MCP_ALLOW_INSECURE_URL";

    public Uri BaseUrl { get; init; } = new("http://localhost:5000");

    /// <summary>The API key used for every call. Never accepted from a tool argument or a client.</summary>
    public string ApiKey { get; init; } = "";

    /// <summary>
    /// Opt-in: accept a plain http <see cref="BaseUrl"/> that is not loopback (the API key then travels unencrypted). Only for a
    /// private network such as a Docker compose network where the API is reachable solely by this container.
    /// </summary>
    public bool AllowInsecureUrl { get; init; }

    /// <summary>Cap of one result (config content, raw files, list sizes), in bytes.</summary>
    public int MaxBytes { get; init; } = 65536;

    /// <summary>Opt-out: never register the write tools, even when the key can write.</summary>
    public bool ReadOnly { get; init; }

    /// <summary>Opt-out: apply without a confirmation through elicitation when the client does not support it.</summary>
    public bool WriteNoConfirm { get; init; }

    /// <summary>Tool calls allowed per hour and session (loop guard).</summary>
    public int CallsPerHour { get; init; } = 200;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);

    public static McpOptions FromEnvironment(Func<string, string?>? get = null)
    {
        get ??= Environment.GetEnvironmentVariable;
        var url = get(UrlVariable);
        return new McpOptions
        {
            BaseUrl = new Uri(string.IsNullOrWhiteSpace(url) ? "http://localhost:5000" : url!.Trim()),
            ApiKey = get(KeyVariable)?.Trim() ?? "",
            MaxBytes = Int(get("CONFIG_SERVER_MCP_MAX_BYTES"), 65536),
            AllowInsecureUrl = Flag(get(AllowInsecureUrlVariable)),
            ReadOnly = Flag(get("CONFIG_SERVER_MCP_READ_ONLY")),
            WriteNoConfirm = Flag(get("CONFIG_SERVER_MCP_WRITE_NO_CONFIRM")),
            CallsPerHour = Int(get("CONFIG_SERVER_MCP_CALLS_PER_HOUR"), 200),
        };
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> with an actionable message when the settings cannot work.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            throw new InvalidOperationException($"{KeyVariable} is required: create a scoped API key in the config server and set it.");
        if (BaseUrl.Scheme is not ("http" or "https"))
            throw new InvalidOperationException($"{UrlVariable} must be an http(s) URL.");
        if (BaseUrl.Scheme != "https" && !BaseUrl.IsLoopback && !AllowInsecureUrl)
            throw new InvalidOperationException($"{UrlVariable} must use https unless it points to this machine (the API key would travel in clear text). "
                + $"On a private network only (for example a Docker compose network), set {AllowInsecureUrlVariable}=true to accept plain http.");
        if (MaxBytes < 1024) throw new InvalidOperationException("CONFIG_SERVER_MCP_MAX_BYTES must be at least 1024.");
        if (CallsPerHour < 1) throw new InvalidOperationException("CONFIG_SERVER_MCP_CALLS_PER_HOUR must be at least 1.");
    }

    private static bool Flag(string? value)
        => value is not null && (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1");

    private static int Int(string? value, int fallback)
        => int.TryParse(value, out var n) ? n : fallback;
}
