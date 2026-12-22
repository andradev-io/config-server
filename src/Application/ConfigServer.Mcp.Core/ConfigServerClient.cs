using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ConfigServer.Mcp;

/// <summary>The API refused or failed a call. <see cref="Message"/> is already shortened and safe to show to the model.</summary>
public sealed class ApiException(int status, string message, JsonNode? body = null) : Exception(message)
{
    public int Status { get; } = status;
    public JsonNode? Body { get; } = body;
}

/// <summary>Text answer of the API with the secret key paths it masked (X-Masked-Keys).</summary>
public sealed record TextResponse(string Body, IReadOnlyList<string> MaskedKeys, int MaskedCount);

/// <summary>
/// Thin client over the config server REST API. Every call carries the one API key of the process, so the API's grants
/// decide what is allowed; this class adds no permissions. It never follows redirects (the key would go along).
/// </summary>
public sealed class ConfigServerClient
{
    public const string HttpClientName = "config-server";
    private const int MaxResponseBytes = 4 * 1024 * 1024;
    private const int MaxErrorChars = 500;

    private readonly HttpClient _http;

    public ConfigServerClient(HttpClient http) => _http = http;

    public static void Configure(HttpClient http, McpOptions options, string version)
    {
        http.BaseAddress = options.BaseUrl;
        http.Timeout = options.Timeout;
        http.DefaultRequestHeaders.Remove("X-Api-Key");
        http.DefaultRequestHeaders.Add("X-Api-Key", options.ApiKey);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("config-server-mcp/" + version);
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("text/plain"));
    }

    public static string Esc(string segment) => Uri.EscapeDataString(segment);

    public async Task<JsonNode?> GetJsonAsync(string path, CancellationToken ct)
    {
        var (text, _) = await SendAsync(HttpMethod.Get, path, null, ct);
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    public async Task<TextResponse> GetTextAsync(string path, CancellationToken ct)
    {
        var (text, headers) = await SendAsync(HttpMethod.Get, path, null, ct);
        var keys = headers.TryGetValues("X-Masked-Keys", out var values)
            ? values.SelectMany(v => v.Split(',', StringSplitOptions.RemoveEmptyEntries)).Select(Uri.UnescapeDataString).ToList()
            : [];
        var count = headers.TryGetValues("X-Masked-Keys-Count", out var counts) && int.TryParse(counts.FirstOrDefault(), out var n) ? n : keys.Count;
        return new TextResponse(text, keys, count);
    }

    public async Task<JsonNode?> PutJsonAsync(string path, JsonNode body, CancellationToken ct)
    {
        var (text, _) = await SendAsync(HttpMethod.Put, path, body.ToJsonString(), ct);
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
    }

    private async Task<(string Text, HttpResponseHeaders Headers)> SendAsync(HttpMethod method, string path, string? json, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiException(0, "The config server did not answer in time.");
        }
        catch (HttpRequestException ex)
        {
            throw new ApiException(0, "Cannot reach the config server: " + Shorten(ex.Message));
        }

        using (response)
        {
            var text = await ReadLimitedAsync(response, ct);
            if ((int)response.StatusCode is >= 300 and < 400)
                throw new ApiException((int)response.StatusCode, "The config server answered with a redirect; redirects are not followed. Check CONFIG_SERVER_URL.");
            if (!response.IsSuccessStatusCode) throw Failure(response, text);
            return (text, response.Headers);
        }
    }

    private static async Task<string> ReadLimitedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > MaxResponseBytes)
            throw new ApiException((int)response.StatusCode, "The response is too large.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxResponseBytes) throw new ApiException((int)response.StatusCode, "The response is too large.");
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static ApiException Failure(HttpResponseMessage response, string text)
    {
        var status = (int)response.StatusCode;
        JsonNode? body = null;
        string? detail = null;
        try
        {
            body = JsonNode.Parse(text);
            detail = body is JsonObject o && o["error"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (body is JsonValue plain && plain.TryGetValue<string>(out var str)) detail = str;
        }
        catch (JsonException)
        {
            detail = text;
        }
        // API text can echo input: shortened, never interpreted.
        var reason = status switch
        {
            401 => "the API key is missing, invalid, expired or revoked",
            403 => "the API key is not allowed to do this",
            404 => "not found",
            409 => "conflict",
            501 => "not supported by the active configuration source",
            _ => "request failed"
        };
        var message = $"Config server answered {status} ({reason})" + (string.IsNullOrWhiteSpace(detail) ? "." : ": " + Shorten(detail!));
        return new ApiException(status, message, body);
    }

    private static string Shorten(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= MaxErrorChars ? line : line[..MaxErrorChars] + "…";
    }
}
