using MX.GeoLocation.Api.Client.V1;

namespace XtremeIdiots.Portal.Server.Agent.App.Voice;

internal sealed class VoiceCountryLookup(IGeoLocationApiClient client) : IVoiceCountryLookup
{
    public async Task<(string? Code, string? Name)> LookupAsync(string ipAddress, CancellationToken ct)
    {
        var response = await client.GeoLookup.V1_1.GetIpIntelligence(ipAddress, ct);
        if (!response.IsSuccess || response.Result?.Data is null)
        {
            throw new HttpRequestException("Voice country lookup failed.");
        }

        var data = response.Result.Data;
        return (data.CountryCode, data.CountryName);
    }
}
