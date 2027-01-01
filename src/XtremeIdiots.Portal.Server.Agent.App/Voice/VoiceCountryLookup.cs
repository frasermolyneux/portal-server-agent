using MX.GeoLocation.Api.Client.V1;
using MX.GeoLocation.Abstractions.Models.V1_1;

namespace XtremeIdiots.Portal.Server.Agent.App.Voice;

internal sealed class VoiceCountryLookup(IServiceScopeFactory scopes) : IVoiceCountryLookup
{
    public async Task<(string? Code, string? Name)> LookupAsync(string ipAddress, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IGeoLocationApiClient>();
        var response = await client.GeoLookup.V1_1.GetIpIntelligence(ipAddress, ct);
        if (!response.IsSuccess || response.Result?.Data is null)
        {
            throw new HttpRequestException("Voice country lookup failed.");
        }

        var data = response.Result.Data;
        if (data.MaxMindStatus != SourceStatus.Success)
        {
            throw new HttpRequestException("Voice country data source lookup failed.");
        }
        return (data.CountryCode, data.CountryName);
    }
}
