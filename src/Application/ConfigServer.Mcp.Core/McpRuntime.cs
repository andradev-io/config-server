using System.Text.Json.Nodes;

namespace ConfigServer.Mcp;

/// <summary>What the process found out about its key at startup (set once, before the tools are registered).</summary>
public sealed class McpRuntime
{
    /// <summary>Write tools are registered: the key has write access and the opt-out is not set.</summary>
    public bool WriteTools { get; set; }

    /// <summary>True when the key has at least one write (or admin) grant.</summary>
    public static bool HasWriteGrant(JsonNode? me)
        => me?["grants"] is JsonArray grants
           && grants.Any(g => g?["permission"]?.GetValue<string>() is "write" or "admin");
}
