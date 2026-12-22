using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace ConfigServer.Mcp;

public static class ServiceCollectionExtensions
{
    public static string Version { get; } =
        (typeof(ServiceCollectionExtensions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];

    /// <summary>
    /// Registers the API client, the runner and the tools, resources and prompts. Write tools are added only when
    /// <paramref name="writeTools"/> is true (the key can write and the operator did not opt out). Call before the transport.
    /// </summary>
    public static IMcpServerBuilder AddConfigServerMcp(this IServiceCollection services, McpOptions options, bool writeTools,
        Func<HttpMessageHandler>? primaryHandler = null)
    {
        options.Validate();
        services.AddSingleton(options);
        services.AddSingleton(new McpRuntime { WriteTools = writeTools });
        services.AddSingleton<ToolRunner>();
        services.AddHttpClient<ConfigServerClient>(http => ConfigServerClient.Configure(http, options, Version))
            .ConfigurePrimaryHttpMessageHandler(primaryHandler ?? (() => new HttpClientHandler { AllowAutoRedirect = false }));

        services.AddSingleton<PlanStore>();
        var builder = services.AddMcpServer(o => o.ServerInfo = new() { Name = "config-server", Version = Version })
            .WithTools<Tools.ReadTools>()
            .WithResources<Resources>()
            .WithPrompts<Prompts>();
        if (writeTools) builder.WithTools<Tools.WriteTools>();
        return builder;
    }

    /// <summary>stderr logging so stdout stays protocol-only.</summary>
    public static ILoggingBuilder AddStderrLogging(this ILoggingBuilder logging)
        => logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
}
