using ConfigServer.Mcp;

namespace ConfigServer.Application.Mcp.Http;

// Explicit entry point (no top-level Program class): the test assembly also references the API, whose Program is public.
public static class EntryPoint
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            var app = await McpHttpHost.CreateAsync(args, McpOptions.FromEnvironment(), McpHttpOptions.FromEnvironment());
            await app.RunAsync();
            return 0;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
        {
            Console.Error.WriteLine("config-server-mcp: " + ex.Message);
            return 1;
        }
    }
}
