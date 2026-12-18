using System.Net;
using System.Text;
using System.Text.Json;
using Accordry.Api.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Accordry.Api.IntegrationTests.Telemetry;

public sealed class TelemetryTests
{
    private const string TraceId = "0123456789abcdef0123456789abcdef";
    private const string Sensitive = "sensitive-marker";

    [Theory]
    [InlineData("http://collector.example")]
    [InlineData("https://account:sensitive-marker@collector.example")]
    [InlineData("https://collector.example?token=sensitive-marker")]
    [InlineData("https://collector.example#sensitive-marker")]
    public void UnsafeCollectorEndpointsAreRejectedWithoutEchoingSecrets(string endpoint)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint;
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(builder.AddApiTelemetry);
        Assert.Contains("OTEL_EXPORTER_OTLP_ENDPOINT", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Sensitive, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(Sensitive, "/" + Sensitive, "_OTHER")]
    [InlineData("GET", "/health/live//", "GET")]
    public async Task UnmatchedRequestsAreCorrelatedAndRedactedEvenWhenTheCollectorRejectsBothSignals(
        string method, string path, string expectedMethod)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var log = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var traces = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var metrics = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using WebApplication collector = CreateCollector(traces, metrics);
        await collector.StartAsync(timeout.Token);
        var settings = new Dictionary<string, string>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = Assert.Single(collector.Urls) + "/collector",
            ["OTEL_BSP_SCHEDULE_DELAY"] = "100",
            ["OTEL_METRIC_EXPORT_INTERVAL"] = "100"
        };
        await using var api = new ApiProcess(environment: settings, onLog: line =>
        {
            Assert.DoesNotContain(Sensitive, line, StringComparison.Ordinal);
            Assert.DoesNotContain("/health/live", line, StringComparison.Ordinal);
            if (line.Contains(TraceId, StringComparison.Ordinal))
            {
                log.TrySetResult(line);
            }
        });
        Uri address = await api.GetAddressAsync(timeout.Token);
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false, ActivityHeadersPropagator = null })
        {
            BaseAddress = address
        };

        using HttpResponseMessage probe = await client.GetAsync("/health/live/", timeout.Token);
        Assert.Equal(HttpStatusCode.OK, probe.StatusCode);
        await SendRequestAsync(client, method, path, timeout.Token);
        AssertRequestLog(await log.Task.WaitAsync(timeout.Token), expectedMethod);
        byte[] tracePayload = await traces.Task.WaitAsync(timeout.Token);
        Assert.Contains(TraceId, Convert.ToHexStringLower(tracePayload), StringComparison.Ordinal);
        AssertSafePayload(tracePayload, "http.response.status_code");
        AssertSafePayload(await metrics.Task.WaitAsync(timeout.Token), "http.server.request.duration");

        using HttpResponseMessage afterFailure = await client.GetAsync("/health/live", timeout.Token);
        Assert.Equal(HttpStatusCode.OK, afterFailure.StatusCode);
    }

    private static async Task SendRequestAsync(HttpClient client, string method, string path, CancellationToken token)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), $"{path}?value={Sensitive}")
        {
            Content = new StringContent(Sensitive)
        };
        request.Headers.Add("traceparent", $"00-{TraceId}-0123456789abcdef-01");
        request.Headers.Add("tracestate", $"vendor={Sensitive}");
        request.Headers.Add("baggage", $"private={Sensitive}");
        request.Headers.Add("User-Agent", Sensitive);
        request.Headers.Add("Authorization", $"Bearer {Sensitive}");
        request.Headers.Add("Cookie", $"token={Sensitive}");

        using HttpResponseMessage response = await client.SendAsync(request, token);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(TraceId, Assert.Single(response.Headers.GetValues("X-Trace-Id")));
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        Assert.Equal(TraceId, document.RootElement.GetProperty("traceId").GetString());
    }

    private static void AssertRequestLog(string log, string expectedMethod)
    {
        using var document = JsonDocument.Parse(log);
        JsonElement state = document.RootElement.GetProperty("State");
        Assert.Equal(TraceId, state.GetProperty("TraceId").GetString());
        Assert.Equal(expectedMethod, state.GetProperty("Method").GetString());
        Assert.Equal("unmatched", state.GetProperty("Route").GetString());
        Assert.Equal(404, state.GetProperty("StatusCode").GetInt32());
    }

    private static void AssertSafePayload(byte[] payload, string signal)
    {
        // OTLP protobuf encodes names and string values as contiguous UTF-8.
        string text = Encoding.UTF8.GetString(payload);
        Assert.Contains("Accordry.Api", text, StringComparison.Ordinal);
        Assert.Contains(signal, text, StringComparison.Ordinal);
        Assert.DoesNotContain(Sensitive, text, StringComparison.Ordinal);
        Assert.DoesNotContain("/health/live", text, StringComparison.Ordinal);
    }

    private static WebApplication CreateCollector(TaskCompletionSource<byte[]> traces, TaskCompletionSource<byte[]> metrics)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1024 * 1024);
        builder.Logging.ClearProviders();
        WebApplication app = builder.Build();
        app.MapPost("/collector/v1/traces", context => RejectAsync(context, traces));
        app.MapPost("/collector/v1/metrics", context => RejectAsync(context, metrics));
        return app;
    }

    private static async Task RejectAsync(HttpContext context, TaskCompletionSource<byte[]> capture)
    {
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body, context.RequestAborted);
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.CompleteAsync();
        // A collector can receive a resource-only metrics batch before the first request completes.
        if (body.GetBuffer().AsSpan(0, (int)body.Length).IndexOf("http.response.status_code"u8) >= 0)
        {
            capture.TrySetResult(body.ToArray());
        }
    }
}
