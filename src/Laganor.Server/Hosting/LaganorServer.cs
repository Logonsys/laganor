using System.Globalization;
using System.Threading.RateLimiting;
using Laganor.Core;
using Laganor.Core.Configuration;
using Laganor.Core.Identity;
using Laganor.Core.Notifications;
using Laganor.Notifications;
using Laganor.Core.Secrets;
using Laganor.Engines.MySql;
using Laganor.Engines.PostgreSql;
using Laganor.Engines.SqlServer;
using Laganor.Persistence;
using Laganor.Platform;
using Laganor.Platform.Hosting;
using Laganor.Secrets.Aws;
using Laganor.Secrets.Azure;
using Laganor.Secrets.Google;
using Laganor.Secrets.HashiCorp;
using Laganor.Shares.Smb;
using Laganor.Server.Api;
using Laganor.Server.Drafts;
using Laganor.Server.Identity;
using Laganor.Server.Logging;
using Laganor.Server.Network;
using Laganor.Server.Operations;
using Laganor.Server.Scheduling;
using Laganor.Server.Sources;
using Laganor.Server.Targets;
using Laganor.Server.Time;
using Laganor.Server.Web;
using Laganor.Storage.AzureBlob;
using Laganor.Storage.FileSystem;
using Laganor.Storage.S3;
using Laganor.Storage.GoogleDrive;
using Laganor.Storage.Sftp;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Laganor.Server.Hosting;

public sealed class AuthRateLimitOptions
{
    public int PermitLimit { get; set; } = 10;

    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

public sealed class PasswordCheckRateLimitOptions
{
    public int PermitLimit { get; set; } = 60;

    public TimeSpan Window { get; set; } = TimeSpan.FromMinutes(1);
}

public static class LaganorServer
{
    public const string ApiPrefix = "/api/v1";

    private static readonly Dictionary<string, string> _switchMappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [BootstrapConfiguration.HomeArgument] = BootstrapConfiguration.HomeKey,
    };

    public const string VersionArgument = "--version";

    public static async Task<int> RunAsync(string[] args, TextWriter? error = null, Action<WebApplicationBuilder>? customize = null, TextWriter? output = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        error ??= Console.Error;
        if (args is [VersionArgument])
        {
            await (output ?? Console.Out).WriteLineAsync(ProductInfo.Name + " " + ProductInfo.Version).ConfigureAwait(false);
            return ServerExitCodes.Success;
        }

        WebApplication? app = null;
        try
        {
            app = Build(args, customize);
            await app.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not HostAbortedException)
        {
            var failure = StartupException.From(ex);
            await error.WriteLineAsync(string.Create(
                    CultureInfo.InvariantCulture,
                    $"laganord: start-up failed at stage {failure.Stage} ({failure.Code}): {LogRedactor.Redact(failure.Message)}"))
                .ConfigureAwait(false);
            await DisposeQuietlyAsync(app).ConfigureAwait(false);
            return failure.ExitCode;
        }

        try
        {
            await app.WaitForShutdownAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }

        await DisposeQuietlyAsync(app).ConfigureAwait(false);
        return ServerExitCodes.Success;
    }

    private static async Task DisposeQuietlyAsync(WebApplication? app)
    {
        if (app is null)
        {
            return;
        }

        try
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? customize = null)
    {
        ArgumentNullException.ThrowIfNull(args);
        BootstrapConfiguration.ValidateArguments(args);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(BootstrapConfiguration.ReadEnvironment(Environment.GetEnvironmentVariables()));
        builder.Configuration.AddCommandLine(args, _switchMappings);

        ConfigureLogging(builder);
        ConfigureServices(builder.Services);
        customize?.Invoke(builder);

        var app = builder.Build();
        ConfigurePipeline(app);
        return app;
    }

    public static void ConfigureServices(IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(sp => BootstrapSettings.Load(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton(sp => sp.GetRequiredService<BootstrapSettings>().Paths);
        services.AddSingleton<IBootstrapValues>(sp => new BootstrapValues(key => sp.GetRequiredService<BootstrapSettings>().Configuration[key]));
        services.AddSingleton<NetworkRuntime>();
        services.AddSingleton<ServerInstanceLock>();
        services.AddOptions<SecretVaultOptions>().Configure<BootstrapSettings>((options, bootstrap) => bootstrap.ApplyTo(options));
        services.AddOptions<PersistenceOptions>().Configure<BootstrapSettings>((options, bootstrap) => bootstrap.ApplyTo(options));
        services.AddSingleton(_ => new ServerState(ServiceLifetimeExtensions.DetectRunMode()));
        services.TryAddSingleton(sp => new SetupTokenConsole(sp.GetRequiredService<ServerState>().RunMode == HostRunMode.Console ? Console.Out : null));
        services.AddOptions<HostOptions>().Configure<BootstrapSettings>((options, bootstrap) =>
            options.ShutdownTimeout = bootstrap.Network.ShutdownGracePeriod + BackupRunTracker.CancellationWait + TimeSpan.FromSeconds(15));

        services.AddHostedService<StartupSequence>();

        services.AddLaganorCore();
        services.AddLaganorPlatform();
        services.AddLaganorPersistence();
        services.AddLaganorSqlServerEngine();
        services.AddLaganorSmbShares();
        services.AddLaganorPostgreSqlEngine();
        services.AddLaganorMySqlEngines();
        services.AddLaganorServiceLifetime();
        services.AddLaganorFileSystemStorage();
        services.AddLaganorAzureBlobStorage();
        services.AddLaganorS3Storage();
        services.AddLaganorSftpStorage();
        services.AddLaganorGoogleDriveStorage();
        services.AddSingleton<StorageAuthorizations>();
        services.AddLaganorAwsSecrets();
        services.AddLaganorAzureSecrets();
        services.AddLaganorHashiCorpSecrets();
        services.AddLaganorGoogleSecrets();
        services.TryAddSingleton<IFailureTextSource, FailureTextSource>();
        services.AddLaganorNotifications();

        services.TryAddSingleton<IPasswordHasher, Pbkdf2PasswordHasher>();
        services.TryAddSingleton<SetupTokenFile>();
        services.AddSingleton<AuditWriter>();
        services.AddSingleton<ConfigurationOwners>();
        services.AddSingleton<SignInService>();
        services.AddSingleton<SsoPendingSignIns>();
        services.AddSingleton<SsoProviderClient>();
        services.AddSingleton<SsoService>();
        services.AddHttpClient(SsoProviderClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(10) });
        services.AddSingleton<SetupService>();
        services.AddSingleton<SecondFactorChallenges>();
        services.AddSingleton<SecondFactorService>();
        services.AddSingleton<SetupFinishedFlag>();
        services.TryAddSingleton<ISntpClient, SntpClient>();
        services.AddSingleton<ClockService>();
        services.TryAddSingleton(Updates.UpdateCheckEnvironment.Default);
        services.TryAddSingleton<Updates.IReleaseFeedClient, Updates.ReleaseFeedClient>();
        services.AddHttpClient(Updates.ReleaseFeedClient.HttpClientName, client =>
            {
                client.Timeout = TimeSpan.FromSeconds(30);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Laganor");
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5, ConnectTimeout = TimeSpan.FromSeconds(15), UseCookies = false });
        services.AddSingleton<Updates.UpdateService>();
        services.AddHostedService(sp => sp.GetRequiredService<Updates.UpdateService>());
        services.AddSingleton<NetworkService>();

        services.TryAddSingleton<CertificateReloadOptions>();
        services.AddSingleton<CertificateProvider>();
        services.AddSingleton<IConfigureOptions<KestrelServerOptions>, KestrelSetup>();

        services.AddSingleton<OperationManager>();
        services.AddSingleton<PreparedDownloads>();
        services.AddHostedService<TemporaryFileCleanup>();
        services.AddHostedService(sp => sp.GetRequiredService<OperationManager>());
        services.AddSingleton<Restores.RestoreCoordinator>();
        services.AddHostedService<Restores.RestoreRunRecovery>();
        services.AddSingleton<Restores.DrillRunner>();
        AddScheduler(services);
        AddWebSecurity(services);

        services.ConfigureHttpJsonOptions(options => ApiJson.Configure(options.SerializerOptions));
        services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
        services.AddSingleton<SourceDraftStore>();
        services.AddSingleton<IDraftStore>(sp => sp.GetRequiredService<SourceDraftStore>());
        services.AddSingleton<TargetDraftStore>();
        services.AddSingleton<IDraftStore>(sp => sp.GetRequiredService<TargetDraftStore>());
        services.TryAddSingleton<DraftSweeperOptions>();
        services.AddSingleton<DraftSweeper>();
        services.AddHostedService(sp => sp.GetRequiredService<DraftSweeper>());
        services.AddSingleton<DraftServices>();
        services.AddSingleton<TargetDraftServices>();
        services.AddSingleton<SourceBackupServices>();
        services.AddSingleton<KeyReports>();
        services.AddSingleton<JobServices>();
        services.AddSingleton<DrillServices>();
        services.AddSingleton<DirectWriteServices>();
        services.AddOpenApi("v1", ApiDocument.Configure);
        services.TryAddSingleton(_ => WebAssets.FromAssembly(typeof(LaganorServer).Assembly));
    }

    public static void ConfigurePipeline(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.UseMiddleware<ForwardedHeadersSwitch>();
        app.UseRequestLocalization(Localization());
        app.UseMiddleware<SecurityHeadersMiddleware>();
        app.UseMiddleware<ApiExceptionMiddleware>();
        app.UseStatusCodePages(ApiExceptionMiddleware.WriteStatusCodeProblemAsync);
        app.UseMiddleware<WebConsoleMiddleware>();
        app.UseMiddleware<SetupGateMiddleware>();
        app.UseRouting();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseMiddleware<CsrfMiddleware>();
        app.UseMiddleware<SessionRestrictionMiddleware>();
        app.UseAuthorization();

        var api = app.MapGroup(ApiPrefix).RequireAuthorization();
        ApiDocument.AddProblemResponses(api);
        SystemEndpoints.Map(app, api);
        SetupEndpoints.Map(api);
        AuthEndpoints.Map(api);
        SsoEndpoints.Map(api);
        UserEndpoints.Map(api);
        SessionAndTokenEndpoints.Map(api);
        IdentityAdministrationEndpoints.Map(api);
        AdministrationEndpoints.Map(api);
        KeyEndpoints.Map(api);
        SourceEndpoints.Map(api);
        SourceBackupEndpoints.Map(api);
        JobEndpoints.Map(api);
        ChainEndpoints.Map(api);
        RestoreEndpoints.Map(api);
        DrillEndpoints.Map(api);
        DirectWriteEndpoints.Map(api);
        SourceDraftEndpoints.Map(api);
        StorageTargetEndpoints.Map(api);
        TargetDraftEndpoints.Map(api);
        StorageAuthorizationEndpoints.Map(api);
        OperationEndpoints.Map(api);
        CatalogEndpoints.Map(api);
        NotificationEndpoints.Map(api);
        SecretSourceEndpoints.Map(api);
        OverviewEndpoints.Map(api);
        app.MapOpenApi("/api/{documentName}/openapi.json").RequireAuthorization(Policies.Administer);
    }

    private static void ConfigureLogging(WebApplicationBuilder builder)
    {
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Trace);
        builder.Services.Replace(ServiceDescriptor.Singleton<ILoggerFactory, ResilientLoggerFactory>());
        builder.Services.AddSingleton(sp => new LogPipeline(
            sp.GetRequiredService<BootstrapSettings>().Logging,
            sp.GetRequiredService<ServerState>().RunMode,
            sp.GetServices<Serilog.Core.ILogEventSink>(),
            sp.GetService<Laganor.Core.Platform.ISystemEventLog>()));
        builder.Services.AddSingleton<ILoggerProvider>(sp => sp.GetRequiredService<LogPipeline>().CreateProvider());
    }

    private static void AddScheduler(IServiceCollection services)
    {
        services.TryAddSingleton<SchedulerTuning>();
        services.AddSingleton<BackupRunTracker>();
        services.AddSingleton<RunSlots>();
        services.AddSingleton<RunCoordinator>();
        services.AddSingleton<SourceUnitCache>();
        services.AddSingleton<JobPlanService>();
        services.AddSingleton<JobScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<JobScheduler>());
        services.AddHostedService<BackupShutdownCoordinator>();
        services.AddSingleton<Monitoring.MetricsCollector>();
        services.AddSingleton<Api.SystemInfoReader>();
        services.AddSingleton<Support.SupportBundle>();
        services.AddSingleton<JobAlarmWatcher>();
        services.AddHostedService(sp => sp.GetRequiredService<JobAlarmWatcher>());
        services.AddSingleton<HeartbeatService>();
        services.AddHostedService(sp => sp.GetRequiredService<HeartbeatService>());
        services.AddSingleton<ExternalSecretRefresher>();
        services.AddHostedService(sp => sp.GetRequiredService<ExternalSecretRefresher>());
        services.AddSingleton<KeyRotationScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<KeyRotationScheduler>());
        services.AddSingleton<DrillScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<DrillScheduler>());
    }

    private static void AddWebSecurity(IServiceCollection services)
    {
        services.AddDataProtection().UseEphemeralDataProtectionProvider();
        services.AddAuthentication(AuthenticationSchemes.Default)
            .AddPolicyScheme(AuthenticationSchemes.Default, AuthenticationSchemes.Default, options =>
                options.ForwardDefaultSelector = context => ApiTokenAuthenticationHandler.HasBearer(context.Request)
                    ? AuthenticationSchemes.Token
                    : AuthenticationSchemes.Session)
            .AddScheme<AuthenticationSchemeOptions, SessionAuthenticationHandler>(AuthenticationSchemes.Session, null)
            .AddScheme<AuthenticationSchemeOptions, ApiTokenAuthenticationHandler>(AuthenticationSchemes.Token, null);
        services.AddAuthorization(Policies.Add);
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, DeniedAccessAudit>();

        services.TryAddSingleton(new AuthRateLimitOptions());
        services.TryAddSingleton(new PasswordCheckRateLimitOptions());
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, _) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
                {
                    context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
                }

                return new ValueTask(ApiProblems.WriteAsync(context.HttpContext, StatusCodes.Status429TooManyRequests, ApiCodes.RateLimited));
            };
            options.AddPolicy(RateLimitPolicies.Authentication, context =>
            {
                var limits = context.RequestServices.GetRequiredService<AuthRateLimitOptions>();
                return RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limits.PermitLimit,
                        Window = limits.Window,
                        QueueLimit = 0,
                        AutoReplenishment = true,
                    });
            });
            options.AddPolicy(RateLimitPolicies.PasswordCheck, context =>
            {
                var limits = context.RequestServices.GetRequiredService<PasswordCheckRateLimitOptions>();
                return RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = limits.PermitLimit,
                        Window = limits.Window,
                        QueueLimit = 0,
                        AutoReplenishment = true,
                    });
            });
        });
    }

    private static RequestLocalizationOptions Localization()
    {
        var options = new RequestLocalizationOptions
        {
            DefaultRequestCulture = new RequestCulture(CultureInfo.GetCultureInfo("en"), CultureInfo.GetCultureInfo("en")),
            SupportedCultures = [CultureInfo.GetCultureInfo("en")],
            SupportedUICultures = [CultureInfo.GetCultureInfo("en"), CultureInfo.GetCultureInfo("tr")],
            FallBackToParentUICultures = true,
            ApplyCurrentCultureToResponseHeaders = true,
        };
        options.RequestCultureProviders = [new AcceptLanguageHeaderRequestCultureProvider()];
        return options;
    }
}

public sealed class SetupGateMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ServerState _state;

    public SetupGateMiddleware(RequestDelegate next, ServerState state)
    {
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(state);
        _next = next;
        _state = state;
    }

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!_state.SetupRequired
            || context.Request.Path.Equals("/healthz", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.Equals(LaganorServer.ApiPrefix + "/setup", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.Equals(LaganorServer.ApiPrefix + "/setup/token-check", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.Equals(LaganorServer.ApiPrefix + "/setup/password-check", StringComparison.OrdinalIgnoreCase))
        {
            return _next(context);
        }

        return ApiProblems.WriteAsync(context, StatusCodes.Status503ServiceUnavailable, ApiCodes.SetupRequired);
    }
}
