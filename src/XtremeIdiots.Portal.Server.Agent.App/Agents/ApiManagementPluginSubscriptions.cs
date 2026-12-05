using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Azure.Core;

namespace XtremeIdiots.Portal.Server.Agent.App.Agents;

internal enum PluginCredentialSlot { Primary, Secondary }
internal sealed class PluginCredentialConflictException(string message) : InvalidOperationException(message);

internal sealed record PluginSubscription(string ETag, string DisplayName);

internal sealed class PluginSubscriptionKeys(string primary, string secondary)
{
    public string Get(PluginCredentialSlot slot) => slot == PluginCredentialSlot.Primary ? primary : secondary;
    public string Fingerprint(PluginCredentialSlot slot) => Fingerprint(Get(slot));
    public static string Fingerprint(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    public override string ToString() => "[redacted subscription keys]";
}

internal interface IApiManagementPluginSubscriptions
{
    Task<PluginSubscription?> GetAsync(Guid serverId, CancellationToken ct);
    Task<PluginSubscriptionKeys> GetKeysAsync(Guid serverId, CancellationToken ct);
    Task CreateAsync(Guid serverId, Guid rotationId, CancellationToken ct);
    Task<bool> SetKeyAsync(Guid serverId, PluginCredentialSlot slot, string key, string marker, string etag, CancellationToken ct);
}

internal sealed class ApiManagementPluginSubscriptions : IApiManagementPluginSubscriptions
{
    private readonly HttpClient _http;
    private readonly TokenCredential _credential;
    private readonly CoD4xPluginCredentialOptions _options;

    public ApiManagementPluginSubscriptions(HttpClient http, TokenCredential credential, CoD4xPluginCredentialOptions options)
    {
        _http = http;
        _credential = credential;
        _options = options;
        options.Validate();
        _http.Timeout = TimeSpan.FromSeconds(10);
        _http.MaxResponseContentBufferSize = 65536;
    }

    public async Task<PluginSubscription?> GetAsync(Guid serverId, CancellationToken ct)
    {
        using var response = await SendAsync(serverId, HttpMethod.Get, null, null, null, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        RequireSuccess(response, "read");
        using var document = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        var root = document.RootElement;
        if (!TryString(root, "name", out var name) || name != $"cod4x-server-{serverId:D}" ||
            !root.TryGetProperty("properties", out var properties) ||
            !TryString(properties, "scope", out var scope) ||
            !(scope.Equals($"{_options.ApiManagementResourceId}/products/{_options.ProductId}", StringComparison.OrdinalIgnoreCase) ||
              scope.Equals($"/products/{_options.ProductId}", StringComparison.OrdinalIgnoreCase)) ||
            !TryString(properties, "state", out var state) || state != "active" ||
            !TryString(properties, "displayName", out var displayName) ||
            !(displayName == OwnerPrefix(serverId) || displayName.StartsWith(OwnerPrefix(serverId) + ":", StringComparison.Ordinal)) ||
            (properties.TryGetProperty("ownerId", out var owner) && owner.ValueKind != JsonValueKind.Null &&
             (owner.ValueKind != JsonValueKind.String || !string.IsNullOrEmpty(owner.GetString()))))
        {
            throw new PluginCredentialConflictException("APIM server subscription has conflicting identity, product, ownership or state.");
        }

        return new PluginSubscription(RequireETag(response), displayName);
    }

    public async Task<PluginSubscriptionKeys> GetKeysAsync(Guid serverId, CancellationToken ct)
    {
        using var response = await SendAsync(serverId, HttpMethod.Post, "listSecrets", null, null, ct).ConfigureAwait(false);
        RequireSuccess(response, "list secrets");
        using var document = await ReadJsonAsync(response, ct).ConfigureAwait(false);
        var root = document.RootElement;
        if (!TryString(root, "primaryKey", out var primary) || primary.Length is < 1 or > 256 ||
            !TryString(root, "secondaryKey", out var secondary) || secondary.Length is < 1 or > 256 ||
            primary == secondary)
        {
            throw new InvalidOperationException("APIM returned malformed server subscription keys.");
        }

        return new PluginSubscriptionKeys(primary, secondary);
    }

    public async Task CreateAsync(Guid serverId, Guid rotationId, CancellationToken ct)
    {
        if (rotationId == Guid.Empty)
        {
            throw new ArgumentException("A provisioning operation identity is required.", nameof(rotationId));
        }
        // A keyless PUT preserves keys on replay, but APIM does not fence creation.
        // The caller must hold the journal lease and have just observed absence.
        var body = new
        {
            properties = new
            {
                displayName = BootstrapMarker(serverId, rotationId),
                scope = $"{_options.ApiManagementResourceId}/products/{_options.ProductId}",
                state = "active",
                allowTracing = false
            }
        };
        using var response = await SendAsync(serverId, HttpMethod.Put, null, body, null, ct).ConfigureAwait(false);
        RequireSuccess(response, "create");
        if (response.StatusCode != HttpStatusCode.Created)
        {
            throw new PluginCredentialConflictException("APIM subscription appeared during provisioning; explicit recovery is required.");
        }
    }

    public async Task<bool> SetKeyAsync(
        Guid serverId, PluginCredentialSlot slot, string key, string marker, string etag, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 256 ||
            marker.Length > 100 || !marker.StartsWith(OwnerPrefix(serverId) + ":", StringComparison.Ordinal))
        {
            throw new ArgumentException("The candidate key or operation marker is invalid.");
        }

        var body = new Dictionary<string, object>
        {
            ["properties"] = new Dictionary<string, string>
            {
                [slot == PluginCredentialSlot.Primary ? "primaryKey" : "secondaryKey"] = key,
                ["displayName"] = marker
            }
        };
        using var response = await SendAsync(serverId, HttpMethod.Patch, null, body, etag, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            return false;
        }

        RequireSuccess(response, "conditional key update");
        _ = RequireETag(response);
        return true;
    }

    internal static string OwnerPrefix(Guid serverId) => $"CoD4x Agent {serverId:D}";
    internal static string BootstrapMarker(Guid serverId, Guid rotationId) => $"{OwnerPrefix(serverId)}:{rotationId:D}:new";
    internal static string OperationMarker(Guid serverId, Guid rotationId, bool committed) =>
        $"{OwnerPrefix(serverId)}:{rotationId:D}:{(committed ? "done" : "stage")}";

    private async Task<HttpResponseMessage> SendAsync(
        Guid serverId, HttpMethod method, string? action, object? body, string? etag, CancellationToken ct)
    {
        if (!_options.Enabled || serverId == Guid.Empty)
        {
            throw new InvalidOperationException("Per-server CoD4x credential management is disabled or the server identity is invalid.");
        }

        var path = $"{_options.ApiManagementResourceId}/subscriptions/cod4x-server-{serverId:D}";
        if (action is not null)
        {
            path += "/" + action;
        }

        using var request = new HttpRequestMessage(method, $"https://management.azure.com{path}?api-version=2024-05-01");
        if (etag is not null)
        {
            if (!EntityTagHeaderValue.TryParse(etag, out var parsed) || parsed.IsWeak || parsed.Tag == "*")
            {
                throw new ArgumentException("A concrete APIM ETag is required.", nameof(etag));
            }

            request.Headers.IfMatch.Add(parsed);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        var token = await _credential.GetTokenAsync(
            new TokenRequestContext(["https://management.azure.com/.default"]), ct).ConfigureAwait(false);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        return await _http.SendAsync(request, ct).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("APIM returned a malformed subscription response.");
        }
    }

    private static bool TryString(JsonElement value, string name, out string result)
    {
        result = string.Empty;
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(name, out var property) ||
            property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        result = property.GetString()!;
        return true;
    }

    private static string RequireETag(HttpResponseMessage response)
    {
        var etag = response.Headers.ETag;
        if (etag is null || etag.IsWeak || etag.Tag == "*")
        {
            throw new InvalidOperationException("APIM did not return a concrete subscription ETag.");
        }

        return etag.ToString();
    }

    private static void RequireSuccess(HttpResponseMessage response, string operation)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"APIM subscription {operation} failed (HTTP {(int)response.StatusCode}).");
        }
    }
}
