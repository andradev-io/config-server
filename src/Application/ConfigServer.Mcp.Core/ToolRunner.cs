using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

namespace ConfigServer.Mcp;

/// <summary>
/// Runs a tool body with the loop guard, error mapping and one audit line on stderr per call (tool, target, outcome,
/// duration, key prefix; never values). Results carry the data as structured content plus a fenced JSON text block.
/// </summary>
public sealed class ToolRunner
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly McpOptions _options;
    private readonly ILogger<ToolRunner> _logger;
    private readonly TimeProvider _time;
    private readonly Queue<DateTimeOffset> _calls = new();
    private readonly object _gate = new();

    public ToolRunner(McpOptions options, ILogger<ToolRunner> logger, TimeProvider? time = null)
    {
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public McpOptions Options => _options;

    public async Task<CallToolResult> RunAsync(string tool, string target, Func<CancellationToken, Task<JsonNode>> body, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        if (!TryTakeBudget())
        {
            Audit(tool, target, "rate-limited", null, watch);
            return Error($"Call budget exhausted ({_options.CallsPerHour} calls per hour). Wait before calling again.");
        }

        try
        {
            var data = await body(ct);
            var result = Ok(data, _options.MaxBytes);
            Audit(tool, target, result.IsError == true ? "error" : "ok", null, watch);
            return result;
        }
        catch (ToolInputException ex)
        {
            Audit(tool, target, "invalid-input", null, watch);
            return Error(ex.Message);
        }
        catch (ApiException ex)
        {
            Audit(tool, target, "error", ex.Status, watch);
            return Error(ex.Message);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "tool={Tool} unexpected failure", tool);
            Audit(tool, target, "exception", null, watch);
            return Error("Unexpected error while running the tool. See the server log.");
        }
    }

    public static CallToolResult Ok(JsonNode data, int maxBytes)
    {
        var text = data.ToJsonString(Indented);
        if (text.Length > maxBytes * 2)
            return Error($"The result is too large ({text.Length} bytes). Narrow the request (one app, one environment, a smaller query).");
        return new CallToolResult
        {
            StructuredContent = JsonSerializer.SerializeToElement(data),
            Content = [new TextContentBlock { Text = "```json\n" + text + "\n```" }],
        };
    }

    public static CallToolResult Error(string message)
        => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };

    private bool TryTakeBudget()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            while (_calls.Count > 0 && now - _calls.Peek() > TimeSpan.FromHours(1)) _calls.Dequeue();
            if (_calls.Count >= _options.CallsPerHour) return false;
            _calls.Enqueue(now);
            return true;
        }
    }

    private void Audit(string tool, string target, string outcome, int? status, Stopwatch watch)
        => _logger.LogInformation("audit tool={Tool} target={Target} outcome={Outcome} status={Status} ms={Ms} key={Key}",
            tool, target, outcome, status?.ToString() ?? "-", watch.ElapsedMilliseconds, KeyPrefix(_options.ApiKey));

    /// <summary>"cfs_ab12cd34_..." => "cfs_ab12cd34"; anything else is not echoed.</summary>
    public static string KeyPrefix(string key)
    {
        var parts = key.Split('_');
        return parts.Length >= 3 && parts[0] == "cfs" ? parts[0] + "_" + parts[1] : "unknown";
    }
}
