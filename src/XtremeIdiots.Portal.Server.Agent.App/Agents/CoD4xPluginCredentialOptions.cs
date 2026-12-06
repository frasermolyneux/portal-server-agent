namespace XtremeIdiots.Portal.Server.Agent.App.Agents;

public sealed class CoD4xPluginCredentialOptions
{
    public const string SectionName = "CoD4xPluginCredentials";

    public bool Enabled { get; set; }
    public string? ApiManagementResourceId { get; set; }
    public string? ProductId { get; set; }

    internal void Validate()
    {
        if (!Enabled)
        {
            return;
        }

        var segments = ApiManagementResourceId?.Split('/');
        if (segments is not { Length: 9 } || segments[0].Length != 0 ||
            !segments[1].Equals("subscriptions", StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(segments[2], "D", out var subscriptionId) || subscriptionId == Guid.Empty ||
            !segments[3].Equals("resourceGroups", StringComparison.OrdinalIgnoreCase) ||
            !IsResourceName(segments[4]) ||
            !segments[5].Equals("providers", StringComparison.OrdinalIgnoreCase) ||
            !segments[6].Equals("Microsoft.ApiManagement", StringComparison.OrdinalIgnoreCase) ||
            !segments[7].Equals("service", StringComparison.OrdinalIgnoreCase) ||
            !IsResourceName(segments[8]))
        {
            throw new InvalidOperationException(
                "CoD4xPluginCredentials:ApiManagementResourceId must identify an Azure API Management service.");
        }

        if (!IsResourceName(ProductId))
        {
            throw new InvalidOperationException("CoD4xPluginCredentials:ProductId must identify the CoD4x plugin product.");
        }
    }

    private static bool IsResourceName(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 256 &&
        value.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or '(' or ')') &&
        value is not "." and not "..";
}
