using System.Net;
using System.Text.Json;
using Microsoft.OpenApi;
using Microsoft.OpenApi.Reader;
using Xunit;

namespace Accordry.Api.IntegrationTests;

public sealed class OpenApiTests
{
    [Fact]
    public async Task DevelopmentServesTheReviewedContractWithoutAReachableDatabase()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var settings = new Dictionary<string, string> { ["ASPNETCORE_ENVIRONMENT"] = "Development" };
        await using var api = new ApiProcess(environment: settings);
        Uri address = await api.GetAddressAsync(timeout.Token);
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address, "/openapi/v1.json"));
        request.Headers.Host = "untrusted.example";
        using HttpResponseMessage response = await client.SendAsync(request, timeout.Token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string json = await response.Content.ReadAsStringAsync(timeout.Token);
        ReadResult result = OpenApiDocument.Parse(json);
        Assert.NotNull(result.Diagnostic);
        Assert.Empty(result.Diagnostic.Errors);
        Assert.Empty(result.Diagnostic.Warnings);
        Assert.Equal(OpenApiSpecVersion.OpenApi3_1, result.Diagnostic.SpecificationVersion);
        Assert.DoesNotContain("untrusted.example", json, StringComparison.Ordinal);

        string snapshot = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "accordry.json"), timeout.Token);
        using var reviewed = JsonDocument.Parse(snapshot);
        using var runtime = JsonDocument.Parse(json);
        Assert.True(JsonElement.DeepEquals(reviewed.RootElement, runtime.RootElement),
            "The runtime contract differs from backend/contracts/accordry.json. See backend/docs/Api.md.");
        JsonElement paths = runtime.RootElement.GetProperty("paths");
        Assert.Equal("GetLiveness", paths.GetProperty("/health/live").GetProperty("get").GetProperty("operationId").GetString());
        Assert.Equal("GetReadiness", paths.GetProperty("/health/ready").GetProperty("get").GetProperty("operationId").GetString());

        using HttpResponseMessage unknown = await client.GetAsync(new Uri(address, "/openapi/unknown.json"), timeout.Token);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("application/problem+json", unknown.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await unknown.Content.ReadAsByteArrayAsync(timeout.Token));
        Assert.Equal("not_found", problem.RootElement.GetProperty("code").GetString());
    }
}
