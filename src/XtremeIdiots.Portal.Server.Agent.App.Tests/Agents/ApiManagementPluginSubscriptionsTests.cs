using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;

using Azure.Core;

using Moq;

using XtremeIdiots.Portal.Server.Agent.App.Agents;

namespace XtremeIdiots.Portal.Server.Agent.App.Tests.Agents;

public class ApiManagementPluginSubscriptionsTests
{
    private readonly Guid _serverId = Guid.NewGuid();
    private readonly CoD4xPluginCredentialOptions _options = new()
    {
        Enabled = true,
        ApiManagementResourceId = "/subscriptions/11111111-1111-1111-1111-111111111111/resourceGroups/portal/providers/Microsoft.ApiManagement/service/portal",
        ProductId = "cod4x-plugin"
    };

    [Fact]
    public async Task SetKeyAsync_UsesConcretePreconditionAndDoesNotMutateOtherSlotOrScope()
    {
        var marker = ApiManagementPluginSubscriptions.OperationMarker(_serverId, Guid.NewGuid(), false);
        using var http = new HttpClient(new Handler(async request =>
        {
            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.Equal("\"initial\"", Assert.Single(request.Headers.IfMatch).ToString());
            Assert.Equal($"cod4x-server-{_serverId:D}", request.RequestUri!.Segments[^1]);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var fields = json.RootElement.GetProperty("properties");
            Assert.Equal("candidate", fields.GetProperty("secondaryKey").GetString());
            Assert.Equal(marker, fields.GetProperty("displayName").GetString());
            Assert.Equal(2, fields.EnumerateObject().Count());
            return Response(HttpStatusCode.OK, "{}", "\"updated\"");
        }));

        Assert.True(await CreateClient(http).SetKeyAsync(_serverId, PluginCredentialSlot.Secondary,
            "candidate", marker, "\"initial\"", CancellationToken.None));
    }

    [Fact]
    public async Task CreateAsync_ProvisioningDoesNotSpecifyOrExposeKeys()
    {
        using var http = new HttpClient(new Handler(async request =>
        {
            Assert.Equal(HttpMethod.Put, request.Method);
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var fields = json.RootElement.GetProperty("properties");
            Assert.False(fields.TryGetProperty("primaryKey", out _));
            Assert.False(fields.TryGetProperty("secondaryKey", out _));
            Assert.Equal($"{_options.ApiManagementResourceId}/products/cod4x-plugin", fields.GetProperty("scope").GetString());
            return Response(HttpStatusCode.Created, "{}");
        }));

        await CreateClient(http).CreateAsync(_serverId, Guid.NewGuid(), CancellationToken.None);
    }

    [Fact]
    public async Task SetKeyAsync_ConflictIsExplicitAndUnconditionalUpdateIsRefused()
    {
        var requests = 0;
        using var http = new HttpClient(new Handler(_ =>
        {
            requests++;
            return Task.FromResult(Response(HttpStatusCode.PreconditionFailed, "{\"error\":\"secret\"}"));
        }));
        var client = CreateClient(http);
        var marker = ApiManagementPluginSubscriptions.OperationMarker(_serverId, Guid.NewGuid(), false);

        Assert.False(await client.SetKeyAsync(_serverId, PluginCredentialSlot.Primary, "candidate", marker, "\"original\"", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.SetKeyAsync(_serverId, PluginCredentialSlot.Primary, "candidate", marker, "*", CancellationToken.None));
        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData("suspended", "cod4x-plugin")]
    [InlineData("active", "foreign")]
    public async Task GetAsync_RefusesForeignOrSuspendedSubscription(string state, string product)
    {
        var payload = JsonSerializer.Serialize(new
        {
            name = $"cod4x-server-{_serverId:D}",
            properties = new
            {
                scope = $"/products/{product}",
                displayName = ApiManagementPluginSubscriptions.OwnerPrefix(_serverId),
                state
            }
        });
        using var http = new HttpClient(new Handler(_ => Task.FromResult(Response(HttpStatusCode.OK, payload, "\"current\""))));

        await Assert.ThrowsAsync<PluginCredentialConflictException>(() => CreateClient(http).GetAsync(_serverId, CancellationToken.None));
    }

    [Fact]
    public async Task GetKeysAsync_ErrorBodyCannotLeakKeysIntoException()
    {
        using var http = new HttpClient(new Handler(_ =>
            Task.FromResult(Response(HttpStatusCode.Forbidden, "{\"error\":{\"message\":\"sensitive-key-material\"}}"))));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateClient(http).GetKeysAsync(_serverId, CancellationToken.None));

        Assert.DoesNotContain("sensitive-key-material", error.ToString());
        Assert.Contains("403", error.Message);
    }

    private ApiManagementPluginSubscriptions CreateClient(HttpClient http)
    {
        var credential = new Mock<TokenCredential>();
        credential.Setup(c => c.GetTokenAsync(It.IsAny<TokenRequestContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AccessToken("test-token", DateTimeOffset.UtcNow.AddHours(1)));
        return new ApiManagementPluginSubscriptions(http, credential.Object, _options);
    }

    private static HttpResponseMessage Response(HttpStatusCode status, [StringSyntax(StringSyntaxAttribute.Json)] string content, string? etag = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(content) };
        if (etag is not null)
        {
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue(etag);
        }
        return response;
    }

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request);
    }
}
