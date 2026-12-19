using System.Net;
using System.Text.Json;
using Xunit;

namespace Accordry.Persistence.IntegrationTests.Authentication;

internal static class AuthHttp
{
    public static CancellationTokenSource CreateTimeout()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        return timeout;
    }

    public static async Task<string> GetTokenAsync(HttpClient client, Uri address, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync(new Uri(address, "csrf"), token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        JsonElement body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        string? value = body.GetProperty("token").GetString();
        Assert.False(string.IsNullOrEmpty(value));
        return value;
    }

    public static async Task<string> LoginAsync(HttpClient client, Uri address, Credentials credentials, CancellationToken token)
    {
        string csrf = await GetTokenAsync(client, address, token);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(address, "login"));
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Content = JsonContent.Create(credentials);
        using HttpResponseMessage response = await client.SendAsync(request, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        string cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"),
            header => header.StartsWith("__Host-Accordry=", StringComparison.Ordinal));
        string[] attributes = cookie.Split(';', StringSplitOptions.TrimEntries);
        foreach (string expected in new[] { "HttpOnly", "Secure", "SameSite=Lax", "Path=/" })
        {
            Assert.True(attributes.Contains(expected, StringComparer.OrdinalIgnoreCase));
        }

        Assert.DoesNotContain(attributes.Skip(1), value => value.StartsWith("Domain=", StringComparison.OrdinalIgnoreCase));
        JsonElement account = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal(credentials.Email, account.GetProperty("email").GetString());
        Assert.False(string.IsNullOrEmpty(account.GetProperty("id").GetString()));
        return attributes[0];
    }

    public static async Task AssertGetAsync(HttpClient client, Uri address, string route, HttpStatusCode expected, CancellationToken token)
    {
        using HttpResponseMessage response = await client.GetAsync(new Uri(address, route), token);
        Assert.Equal(expected, response.StatusCode);
    }

    public static async Task<JsonElement[]> SessionsAsync(HttpClient client, Uri address, CancellationToken token)
    {
        JsonElement[]? sessions = await client.GetFromJsonAsync<JsonElement[]>(new Uri(address, "sessions"), token);
        Assert.NotNull(sessions);
        Assert.Single(sessions, session => session.GetProperty("current").GetBoolean());
        return sessions;
    }

    public static async Task AssertWriteAsync(HttpClient client, Uri address, string route, string? csrf,
        HttpStatusCode expected, CancellationToken token, object? credentials = null, string? expectedCode = null)
    {
        HttpMethod method = route.StartsWith("sessions", StringComparison.Ordinal) ? HttpMethod.Delete : HttpMethod.Post;
        using var request = new HttpRequestMessage(method, new Uri(address, route));
        if (csrf is not null)
        {
            request.Headers.Add("X-CSRF-Token", csrf);
        }

        if (credentials is not null)
        {
            request.Content = JsonContent.Create(credentials);
        }

        using HttpResponseMessage response = await client.SendAsync(request, token);
        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.TooManyRequests)
        {
            Assert.True(response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        }

        if (!response.IsSuccessStatusCode)
        {
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            JsonElement problem = await response.Content.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal((int)expected, problem.GetProperty("status").GetInt32());
            Assert.False(string.IsNullOrEmpty(problem.GetProperty("code").GetString()));
            if (expectedCode is not null)
            {
                Assert.Equal(expectedCode, problem.GetProperty("code").GetString());
            }
        }
    }
}
