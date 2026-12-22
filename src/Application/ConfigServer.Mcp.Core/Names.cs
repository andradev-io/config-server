using System.Text.RegularExpressions;

namespace ConfigServer.Mcp;

/// <summary>Name checks run before a URL is built (a ".." segment would collapse inside a URI). Same rules as the server.</summary>
public static partial class Names
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*\z")] private static partial Regex AppRegex();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_-]*\z")] private static partial Regex EnvironmentRegex();
    [GeneratedRegex(@"^(default|[A-Za-z0-9][A-Za-z0-9_-]*)\.(json|ya?ml|env)\z")] private static partial Regex FileRegex();

    public static string App(string? value)
        => value is { Length: <= 128 } && AppRegex().IsMatch(value) && !value.Contains("..") ? value : throw new ToolInputException("Invalid application name.");

    public static string Environment(string? value)
        => value is { Length: <= 128 } && EnvironmentRegex().IsMatch(value) && value != "default" ? value : throw new ToolInputException("Invalid environment name.");

    /// <summary>An environment name or the "default" scope.</summary>
    public static string Scope(string? value)
        => string.Equals(value, "default", StringComparison.Ordinal) ? "default" : Environment(value);

    public static string File(string? value)
        => value is { Length: <= 160 } && FileRegex().IsMatch(value) ? value : throw new ToolInputException("Invalid file name. Use default.* or {environment}.* with .json, .yaml, .yml or .env.");

    public static string Key(string? value)
        => value is { Length: > 0 and <= 512 } && value == value.Trim() && !value.StartsWith('.') && !value.EndsWith('.') && !value.Contains("..") && !value.Contains('/') && !value.Contains('\\')
            ? value : throw new ToolInputException("Invalid variable key (dotted path such as database.host).");
}

/// <summary>The arguments of a tool call are not acceptable (reported to the model as a tool error).</summary>
public sealed class ToolInputException(string message) : Exception(message);
