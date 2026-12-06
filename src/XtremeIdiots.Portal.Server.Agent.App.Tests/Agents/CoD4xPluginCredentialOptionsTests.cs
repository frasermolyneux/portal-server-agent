using XtremeIdiots.Portal.Server.Agent.App.Agents;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Agents;

public class CoD4xPluginCredentialOptionsTests
{
    [Fact]
    public void Validate_EnablingRotationRequiresCompleteNonsecretResourceConfiguration()
    {
        var options = new CoD4xPluginCredentialOptions();
        options.Validate();
        options.Enabled = true;
        Assert.Throws<InvalidOperationException>(options.Validate);

        options.ApiManagementResourceId =
            "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/portal-dev/providers/Microsoft.ApiManagement/service/portal-dev";
        Assert.Throws<InvalidOperationException>(options.Validate);
        options.ProductId = "cod4x-plugin";
        options.Validate();
    }

    [Theory]
    [InlineData("https://other.example/apim", "cod4x-plugin")]
    [InlineData("/subscriptions/00000000-0000-0000-0000-000000000000/resourceGroups/portal/providers/Microsoft.ApiManagement/service/portal", "cod4x-plugin")]
    [InlineData("/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/portal/providers/Microsoft.Storage/service/portal", "cod4x-plugin")]
    [InlineData("/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/portal/providers/Microsoft.ApiManagement/service/portal?redirect=1", "cod4x-plugin")]
    [InlineData("/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/portal/providers/Microsoft.ApiManagement/service/portal", "../other")]
    public void Validate_RejectsResourceOrProductPathInjection(string resourceId, string productId)
    {
        var options = new CoD4xPluginCredentialOptions
        {
            Enabled = true,
            ApiManagementResourceId = resourceId,
            ProductId = productId
        };

        Assert.Throws<InvalidOperationException>(options.Validate);
    }
}
