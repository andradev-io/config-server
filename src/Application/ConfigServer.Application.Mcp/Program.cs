using ConfigServer.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// stdio MCP server. Reads CONFIG_SERVER_URL and CONFIG_SERVER_API_KEY from the environment; stdout carries only the protocol.
McpOptions options;
try
{
    options = McpOptions.FromEnvironment();
    options.Validate();
}
catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
{
    Console.Error.WriteLine("config-server-mcp: " + ex.Message);
    return 1;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddStderrLogging();

using var probeLogs = LoggerFactory.Create(l => l.AddStderrLogging());
var writeTools = await McpStartup.ProbeWriteAccessAsync(options, probeLogs.CreateLogger("config-server-mcp"));

builder.Services.AddConfigServerMcp(options, writeTools).WithStdioServerTransport();
await builder.Build().RunAsync();
return 0;
