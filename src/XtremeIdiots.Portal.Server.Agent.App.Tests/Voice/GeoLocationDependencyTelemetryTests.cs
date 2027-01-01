using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.ApplicationInsights.Extensibility;
using Microsoft.Extensions.Configuration;

using Moq;

using XtremeIdiots.Portal.Server.Agent.App.Voice;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Voice;

public class GeoLocationDependencyTelemetryTests
{
    private static GeoLocationDependencyTelemetryProcessor Processor(ITelemetryProcessor sink)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GeoLocationApi:BaseUrl"] = "https://api.example.invalid/geolocation/"
        }).Build();
        return new(sink, configuration);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IpBearingLookupDependency_IsNotRetainedOnSuccessOrFailure(bool success)
    {
        var sink = new Mock<ITelemetryProcessor>();
        var dependency = new DependencyTelemetry
        {
            Type = "Http",
            Target = "api.example.invalid",
            Name = "GET /geolocation/v1.1/intelligence/192.0.2.1",
            Data = "https://api.example.invalid/geolocation/v1.1/intelligence/192.0.2.1?address=192.0.2.1",
            Success = success
        };
        dependency.Properties["RequestUri"] = dependency.Data;
        Processor(sink.Object).Process(dependency);
        sink.Verify(s => s.Process(It.IsAny<Microsoft.ApplicationInsights.Channel.ITelemetry>()), Times.Never);
    }

    [Fact]
    public void MissingUrl_DoesNotExposeIpBearingNameForGeoHost()
    {
        var sink = new Mock<ITelemetryProcessor>();
        Processor(sink.Object).Process(new DependencyTelemetry
        {
            Target = "api.example.invalid:443 | application-id",
            Name = "GET /geolocation/intelligence/192.0.2.1"
        });
        sink.Verify(s => s.Process(It.IsAny<Microsoft.ApplicationInsights.Channel.ITelemetry>()), Times.Never);
    }

    [Fact]
    public void MissingUrl_OtherRoutesOnSharedHostArePreserved()
    {
        var sink = new Mock<ITelemetryProcessor>();
        var repository = new DependencyTelemetry
        {
            Target = "api.example.invalid:443 | application-id",
            Name = "GET /repository/v1/voice-servers"
        };
        Processor(sink.Object).Process(repository);
        sink.Verify(s => s.Process(repository), Times.Once);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a URL")]
    public void UnidentifiableRoute_OnSharedHostIsSuppressed(string data)
    {
        var sink = new Mock<ITelemetryProcessor>();
        Processor(sink.Object).Process(new DependencyTelemetry
        {
            Data = data,
            Target = "api.example.invalid:443 | application-id",
            Name = "GET"
        });
        sink.Verify(s => s.Process(It.IsAny<Microsoft.ApplicationInsights.Channel.ITelemetry>()), Times.Never);
    }

    [Fact]
    public void OtherRoutesAndSafeCollectorTraces_ArePreserved()
    {
        var sink = new Mock<ITelemetryProcessor>();
        var processor = Processor(sink.Object);
        var repository = new DependencyTelemetry
        {
            Target = "api.example.invalid",
            Data = "https://api.example.invalid/repository/v1/voice-servers"
        };
        var trace = new TraceTelemetry("Voice country data source lookup failed.");
        processor.Process(repository);
        processor.Process(trace);
        sink.Verify(s => s.Process(repository), Times.Once);
        sink.Verify(s => s.Process(trace), Times.Once);
    }
}
