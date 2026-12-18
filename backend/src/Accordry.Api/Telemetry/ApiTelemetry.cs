using System.Diagnostics;
using System.Reflection;
using OpenTelemetry.Exporter;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Accordry.Api.Telemetry;

internal static partial class ApiTelemetry
{
    private static readonly string Version = typeof(ApiTelemetry).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";
    private static readonly string InstanceId = Guid.NewGuid().ToString("N");

    public static void AddApiTelemetry(this WebApplicationBuilder builder)
    {
        Uri? endpoint = GetCollectorEndpoint(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(
                "Accordry.Api", serviceVersion: Version, serviceInstanceId: InstanceId))
            .WithTracing(traces =>
            {
                traces.AddAspNetCoreInstrumentation(options =>
                {
                    options.RecordException = false;
                    options.Filter = context => !IsProbe(context.Request);
                })
                    .AddProcessor(new RequestTraceProcessor());
                if (endpoint is not null)
                {
                    traces.AddOtlpExporter(options => ConfigureExporter(options, new Uri(endpoint, "v1/traces")));
                }
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter("Microsoft.AspNetCore.Hosting")
                    .SetExemplarFilter(ExemplarFilterType.AlwaysOff)
                    .AddView(instrument => instrument.Name == "http.server.request.duration"
                        ? new MetricStreamConfiguration
                        {
                            TagKeys = ["http.request.method", "http.route", "http.response.status_code"]
                        }
                        : MetricStreamConfiguration.Drop);
                if (endpoint is not null)
                {
                    metrics.AddOtlpExporter(options => ConfigureExporter(options, new Uri(endpoint, "v1/metrics")));
                }
            });
    }

    internal static string GetTraceId(HttpContext context)
    {
        return Activity.Current?.TraceId.ToHexString() ?? context.TraceIdentifier;
    }

    public static void UseApiTelemetry(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            Activity? activity = Activity.Current;
            // External trace context is for correlation only. Never propagate caller-supplied baggage.
            if (activity is not null)
            {
                activity.TraceStateString = null;
                foreach (string key in activity.Baggage.Select(pair => pair.Key).ToArray())
                {
                    activity.SetBaggage(key, null);
                }
            }

            if (IsProbe(context.Request) || !app.Logger.IsEnabled(LogLevel.Information))
            {
                await next(context);
                return;
            }

            string route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
            string method = NormaliseMethod(context.Request.Method);
            string traceId = GetTraceId(context);
            long start = Stopwatch.GetTimestamp();
            await next(context);
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            RequestCompleted(app.Logger, method, route, context.Response.StatusCode,
                elapsed, traceId, Version, InstanceId);
        });
    }

    private static bool IsProbe(HttpRequest request)
    {
        // Routing accepts one trailing slash. Additional slashes produce an unmatched request.
        ReadOnlySpan<char> rawPath = request.Path.Value.AsSpan();
        ReadOnlySpan<char> path = rawPath.EndsWith('/') ? rawPath[..^1] : rawPath;
        return HttpMethods.IsGet(request.Method) && (path.Equals("/health/live", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/health/ready", StringComparison.OrdinalIgnoreCase));
    }

    internal static string NormaliseMethod(string? method)
    {
        return method is "GET" or "HEAD" or "POST" or "PUT" or "DELETE" or "CONNECT" or "OPTIONS" or "TRACE" or "PATCH"
            ? method
            : "_OTHER";
    }

    private static Uri? GetCollectorEndpoint(string? value)
    {
        return value switch
        {
            _ when string.IsNullOrWhiteSpace(value) => null,
            _ when Uri.TryCreate(value, UriKind.Absolute, out Uri? endpoint) && IsAllowedCollector(endpoint)
                => new Uri(endpoint.AbsoluteUri.TrimEnd('/') + "/"),
            _ => throw new InvalidOperationException(
                "OTEL_EXPORTER_OTLP_ENDPOINT requires an HTTPS or loopback HTTP base URL without credentials, query or fragment.")
        };
    }

    private static bool IsAllowedCollector(Uri endpoint)
    {
        bool allowedScheme = endpoint.Scheme == Uri.UriSchemeHttps
            || (endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback);
        return allowedScheme && endpoint.UserInfo.Length == 0 && endpoint.Query.Length == 0 && endpoint.Fragment.Length == 0;
    }

    private static void ConfigureExporter(OtlpExporterOptions options, Uri endpoint)
    {
        options.Protocol = OtlpExportProtocol.HttpProtobuf;
        options.Endpoint = endpoint;
    }

    [LoggerMessage(EventId = 1000, Level = LogLevel.Information,
        Message = "{Method} {Route} returned {StatusCode} in {DurationMs:F2} ms (trace {TraceId}, version {Version}, instance {InstanceId})")]
    private static partial void RequestCompleted(ILogger logger, string method, string route, int statusCode,
        double durationMs, string traceId, string version, string instanceId);
}
