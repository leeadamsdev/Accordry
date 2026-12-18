using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Accordry.Api.IntegrationTests.Http;

public sealed class HttpContractTests(HttpApiFixture fixture) : IClassFixture<HttpApiFixture>
{
    [Fact]
    public async Task JsonRoundTripsCamelCasePropertiesAndStringEnums()
    {
        CancellationToken token = TestContext.Current.CancellationToken;
        using var content = new StringContent(
            """{"displayName":"Example","count":2,"state":"readyForReview"}""", Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await fixture.Client.PostAsync("echo", content, token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        Assert.Equal("Example", document.RootElement.GetProperty("displayName").GetString());
        Assert.Equal(2, document.RootElement.GetProperty("count").GetInt32());
        Assert.Equal("readyForReview", document.RootElement.GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("""{"displayName":"fixture-private","count":""")]
    [InlineData("""{"DisplayName":"fixture-private"}""")]
    [InlineData("""{"displayName":"Example","extra":"fixture-private"}""")]
    [InlineData("""{"displayName":"Example","displayName":"fixture-private"}""")]
    [InlineData("""{"displayName":"Example","count":"2"}""")]
    [InlineData("""{"displayName":"Example","state":1}""")]
    [InlineData("""{"displayName":"Example","state":"fixture-private"}""")]
    public async Task InvalidJsonIsRejectedWithoutEchoingInput(string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await fixture.Client.PostAsync("echo", content, TestContext.Current.CancellationToken);

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "invalid_request");
    }

    [Fact]
    public async Task JsonDepthIncludesTheRootObject()
    {
        string nested = new string('[', 32) + "0" + new string(']', 32);
        string body = $$"""{"displayName":"Example","payload":{{nested}}}""";
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await fixture.Client.PostAsync("echo", content, TestContext.Current.CancellationToken);

        await AssertProblemAsync(response, HttpStatusCode.BadRequest, "invalid_request");
    }

    [Fact]
    public async Task ValidationReportsAllInvalidFieldsByJsonName()
    {
        using var content = new StringContent("""{"displayName":" ","count":0}""", Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await fixture.Client.PostAsync("echo", content, TestContext.Current.CancellationToken);

        JsonElement problem = await AssertProblemAsync(response, HttpStatusCode.BadRequest, "validation_failed");
        JsonElement errors = problem.GetProperty("errors");
        Assert.NotEmpty(errors.GetProperty("displayName").EnumerateArray());
        Assert.NotEmpty(errors.GetProperty("count").EnumerateArray());
    }

    [Fact]
    public async Task NonJsonContentIsRejected()
    {
        using var content = new StringContent("""{"displayName":"Example"}""", Encoding.UTF8, "text/plain");
        using HttpResponseMessage response = await fixture.Client.PostAsync("echo", content, TestContext.Current.CancellationToken);

        await AssertProblemAsync(response, HttpStatusCode.UnsupportedMediaType, "unsupported_media_type");
    }

    [Fact]
    public async Task BodyExceedingOneMiBIsRejected()
    {
        string body = """{"displayName":"Example"}""" + new string(' ', 1024 * 1024);
        using var request = new HttpRequestMessage(HttpMethod.Post, "echo")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.ExpectContinue = true;
        using HttpResponseMessage response = await fixture.Client.SendAsync(request, TestContext.Current.CancellationToken);

        await AssertProblemAsync(response, HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
    }

    [Fact]
    public async Task WrongMethodPreservesTheAllowedMethods()
    {
        using HttpResponseMessage response = await fixture.Client.GetAsync("echo", TestContext.Current.CancellationToken);

        await AssertProblemAsync(response, HttpStatusCode.MethodNotAllowed, "method_not_allowed");
        Assert.Contains("POST", response.Content.Headers.Allow);
    }

    [Theory]
    [InlineData("status/401", HttpStatusCode.Unauthorized, "unauthorised")]
    [InlineData("status/403", HttpStatusCode.Forbidden, "forbidden")]
    [InlineData("status/409", HttpStatusCode.Conflict, "conflict")]
    [InlineData("status/429", HttpStatusCode.TooManyRequests, "rate_limit_exceeded")]
    [InlineData("status/503", HttpStatusCode.ServiceUnavailable, "service_unavailable")]
    [InlineData("failure", HttpStatusCode.InternalServerError, "internal_error")]
    [InlineData("dependency", HttpStatusCode.ServiceUnavailable, "dependency_timeout")]
    [InlineData("wait", HttpStatusCode.GatewayTimeout, "request_timeout")]
    public async Task FailureAndTimeoutResponsesAreSafeAndDistinct(string path, HttpStatusCode status, string code)
    {
        using HttpResponseMessage response = await fixture.Client.GetAsync(path, TestContext.Current.CancellationToken);

        await AssertProblemAsync(response, status, code);
    }

    private static async Task<JsonElement> AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("fixture-private", body, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", body, StringComparison.Ordinal);
        JsonElement problem = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.Equal((int)status, problem.GetProperty("status").GetInt32());
        Assert.Equal(code, problem.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("type").GetString()));
        Assert.False(string.IsNullOrWhiteSpace(problem.GetProperty("title").GetString()));
        Assert.Equal(Assert.Single(response.Headers.GetValues("X-Trace-Id")), problem.GetProperty("traceId").GetString());
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        return problem;
    }
}
