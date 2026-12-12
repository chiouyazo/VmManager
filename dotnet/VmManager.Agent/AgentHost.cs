using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using MudBlazor.Services;
using Serilog;
using VmManager.Agent.Auth;
using VmManager.Agent.Components;
using VmManager.Agent.Components.Auth;
using VmManager.Agent.Endpoints;
using VmManager.Agent.Hubs;
using VmManager.Agent.Services;
using VmManager.Agent.Services.Helper;
using VmManager.Agent.Services.Rdp;
using VmManager.Agent.Services.Rdp.WebTunnel;
using VmManager.Backends.Shared;

namespace VmManager.Agent;

public static class AgentHost
{
    public static async Task RunAsync(string[] args, CancellationToken cancellationToken = default)
    {
        Log.Information("AgentHost.RunAsync starting");

        RdpCredSspConnectionHandler? rdpHandler = null;

        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        builder.Host.UseSerilog();
        builder.WebHost.UseStaticWebAssets();

        int httpPort = builder.Configuration.GetValue("VmManager:HttpPort", 18275);

        int rdpProxyPort = builder.Configuration.GetValue("VmManager:RdpProxyPort", 13389);
        RdpConnectionLimiter? rdpLimiter = null;
        RdpHttpPortSniffer rdpSniffer = new RdpHttpPortSniffer(
            () => rdpHandler!,
            () => rdpLimiter!
        );

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxConcurrentConnections ??= builder.Configuration.GetValue(
                "VmManager:MaxConcurrentConnections",
                2000
            );
            kestrel.ListenAnyIP(
                httpPort,
                listenOptions =>
                {
                    if (rdpProxyPort > 0)
                        listenOptions.Use(next => context => rdpSniffer.InvokeAsync(context, next));
                }
            );
        });

        Log.Information("AgentHost: configuring services");

        if (OperatingSystem.IsWindows())
            builder.Services.AddWindowsService();
        else if (OperatingSystem.IsLinux())
            builder.Host.UseSystemd();
        string? vmBackend = ReadVmBackendFromSettings();
        builder.Services.AddBackendServices(vmBackend);
        builder.Services.AddCatalogServices();
        builder.Services.AddAgentServices(vmBackend);

        string dataProtectionDir = Path.Combine(AppPaths.DefaultDataDir, "keys");
        builder
            .Services.AddDataProtection()
            .SetApplicationName("VmManager")
            .PersistKeysToFileSystem(new DirectoryInfo(dataProtectionDir));

        builder
            .Services.AddAuthentication(AuthSchemes.Smart)
            .AddPolicyScheme(
                AuthSchemes.Smart,
                null,
                options =>
                {
                    options.ForwardDefaultSelector = context =>
                    {
                        if (Features.Tokens.BearerTokenReader.TryRead(context.Request, out _))
                            return AuthSchemes.Bearer;

                        bool hasBasicHeader =
                            context
                                .Request.Headers.Authorization.FirstOrDefault()
                                ?.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) == true;
                        return
                            !hasBasicHeader
                            && context.Request.Cookies.ContainsKey(AuthSchemes.CookieName)
                            ? AuthSchemes.Cookie
                            : AuthSchemes.Basic;
                    };
                }
            )
            .AddScheme<AuthenticationSchemeOptions, BasicAuthenticationHandler>(
                AuthSchemes.Basic,
                null
            )
            .AddScheme<AuthenticationSchemeOptions, Features.Tokens.BearerAuthenticationHandler>(
                AuthSchemes.Bearer,
                null
            )
            .AddCookie(
                AuthSchemes.Cookie,
                options =>
                {
                    options.Cookie.Name = AuthSchemes.CookieName;
                    options.Cookie.HttpOnly = true;
                    options.Cookie.SameSite = SameSiteMode.Strict;
                    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                    options.ExpireTimeSpan = TimeSpan.FromDays(14);
                    options.SlidingExpiration = true;
                    options.Events.OnRedirectToLogin = context =>
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    };
                    options.Events.OnRedirectToAccessDenied = context =>
                    {
                        context.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return Task.CompletedTask;
                    };
                    options.Events.OnValidatePrincipal = async context =>
                    {
                        UserService users =
                            context.HttpContext.RequestServices.GetRequiredService<UserService>();
                        UserAccount? account = users.GetByUsername(
                            context.Principal?.Identity?.Name ?? ""
                        );
                        string? stamp = context
                            .Principal?.FindFirst(AuthSchemes.PasswordStampClaim)
                            ?.Value;
                        if (
                            account == null
                            || !string.Equals(
                                stamp,
                                account.PasswordStamp,
                                StringComparison.Ordinal
                            )
                        )
                        {
                            context.RejectPrincipal();
                            await context.HttpContext.SignOutAsync(AuthSchemes.Cookie);
                            return;
                        }
                        context.ReplacePrincipal(UserPrincipalFactory.Create(account));
                    };
                }
            );

        builder.Services.AddSingleton<IAuthorizationHandler, PermissionHandler>();
        builder.Services.AddAuthorization(options =>
        {
            options.DefaultPolicy = new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build();

            foreach (string permission in Permission.All)
            {
                options.AddPolicy(
                    permission,
                    policy => policy.AddRequirements(new PermissionRequirement(permission))
                );
            }

            options.AddPolicy(
                AuthPolicies.VmViewAny,
                policy =>
                    policy.RequireAssertion(context =>
                        context.User.IsInRole("Admin")
                        || context.User.HasClaim(
                            Permission.PermissionClaimType,
                            Permission.VmViewOwn
                        )
                        || context.User.HasClaim(
                            Permission.PermissionClaimType,
                            Permission.VmViewAll
                        )
                    )
            );
        });

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddControllers().AddApplicationPart(typeof(AgentHost).Assembly);
        builder.Services.AddSignalR();
        builder.Services.AddHealthChecks();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddMudServices();
        builder.Services.AddScoped<BasicAuthStateProvider>();
        builder.Services.AddScoped<AuthenticationStateProvider>(sp =>
            sp.GetRequiredService<BasicAuthStateProvider>()
        );
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(options =>
        {
            string xmlFile = Path.ChangeExtension(typeof(AgentHost).Assembly.Location, ".xml");
            if (File.Exists(xmlFile))
                options.IncludeXmlComments(xmlFile);
        });
        builder.Services.AddCors();
        builder
            .Services.AddOptions<CorsOptions>()
            .Configure<SettingsService>(
                (options, settings) =>
                    options.AddDefaultPolicy(policy =>
                        policy
                            .SetIsOriginAllowed(origin =>
                                OriginPolicy.IsConfiguredOrigin(
                                    origin,
                                    settings.Load().EffectiveSecurity
                                )
                            )
                            .AllowAnyMethod()
                            .AllowAnyHeader()
                            .AllowCredentials()
                    )
            );
        builder
            .Services.AddOptions<CookieAuthenticationOptions>(AuthSchemes.Cookie)
            .Configure<SettingsService>(
                (options, settings) =>
                    options.Cookie.SecurePolicy = settings.Load().EffectiveSecurity.RequireHttps
                        ? CookieSecurePolicy.Always
                        : CookieSecurePolicy.SameAsRequest
            );
        builder
            .Services.AddOptions<ForwardedHeadersOptions>()
            .Configure<SettingsService>(
                (options, settings) =>
                {
                    options.ForwardedHeaders =
                        ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                    foreach (string entry in settings.Load().EffectiveSecurity.KnownProxies)
                    {
                        string trimmed = entry.Trim();
                        if (
                            System.Net.IPNetwork.TryParse(trimmed, out System.Net.IPNetwork network)
                        )
                        {
                            if (trimmed.Contains('/'))
                                options.KnownIPNetworks.Add(network);
                            else
                                options.KnownProxies.Add(network.BaseAddress);
                        }
                    }
                }
            );
        builder.Services.AddSingleton<IUserIdProvider, NameUserIdProvider>();

        Log.Information("AgentHost: building app");
        WebApplication app = builder.Build();

        rdpHandler = app.Services.GetRequiredService<RdpCredSspConnectionHandler>();
        rdpLimiter = app.Services.GetRequiredService<RdpConnectionLimiter>();

        SettingsService settingsService = app.Services.GetRequiredService<SettingsService>();
        GuestNetworkPolicy.Configure(() => settingsService.Load().EffectiveSecurity);
        DataDirectoryHardener.Harden(AppPaths.DefaultDataDir);
        app.UseForwardedHeaders();
        app.UseMiddleware<SecurityHeadersMiddleware>();
        app.UseMiddleware<HttpsEnforcementMiddleware>();
        app.Use(
            async (context, next) =>
            {
                if (context.Request.Path == "/" && Auth.VmHostRequest.IsVmHost(context))
                    context.Request.Path = "/guac";
                await next();
            }
        );
        app.UseMiddleware<Auth.VmHostPathGuardMiddleware>();
        app.UseRouting();
        app.UseCors();
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.UseMiddleware<WebSocketOriginMiddleware>();
        app.UseAuthentication();
        app.Use(
            async (context, next) =>
            {
                if (
                    context.Items.TryGetValue(
                        Auth.BasicAuthenticationHandler.ThrottledItem,
                        out object? seconds
                    ) && seconds is int retry
                )
                {
                    context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    context.Response.Headers.RetryAfter = retry.ToString();
                    return;
                }
                await next();
            }
        );
        app.UseMiddleware<Auth.MustChangePasswordMiddleware>();
        app.UseAuthorization();
        app.UseAntiforgery();
        try
        {
            app.MapStaticAssets();
        }
        catch
        {
            app.UseStaticFiles();
        }
        app.UseWhen(
            context => context.Request.Path.StartsWithSegments("/swagger"),
            branch =>
                branch.Use(
                    async (context, next) =>
                    {
                        if (!context.User.Identity?.IsAuthenticated ?? true)
                        {
                            context.Response.StatusCode = 401;
                            context.Response.Headers.Append(
                                "WWW-Authenticate",
                                "Basic realm=\"VmManager\""
                            );
                            return;
                        }
                        await next();
                    }
                )
        );
        app.UseSwagger();
        app.UseSwaggerUI();
        app.MapControllers();
        app.MapHub<ProgressHub>("/hubs/progress").RequireAuthorization();
        app.MapAuthEndpoints();
        app.MapHealthChecks("/health").AllowAnonymous();
        app.MapRdpEndpoints();
        app.MapPrometheusEndpoints();
        app.MapPoolMetrics();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode().AllowAnonymous();

        if (rdpProxyPort > 0)
        {
            RdpProxyListener rdpProxyListener = app.Services.GetRequiredService<RdpProxyListener>();
            _ = Task.Run(
                async () =>
                {
                    try
                    {
                        await rdpProxyListener.StartAsync(rdpProxyPort, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "RDP proxy listener crashed");
                    }
                },
                cancellationToken
            );
        }

        Log.Information(
            "AgentHost: starting (HTTP+RDP :{HttpPort}{StandaloneRdp})",
            httpPort,
            rdpProxyPort > 0 ? ", standalone RDP :" + rdpProxyPort : ""
        );
        Task runTask = app.RunAsync();
        cancellationToken.Register(() => app.StopAsync().GetAwaiter().GetResult());
        await runTask;
    }

    private static string? ReadVmBackendFromSettings()
    {
        string settingsPath = Path.Combine(AppPaths.DefaultDataDir, "settings.json");
        if (!File.Exists(settingsPath))
            return null;

        try
        {
            string json = File.ReadAllText(settingsPath);
            JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("VmBackend", out JsonElement val))
                return val.GetString();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read VmBackend from settings");
        }
        return null;
    }
}
