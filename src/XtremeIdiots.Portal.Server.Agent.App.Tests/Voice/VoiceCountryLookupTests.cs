using System.Net;

using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

using Moq;
using MX.Api.Abstractions;
using MX.GeoLocation.Abstractions.Models.V1_1;
using MX.GeoLocation.Api.Client.V1;

using XtremeIdiots.Portal.Server.Agent.App.Voice;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Voice;

public class VoiceCountryLookupTests
{
    [Fact]
    public void EnabledRegistration_ResolvesWithScopeValidationAndLibraryCaching()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["VoiceCollector:Enabled"] = "true",
            ["GeoLocationApi:BaseUrl"] = "https://geo.example.invalid",
            ["GeoLocationApi:ApiKey"] = "test-key",
            ["GeoLocationApi:ApplicationAudience"] = "api://geo-test"
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new BlobServiceClient(new Uri("https://storage.example.invalid")));
        VoiceCollector.Register(services, configuration);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        Assert.Single(provider.GetServices<IHostedService>());
        Assert.NotNull(provider.GetRequiredService<IVoiceCountryLookup>());
        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IGeoLocationApiClient>().GeoLookup.V1_1);
    }

    [Theory]
    [InlineData(SourceStatus.Failed)]
    [InlineData(SourceStatus.Unavailable)]
    public async Task UnsuccessfulCountrySource_IsRejectedDespiteHttpSuccess(SourceStatus status)
    {
        using var provider = Provider(status, SourceStatus.Success);
        var lookup = provider.GetRequiredService<IVoiceCountryLookup>();
        await Assert.ThrowsAsync<HttpRequestException>(() => lookup.LookupAsync("192.0.2.1", default));
    }

    [Fact]
    public async Task ProxyCheckFailure_DoesNotDiscardSuccessfulCountry()
    {
        using var provider = Provider(SourceStatus.Success, SourceStatus.Failed);
        var country = await provider.GetRequiredService<IVoiceCountryLookup>().LookupAsync("192.0.2.1", default);
        Assert.Equal(("GB", "United Kingdom"), country);
    }

    private static ServiceProvider Provider(SourceStatus maxMind, SourceStatus proxyCheck)
    {
        var data = new IpIntelligenceDto();
        typeof(IpIntelligenceDto).GetProperty(nameof(IpIntelligenceDto.MaxMindStatus))!.SetValue(data, maxMind);
        typeof(IpIntelligenceDto).GetProperty(nameof(IpIntelligenceDto.ProxyCheckStatus))!.SetValue(data, proxyCheck);
        typeof(IpIntelligenceDto).GetProperty(nameof(IpIntelligenceDto.CountryCode))!.SetValue(data, "GB");
        typeof(IpIntelligenceDto).GetProperty(nameof(IpIntelligenceDto.CountryName))!.SetValue(data, "United Kingdom");
        var api = new Mock<MX.GeoLocation.Abstractions.Interfaces.V1_1.IGeoLookupApi>();
        api.Setup(g => g.GetIpIntelligence("192.0.2.1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiResult<IpIntelligenceDto>(HttpStatusCode.OK, new ApiResponse<IpIntelligenceDto>(data)));
        var versioned = new Mock<IVersionedGeoLookupApi>();
        versioned.Setup(v => v.V1_1).Returns(api.Object);
        var client = new Mock<IGeoLocationApiClient>();
        client.Setup(c => c.GeoLookup).Returns(versioned.Object);
        var services = new ServiceCollection();
        services.AddScoped(_ => client.Object);
        services.AddSingleton<IVoiceCountryLookup, VoiceCountryLookup>();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }
}
