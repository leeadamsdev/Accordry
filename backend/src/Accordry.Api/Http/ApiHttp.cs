using System.Text.Json;
using System.Text.Json.Serialization;
using Accordry.Api.Telemetry;
using Microsoft.AspNetCore.Http.Timeouts;

namespace Accordry.Api.Http;

internal static class ApiHttp
{
    public static void AddApiHttp(this WebApplicationBuilder builder)
    {
        int seconds = builder.Configuration.GetValue("Http:RequestTimeoutSeconds", 20);
        if (seconds is < 1 or > 25)
        {
            throw new InvalidOperationException("Http:RequestTimeoutSeconds must be between 1 and 25 to stay below the proxy timeout.");
        }

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 1_048_576;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
        });
        builder.Services.AddRequestTimeouts(options => options.DefaultPolicy = new RequestTimeoutPolicy
        {
            Timeout = TimeSpan.FromSeconds(seconds),
            TimeoutStatusCode = StatusCodes.Status504GatewayTimeout
        });

        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            JsonSerializerOptions json = options.SerializerOptions;
            json.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            json.PropertyNameCaseInsensitive = false;
            json.NumberHandling = JsonNumberHandling.Strict;
            json.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            json.AllowDuplicateProperties = false;
            json.MaxDepth = 32;
            json.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false));
        });
        builder.Services.AddValidation();
        builder.Services.AddSingleton<IProblemDetailsWriter, ApiProblemWriter>();
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<ApiExceptionHandler>();
        builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
    }

    public static void UseApiHttp(this WebApplication app)
    {
        app.Use((context, next) =>
        {
            string traceId = ApiTelemetry.GetTraceId(context);
            context.Response.OnStarting(() =>
            {
                IHeaderDictionary headers = context.Response.Headers;
                headers["X-Trace-Id"] = traceId;
                headers.XContentTypeOptions = "nosniff";
                headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
                return Task.CompletedTask;
            });
            return next(context);
        });
        app.UseExceptionHandler();
        // Write timeout problems after the timeout middleware restores the client's cancellation token.
        app.UseStatusCodePages(context =>
            ApiProblemWriter.WriteAsync(context.HttpContext, context.HttpContext.Response.StatusCode));
        app.UseRequestTimeouts();
    }
}
