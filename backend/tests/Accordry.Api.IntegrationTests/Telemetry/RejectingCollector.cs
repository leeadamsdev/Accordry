using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Accordry.Api.IntegrationTests.Telemetry;

internal sealed class RejectingCollector(string traceMarker, string metricMarker)
{
    public TaskCompletionSource<byte[]> Traces { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<byte[]> Metrics { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public WebApplication CreateServer()
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 1024 * 1024);
        builder.Logging.ClearProviders();
        WebApplication app = builder.Build();
        app.MapPost("/collector/v1/traces", context => RejectAsync(context, Traces, traceMarker));
        app.MapPost("/collector/v1/metrics", context => RejectAsync(context, Metrics, metricMarker));
        return app;
    }

    private static async Task RejectAsync(HttpContext context, TaskCompletionSource<byte[]> capture, string marker)
    {
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body, context.RequestAborted);
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.CompleteAsync();
        // Ignore resource-only batches and unrelated activity before the scenario completes.
        if (body.GetBuffer().AsSpan(0, (int)body.Length).IndexOf(Encoding.UTF8.GetBytes(marker)) >= 0)
        {
            capture.TrySetResult(body.ToArray());
        }
    }
}
