using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using XtremeIdiots.Portal.Server.Agent.App.Observability;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Configuration;

public class ProfilerConfigurationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("false")]
    public void Profiler_IsNotRegisteredUnlessEnabled(string? enabled)
    {
        var services = CreateServices();
        var expected = services.ToArray();

        services.AddConfiguredServiceProfiler(CreateConfiguration(enabled));

        Assert.Equal(expected, services);
    }

    [Fact]
    public void Profiler_IsRegisteredWhenEnabled()
    {
        var services = CreateServices();
        var expected = CreateServices();
        expected.AddServiceProfiler();

        services.AddConfiguredServiceProfiler(CreateConfiguration("true"));

        Assert.Equal(
            expected.Select(descriptor => descriptor.ServiceType),
            services.Select(descriptor => descriptor.ServiceType));
        Assert.True(services.Count > CreateServices().Count);
    }

    private static ServiceCollection CreateServices()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddApplicationInsightsTelemetry();
        services.AddHealthChecks();
        return services;
    }

    private static IConfiguration CreateConfiguration(string? enabled) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ApplicationInsights:Profiler:Enabled"] = enabled
            })
            .Build();
}
