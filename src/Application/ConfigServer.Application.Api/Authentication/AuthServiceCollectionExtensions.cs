using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ConfigServer.Application.Api.Configuration;
using ConfigServer.Domain.Git;
using ConfigServer.Domain.Security.ApiKeys;
using ConfigServer.Domain.Security.Local;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ConfigServer.Application.Api.Authentication
{
    public static class AuthServiceCollectionExtensions
    {
        public const string ApiKeyStorePathKey = "ApiKeys:StorePath";
        public const string DefaultApiKeyStorePath = "data/api-keys.json";

        /// <summary>
        /// Authentication (Auth:Mode None|Oidc + API keys), the config:read/write/admin policies and the API key scope filter.
        /// Throws <see cref="InvalidOperationException"/> on invalid Auth options or an API key store inside the config repository.
        /// </summary>
        public static IServiceCollection AddConfigServerAuth(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
        {
            var options = AuthOptions.Load(configuration);
            options.Validate(environment);
            services.AddSingleton(options);

            AddApiKeys(services, configuration, environment);

            var authentication = services.AddAuthentication(AuthSchemes.Selector)
                .AddPolicyScheme(AuthSchemes.Selector, "API key or bearer token", o =>
                {
                    o.ForwardDefaultSelector = context =>
                        ApiKeyAuthenticationHandler.HasApiKey(context.Request) ? AuthSchemes.ApiKey
                        : options.Mode == AuthMode.Oidc || options.Mode == AuthMode.Local ? AuthSchemes.Bearer
                        : AuthSchemes.None;
                })
                .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(AuthSchemes.ApiKey, null);

            if (options.Mode == AuthMode.None)
                authentication.AddScheme<AuthenticationSchemeOptions, NoAuthenticationHandler>(AuthSchemes.None, null);
            else if (options.Mode == AuthMode.Local)
            {
                AddLocalUsers(services, configuration, environment, options.Local);
                authentication.AddJwtBearer(AuthSchemes.Bearer, jwt => ConfigureLocalJwtBearer(jwt));
                services.AddOptions<JwtBearerOptions>(AuthSchemes.Bearer).Configure<LocalTokenService>((jwt, tokens) => tokens.ValidationParameters(jwt.TokenValidationParameters));
                services.AddHostedService<LocalUserBootstrap>();
            }
            else
                authentication.AddJwtBearer(AuthSchemes.Bearer, jwt => ConfigureJwtBearer(jwt, options.Oidc));

            // Coarse policies (permission held in at least one scope); AccessScopeFilter checks the app/environment.
            services.AddAuthorization(o =>
            {
                o.AddPolicy(ConfigPolicies.Read, p => p.RequireAuthenticatedUser().RequireClaim(ConfigClaimTypes.Role, ConfigPolicies.Read));
                o.AddPolicy(ConfigPolicies.Write, p => p.RequireAuthenticatedUser().RequireClaim(ConfigClaimTypes.Role, ConfigPolicies.Write));
                o.AddPolicy(ConfigPolicies.Admin, p => p.RequireAuthenticatedUser()
                    .RequireClaim(ConfigClaimTypes.Role, ConfigPolicies.Admin)
                    .RequireAssertion(c => !ConfigPrincipal.IsApiKey(c.User)));
                // Endpoints without [Authorize]/[AllowAnonymous] need read access.
                o.FallbackPolicy = o.GetPolicy(ConfigPolicies.Read);
            });
            services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, JsonAuthorizationResultHandler>();
            services.Configure<MvcOptions>(o => o.Filters.Add<AccessScopeFilter>());
            return services;
        }

        /// <summary>Validation parameters are added by the <see cref="LocalTokenService"/> (it owns the signing key).</summary>
        private static void ConfigureLocalJwtBearer(JwtBearerOptions jwt)
        {
            jwt.MapInboundClaims = false;
            jwt.Events = new JwtBearerEvents
            {
                OnTokenValidated = async context =>
                {
                    var username = context.Principal?.FindFirst("sub")?.Value;
                    var user = username == null ? null : await context.HttpContext.RequestServices.GetRequiredService<LocalUserManager>().GetAsync(username);
                    if (user == null || user.IsDisabled)
                    {
                        context.Fail("The user does not exist or is disabled.");
                        return;
                    }
                    ConfigPrincipal.ApplyLocalUser(context.Principal, user);
                }
            };
        }

        /// <summary>Users file (Auth:Local:UsersPath) and token service; the file must not be inside the config source.</summary>
        private static void AddLocalUsers(IServiceCollection services, IConfiguration configuration, IHostEnvironment environment, LocalAuthOptions local)
        {
            var contentRoot = ContentRoot(environment);
            var usersPath = Path.GetFullPath(local.UsersPath, contentRoot);
            var keyPath = Path.GetFullPath(local.SigningKeyPath, contentRoot);
            var configPath = configuration[ConfigSourceServiceCollectionExtensions.PathKey];
            EnsureOutside(usersPath, configPath, ConfigSourceServiceCollectionExtensions.PathKey, "Auth:Local:UsersPath");
            if (string.IsNullOrWhiteSpace(local.SigningKey))
                EnsureOutside(keyPath, configPath, ConfigSourceServiceCollectionExtensions.PathKey, "Auth:Local:SigningKeyPath");

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<ILocalUserStore>(sp =>
            {
                EnsureOutside(usersPath, sp.GetService<GitConfigSourceOptions>()?.LocalPath, "the Git config source LocalPath", "Auth:Local:UsersPath");
                return new JsonFileLocalUserStore(usersPath);
            });
            services.TryAddSingleton(sp => new LocalUserManager(sp.GetRequiredService<ILocalUserStore>(), sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton(sp => new LocalTokenService(local, contentRoot, sp.GetRequiredService<TimeProvider>()));
            services.AddSingleton(sp => new LoginThrottle(local, sp.GetRequiredService<TimeProvider>()));
        }

        private static void ConfigureJwtBearer(JwtBearerOptions jwt, OidcAuthOptions oidc)
        {
            jwt.Authority = oidc.Authority;
            if (oidc.MetadataAddress != null) jwt.MetadataAddress = oidc.MetadataAddress;
            jwt.RequireHttpsMetadata = oidc.RequireHttpsMetadata;
            // Keep raw claim names ("roles", "realm_access", ...) so Auth:Oidc:RoleClaim paths match the token.
            jwt.MapInboundClaims = false;
            jwt.TokenValidationParameters.ValidAudiences = oidc.ValidAudiences.ToArray();
            jwt.TokenValidationParameters.NameClaimType = "name";
            jwt.TokenValidationParameters.RoleClaimType = ConfigClaimTypes.Role;
            jwt.Events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(ConfigPrincipal).FullName);
                    ConfigPrincipal.ApplyOidcRoles(context.Principal, oidc, logger);
                    return Task.CompletedTask;
                }
            };
        }

        /// <summary>
        /// JSON file store at "ApiKeys:StorePath" (relative to the content root; default data/api-keys.json) unless another
        /// <see cref="IApiKeyStore"/> is registered. The file must not be inside the config source (filesystem or Git clone).
        /// </summary>
        private static void AddApiKeys(IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
        {
            var storePath = ApiKeyStorePath(configuration, environment);
            EnsureOutside(storePath, configuration[ConfigSourceServiceCollectionExtensions.PathKey], ConfigSourceServiceCollectionExtensions.PathKey, ApiKeyStorePathKey);

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IApiKeyStore>(sp =>
            {
                EnsureOutside(storePath, sp.GetService<GitConfigSourceOptions>()?.LocalPath, "the Git config source LocalPath", ApiKeyStorePathKey);
                return new JsonFileApiKeyStore(storePath);
            });
            services.TryAddSingleton(sp => new ApiKeyManager(sp.GetRequiredService<IApiKeyStore>(), sp.GetRequiredService<TimeProvider>()));
        }

        /// <summary>Full path of the API key store file ("ApiKeys:StorePath", relative to the content root).</summary>
        internal static string ApiKeyStorePath(IConfiguration configuration, IHostEnvironment environment)
        {
            var configured = configuration[ApiKeyStorePathKey];
            return Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? DefaultApiKeyStorePath : configured, ContentRoot(environment));
        }

        /// <summary>
        /// Full paths of the credential files the server may write, with their setting names: the API key store and the
        /// Auth:Local users file and signing key file (listed whatever the mode: a later switch to Local would use them).
        /// </summary>
        internal static IReadOnlyList<(string Setting, string Path)> CredentialFilePaths(IConfiguration configuration, IHostEnvironment environment)
        {
            var local = AuthOptions.Load(configuration).Local ?? new LocalAuthOptions();
            var contentRoot = ContentRoot(environment);
            return new List<(string, string)>
            {
                (ApiKeyStorePathKey, ApiKeyStorePath(configuration, environment)),
                ("Auth:Local:UsersPath", Path.GetFullPath(local.UsersPath ?? LocalAuthOptions.DefaultUsersPath, contentRoot)),
                ("Auth:Local:SigningKeyPath", Path.GetFullPath(local.SigningKeyPath ?? LocalAuthOptions.DefaultSigningKeyPath, contentRoot))
            };
        }

        private static string ContentRoot(IHostEnvironment environment) => environment?.ContentRootPath ?? Directory.GetCurrentDirectory();

        /// <summary>Throws when <paramref name="storePath"/> is inside <paramref name="configRoot"/> (no-op when the root is empty). Also used by the audit log.</summary>
        internal static void EnsureOutside(string storePath, string configRoot, string label, string setting)
        {
            if (string.IsNullOrWhiteSpace(configRoot)) return;
            var root = Path.GetFullPath(configRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (storePath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"{setting} '{storePath}' is inside the configuration source ({label} '{configRoot}'). " +
                    "Keep credentials out of the config repository: point it to a directory outside.");
        }
    }
}
