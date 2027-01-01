using Microsoft.ApplicationInsights.Channel;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.ApplicationInsights.Extensibility;

namespace XtremeIdiots.Portal.Server.Agent.App.Voice;

internal sealed class GeoLocationDependencyTelemetryProcessor(ITelemetryProcessor next, IConfiguration configuration) : ITelemetryProcessor
{
    private readonly Uri _endpoint = new(configuration["GeoLocationApi:BaseUrl"]
        ?? throw new InvalidOperationException("GeoLocation API endpoint is required for dependency telemetry suppression."));

    public void Process(ITelemetry item)
    {
        if (item is DependencyTelemetry dependency && IsGeoLocationRequest(dependency))
        {
            return;
        }
        next.Process(item);
    }

    private bool IsGeoLocationRequest(DependencyTelemetry dependency)
    {
        if (Uri.TryCreate(dependency.Data, UriKind.Absolute, out var request))
        {
            return IsConfiguredRoute(request);
        }
        // HTTP dependency names retain the route when the full URL is unavailable.
        var target = dependency.Target?.Split('|')[0].Trim();
        if (!Uri.TryCreate("https://" + target, UriKind.Absolute, out var targetUri) ||
            !string.Equals(targetUri.Host, _endpoint.Host, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var name = dependency.Name ?? string.Empty;
        var separator = name.IndexOf(' ');
        var path = separator < 0 ? name : name[(separator + 1)..];
        return !path.StartsWith('/') || !Uri.TryCreate(targetUri, path, out var namedRequest) ||
            IsConfiguredRoute(namedRequest);
    }

    private bool IsConfiguredRoute(Uri request)
    {
        var prefix = _endpoint.AbsolutePath.TrimEnd('/');
        return string.Equals(request.Host, _endpoint.Host, StringComparison.OrdinalIgnoreCase) &&
            (request.AbsolutePath.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
             request.AbsolutePath.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase));
    }
}
