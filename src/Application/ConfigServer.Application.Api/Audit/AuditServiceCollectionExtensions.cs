using ConfigServer.Application.Api.Authentication;
using ConfigServer.Application.Api.Configuration;
using ConfigServer.Domain.Audit;
using ConfigServer.Domain.Git;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace ConfigServer.Application.Api.Audit
{
    public static class AuditServiceCollectionExtensions
    {
        /// <summary>
        /// Registers <see cref="AuditOptions"/> and, when Audit:Enabled (default true), an <see cref="IAuditLog"/> writing JSON
        /// lines to Audit:Path (relative to the content root; default data/audit.jsonl) unless another log is registered first.
        /// Throws <see cref="System.InvalidOperationException"/> when the path is inside the config source folder. With
        /// Audit:Enabled=false no log is registered, nothing is recorded and api/audit answers 501.
        /// </summary>
        public static IServiceCollection AddConfigServerAudit(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
        {
            var options = AuditOptions.Load(configuration, environment);
            services.AddSingleton(options);
            if (!options.Enabled) return services;

            AuthServiceCollectionExtensions.EnsureOutside(options.Path, configuration[ConfigSourceServiceCollectionExtensions.PathKey],
                ConfigSourceServiceCollectionExtensions.PathKey, AuditOptions.PathKey);
            services.TryAddSingleton<IAuditLog>(sp =>
            {
                AuthServiceCollectionExtensions.EnsureOutside(options.Path, sp.GetService<GitConfigSourceOptions>()?.LocalPath,
                    "the Git config source LocalPath", AuditOptions.PathKey);
                return new JsonlAuditLog(options.Path, options.MaxBytes, options.MaxFiles);
            });
            return services;
        }

        /// <summary>
        /// Adds <see cref="AuditMiddleware"/> when auditing is enabled. Call after authentication and before authorization.
        /// The log itself is resolved lazily per request (a failing log only produces warnings).
        /// </summary>
        public static IApplicationBuilder UseConfigServerAudit(this IApplicationBuilder app)
        {
            var options = app.ApplicationServices.GetRequiredService<AuditOptions>();
            if (!options.Enabled) return app;
            // Fail startup (not the first request) when the log would live inside the Git clone.
            AuthServiceCollectionExtensions.EnsureOutside(options.Path, app.ApplicationServices.GetService<GitConfigSourceOptions>()?.LocalPath,
                "the Git config source LocalPath", AuditOptions.PathKey);
            return app.UseMiddleware<AuditMiddleware>();
        }
    }
}
