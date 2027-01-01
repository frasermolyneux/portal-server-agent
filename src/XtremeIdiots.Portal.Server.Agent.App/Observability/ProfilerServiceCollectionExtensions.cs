using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace XtremeIdiots.Portal.Server.Agent.App.Observability;

internal static class ProfilerServiceCollectionExtensions
{
    internal static IServiceCollection AddConfiguredServiceProfiler(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        if (configuration.GetValue<bool>("ApplicationInsights:Profiler:Enabled"))
        {
            services.AddServiceProfiler();
        }

        return services;
    }
}
