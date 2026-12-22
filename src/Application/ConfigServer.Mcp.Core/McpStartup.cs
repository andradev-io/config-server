using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace ConfigServer.Mcp;

/// <summary>Startup probe shared by the hosts: does this key have write access? Decides whether write tools are registered.</summary>
public static class McpStartup
{
    /// <summary>
    /// Calls <c>GET api/auth/me</c> once. Returns false (and logs why) when the API cannot be reached or refuses the key:
    /// write tools then stay unregistered (fail closed) and the read tools report the real error on use.
    /// </summary>
    public static async Task<bool> ProbeWriteAccessAsync(McpOptions options, ILogger logger, Func<HttpMessageHandler>? primaryHandler = null, CancellationToken ct = default)
    {
        using var http = new HttpClient(primaryHandler?.Invoke() ?? new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true);
        ConfigServerClient.Configure(http, options, ServiceCollectionExtensions.Version);
        try
        {
            var me = await new ConfigServerClient(http).GetJsonAsync("api/auth/me", ct);
            var canWrite = McpRuntime.HasWriteGrant(me);
            if (canWrite && options.ReadOnly)
                logger.LogInformation("The key can write but CONFIG_SERVER_MCP_READ_ONLY is set: write tools are not registered.");
            else if (canWrite)
                logger.LogInformation("The key has write access: write tools are registered (key {Key}).", ToolRunner.KeyPrefix(options.ApiKey));
            return canWrite && !options.ReadOnly;
        }
        catch (ApiException ex)
        {
            logger.LogWarning("Could not read the key's grants ({Message}). Write tools are not registered.", ex.Message);
            return false;
        }
    }
}
