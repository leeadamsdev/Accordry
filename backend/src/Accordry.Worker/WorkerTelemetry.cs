using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Accordry.Worker;

internal static class WorkerTelemetry
{
    private const string Service = "Accordry.Worker";
    private static readonly Meter Meter = new(Service);
    public static readonly ActivitySource Source = new(Service);
    public static readonly Counter<long> Publications = Meter.CreateCounter<long>("delivery.publications");
    public static readonly Counter<long> Receipts = Meter.CreateCounter<long>("delivery.receipts");
    public static readonly Counter<long> Submissions = Meter.CreateCounter<long>("delivery.smtp.attempts");
    public static readonly Counter<long> Reconnects = Meter.CreateCounter<long>("delivery.reconnects");
    public static readonly Gauge<long> Depth = Meter.CreateGauge<long>("delivery.queue.depth");
    public static readonly Gauge<long> DeadLetters = Meter.CreateGauge<long>("delivery.dead.depth");
    public static readonly Gauge<double> Oldest = Meter.CreateGauge<double>("delivery.pending.age", "s");

    public static void AddWorkerTelemetry(this HostApplicationBuilder builder)
    {
        string? url = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        Uri? endpoint = string.IsNullOrWhiteSpace(url) ? null : Collector(url);
        string? version = typeof(WorkerTelemetry).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(Service, serviceVersion: version, serviceInstanceId: Guid.NewGuid().ToString("N")))
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(Service);
                if (endpoint is not null)
                {
                    metrics.AddOtlpExporter(options => Configure(options, new Uri(endpoint, "v1/metrics")));
                }
            })
            .WithTracing(tracing =>
            {
                tracing.AddSource(Service);
                if (endpoint is not null)
                {
                    tracing.AddOtlpExporter(options => Configure(options, new Uri(endpoint, "v1/traces")));
                }
            });
    }

    private static Uri Collector(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out Uri? endpoint)
            && (endpoint.Scheme == Uri.UriSchemeHttps || (endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback))
            && endpoint.UserInfo.Length == 0 && endpoint.Query.Length == 0 && endpoint.Fragment.Length == 0
            ? new Uri(endpoint.AbsoluteUri.TrimEnd('/') + "/")
            : throw new InvalidOperationException(
                "OTEL_EXPORTER_OTLP_ENDPOINT requires an HTTPS or loopback HTTP base URL without credentials, query or fragment.");
    }

    private static void Configure(OtlpExporterOptions options, Uri endpoint)
    {
        options.Protocol = OtlpExportProtocol.HttpProtobuf;
        options.Endpoint = endpoint;
    }
}
