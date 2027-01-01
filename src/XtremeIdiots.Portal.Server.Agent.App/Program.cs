using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Azure.Storage.Blobs;

using Microsoft.ApplicationInsights.AspNetCore.Extensions;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Configuration.AzureAppConfiguration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

using MX.Observability.ApplicationInsights.AspNetCore;
using MX.Platform.Monitoring;
using XtremeIdiots.Portal.Integrations.Servers.Api.Client.V1;
using XtremeIdiots.Portal.Repository.Api.Client.V1;
using XtremeIdiots.Portal.Server.Agent.App.Agents;
using XtremeIdiots.Portal.Server.Agent.App.BanFiles;
using XtremeIdiots.Portal.Server.Agent.App.LogTailing;
using XtremeIdiots.Portal.Server.Agent.App.Observability;
using XtremeIdiots.Portal.Server.Agent.App.Orchestration;
using XtremeIdiots.Portal.Server.Agent.App.Parsing;
using XtremeIdiots.Portal.Server.Agent.App.Playtime;
using XtremeIdiots.Portal.Server.Agent.App.Publishing;
using XtremeIdiots.Portal.Server.Agent.App.Voice;
var builder = WebApplication.CreateBuilder(args);

// Azure App Configuration
var appConfigEndpoint = builder.Configuration["AzureAppConfiguration:Endpoint"];
if (!string.IsNullOrWhiteSpace(appConfigEndpoint))
{
    var managedIdentityClientId = builder.Configuration["AzureAppConfiguration:ManagedIdentityClientId"];
    var credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions
    {
        ManagedIdentityClientId = managedIdentityClientId
    });

    var environmentLabel = builder.Configuration["AzureAppConfiguration:Environment"];

    builder.Configuration.AddAzureAppConfiguration(options =>
    {
        options.Connect(new Uri(appConfigEndpoint), credential)
            .Select("XtremeIdiots.Portal.Server.Agent.App:*", environmentLabel)
            .TrimKeyPrefix("XtremeIdiots.Portal.Server.Agent.App:")
            .Select("RepositoryApi:*", environmentLabel)
            .Select("ServersIntegrationApi:*", environmentLabel)
            .Select("GeoLocationApi:*", environmentLabel)
            .Select("ApplicationInsights:*", environmentLabel)
            .ConfigureRefresh(refresh =>
            {
                refresh.Register("Sentinel", environmentLabel, refreshAll: true)
                    .SetRefreshInterval(TimeSpan.FromMinutes(5));
            }); options.ConfigureKeyVault(kv =>
        {
            kv.SetCredential(credential);
            kv.SetSecretRefreshInterval(TimeSpan.FromHours(1));
        });
    });

    // The refresh middleware (app.UseAzureAppConfiguration() below) needs the App
    // Configuration services registered in DI as well. The configuration provider
    // and the middleware are separate concerns and require both registrations to
    // be present, otherwise app.UseAzureAppConfiguration() throws on startup.
    builder.Services.AddAzureAppConfiguration();
}

// Application Insights
builder.Services.AddSingleton<ITelemetryInitializer, TelemetryInitializer>();
builder.Services.AddLogging();

builder.Services.AddApplicationInsightsTelemetry(new ApplicationInsightsServiceOptions
{
    EnableAdaptiveSampling = false,
});

builder.Services.AddObservability(options =>
{
    AgentHeartbeatTelemetry.ConfigureFiltering(options);
    ProcessHealthTelemetry.ConfigureFiltering(options);
});
builder.Services.AddSingleton<ProcessHealthTelemetry>();
builder.Services.AddSingleton<AgentProcessHealth>();
builder.Services.AddConfiguredServiceProfiler(builder.Configuration);

// Repository API client
builder.Services.AddRepositoryApiClient(options => options
    .WithBaseUrl(builder.Configuration["RepositoryApi:BaseUrl"]!)
    .WithEntraIdAuthentication(builder.Configuration["RepositoryApi:ApplicationAudience"]!)
    .WithCachePartition("portal-server-agent")
    .WithCaching(c => c.UseLibraryDefaults()));

// Servers Integration API client (for RCON sync)
builder.Services.AddServersApiClient(options => options
    .WithBaseUrl(builder.Configuration["ServersIntegrationApi:BaseUrl"]!)
    .WithEntraIdAuthentication(builder.Configuration["ServersIntegrationApi:ApplicationAudience"]!));

// Server config provider
builder.Services.AddSingleton<IServerConfigProvider, RepositoryServerConfigProvider>();

// Service Bus client (publishes events)
builder.Services.AddSingleton(sp =>
{
    var fqns = builder.Configuration["ServiceBusConnection:fullyQualifiedNamespace"];
    if (string.IsNullOrEmpty(fqns))
    {
        throw new InvalidOperationException("ServiceBusConnection:fullyQualifiedNamespace is not configured");
    }

    var credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions
    {
        ManagedIdentityClientId = builder.Configuration["ServiceBusConnection:ManagedIdentityClientId"]
    });
    return new ServiceBusClient(fqns, credential);
});

// Blob storage (offset persistence)
builder.Services.AddSingleton(sp =>
{
    var endpoint = builder.Configuration["AgentStorage:BlobEndpoint"];
    if (string.IsNullOrEmpty(endpoint))
    {
        throw new InvalidOperationException("AgentStorage:BlobEndpoint is not configured");
    }

    var credential = new DefaultAzureCredential(new DefaultAzureCredentialOptions
    {
        ManagedIdentityClientId = builder.Configuration["AZURE_CLIENT_ID"]
    });
    return new BlobServiceClient(new Uri(endpoint), credential);
});

// Agent components
builder.Services.AddSingleton<ILogTailerFactory, LogTailerFactory>();
builder.Services.AddSingleton<ILogParserFactory, LogParserFactory>();
builder.Services.AddSingleton<IEventPublisher, ServiceBusEventPublisher>();
builder.Services.AddSingleton<PlaytimeServiceBusPublisher>();
builder.Services.AddSingleton<IOffsetStore, BlobOffsetStore>();
builder.Services.AddSingleton<IServerLock, BlobServerLock>();
builder.Services.AddSingleton<IServerSyncService, ServerSyncService>();
builder.Services.AddSingleton<IRconBroadcastService, RconBroadcastService>();
builder.Services.AddSingleton<ICod4xCvarProbe, Cod4xCvarProbe>();
builder.Services.AddSingleton<ICoD4xPluginLifecycleService, CoD4xPluginLifecycleService>();
var pluginCredentialOptions = builder.Configuration
    .GetSection(CoD4xPluginCredentialOptions.SectionName).Get<CoD4xPluginCredentialOptions>() ?? new();
pluginCredentialOptions.Validate();
builder.Services.AddSingleton(pluginCredentialOptions);
builder.Services.AddHttpClient("CoD4xPluginSubscriptions").RemoveAllLoggers();
builder.Services.AddSingleton<IPluginCredentialJournal, PluginCredentialJournal>();
builder.Services.AddSingleton<IApiManagementPluginSubscriptions>(sp => new ApiManagementPluginSubscriptions(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("CoD4xPluginSubscriptions"),
    new DefaultAzureCredential(new DefaultAzureCredentialOptions
    {
        ManagedIdentityClientId = builder.Configuration["AZURE_CLIENT_ID"]
    }),
    pluginCredentialOptions));
builder.Services.AddSingleton<ICoD4xPluginCredentialRotation, CoD4xPluginCredentialRotation>();
builder.Services.AddSingleton<IBanFilePathResolver, BanFilePathResolver>();
builder.Services.AddSingleton<IRemoteFileClientFactory, RemoteFileClientFactory>();
builder.Services.AddSingleton(_ => new RemoteOpsSessionOptions());
builder.Services.AddSingleton<IRemoteOpsSessionPolicies, RemoteOpsSessionPolicies>();
builder.Services.AddSingleton<IRemoteOpsSessionCoordinator, RemoteOpsSessionCoordinator>();
builder.Services.AddSingleton<IBanFileWatcher, BanFileWatcher>();
builder.Services.AddScoped<ICoD4xBanReconciliationService, CoD4xBanReconciliationService>();
builder.Services.AddScoped<ICoD4xAdminReconciliationService, CoD4xAdminReconciliationService>();
builder.Services.AddScoped<ICoD4xCommandPowerReconciliationService, CoD4xCommandPowerReconciliationService>();

// Central ban file source (regenerated by portal-sync; pushed by the agent to game servers)
builder.Services.Configure<BanFileStorageOptions>(builder.Configuration.GetSection(BanFileStorageOptions.SectionName));
builder.Services.AddSingleton<IBanFileSource, BlobBanFileSource>();

// Agent orchestrator (singleton + hosted service so health checks can access it)
builder.Services.AddSingleton<AgentOrchestrator>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<AgentOrchestrator>());
VoiceCollector.Register(builder.Services, builder.Configuration);

// Health checks
builder.Services.AddHealthChecks()
    .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"])
    .AddCheck<AgentHealthCheck>("agent-status", tags: ["dependency"]);

var app = builder.Build();

app.Logger.LogInformation("SFTP host key fingerprint verification is enforced. Servers without fingerprint configuration are skipped.");

if (!string.IsNullOrWhiteSpace(appConfigEndpoint))
{
    app.UseAzureAppConfiguration();
}

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("live"),
});
app.MapHealthChecks("/health/ready");

await app.RunAsync();
