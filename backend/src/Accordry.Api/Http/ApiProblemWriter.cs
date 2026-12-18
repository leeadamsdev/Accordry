using System.Text.Json;
using System.Text.Json.Serialization;
using Accordry.Api.Telemetry;
using Microsoft.AspNetCore.WebUtilities;

namespace Accordry.Api.Http;

internal sealed record ApiProblem(
    string Type, string Title, int Status, string Code, string TraceId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string[]>? Errors);

internal sealed class ApiProblemWriter : IProblemDetailsWriter
{
    public bool CanWrite(ProblemDetailsContext context)
    {
        return true;
    }

    public ValueTask WriteAsync(ProblemDetailsContext context)
    {
        int status = context.ProblemDetails.Status ?? context.HttpContext.Response.StatusCode;
        var validation = context.ProblemDetails as HttpValidationProblemDetails;
        return new ValueTask(WriteAsync(context.HttpContext, status, validation?.Errors));
    }

    public static Task WriteAsync(HttpContext context, int status, IDictionary<string, string[]>? errors = null)
    {
        string code = status switch
        {
            400 when errors is not null => "validation_failed",
            400 => "invalid_request",
            401 => "unauthorised",
            403 => "forbidden",
            404 => "not_found",
            405 => "method_not_allowed",
            409 => "conflict",
            413 => "payload_too_large",
            415 => "unsupported_media_type",
            429 => "rate_limit_exceeded",
            503 => "service_unavailable",
            504 => "request_timeout",
            >= 500 => "internal_error",
            _ => "request_rejected"
        };

        return WriteResponseAsync(context, status, code, errors);
    }

    public static Task WriteResponseAsync(HttpContext context, int status, string code, IDictionary<string, string[]>? errors = null)
    {
        string traceId = ApiTelemetry.GetTraceId(context);
        var problem = new ApiProblem(
            $"urn:accordry:problem:{code}", ReasonPhrases.GetReasonPhrase(status), status, code, traceId,
            errors?.ToDictionary(entry => FieldName(entry.Key), entry => entry.Value, StringComparer.Ordinal));

        context.Response.StatusCode = status;
        context.Response.Headers.CacheControl = "no-store";
        return context.Response.WriteAsJsonAsync(problem, options: null, contentType: "application/problem+json",
            cancellationToken: context.RequestAborted);
    }

    private static string FieldName(string key)
    {
        return string.Join('.', key.Split('.').Select(JsonNamingPolicy.CamelCase.ConvertName));
    }
}
