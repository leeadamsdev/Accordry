using System.Security.Cryptography;
using Accordry.Api.Telemetry;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using StackExchange.Redis;

namespace Accordry.Api.Http;

internal sealed partial class ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken cancellationToken)
    {
        switch (exception)
        {
            case BadHttpRequestException badRequest:
                await ApiProblemWriter.WriteAsync(context, badRequest.StatusCode);
                break;
            case TimeoutException:
                await ApiProblemWriter.WriteResponseAsync(context, StatusCodes.Status503ServiceUnavailable, "dependency_timeout");
                break;
            case RedisException or NpgsqlException or CryptographicException
                or DbUpdateException { InnerException: NpgsqlException }
                or InvalidOperationException { InnerException: NpgsqlException }:
                LogUnavailable(logger, exception.GetType().Name, ApiTelemetry.GetTraceId(context));
                await ApiProblemWriter.WriteAsync(context, StatusCodes.Status503ServiceUnavailable);
                break;
            default:
                // Exception messages can contain input values or connection details.
                LogUnexpected(logger, exception.GetType().Name, ApiTelemetry.GetTraceId(context));
                await ApiProblemWriter.WriteAsync(context, StatusCodes.Status500InternalServerError);
                break;
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled {ExceptionType} on trace {TraceId}")]
    private static partial void LogUnexpected(ILogger logger, string exceptionType, string traceId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Dependency unavailable ({ExceptionType}) on trace {TraceId}")]
    private static partial void LogUnavailable(ILogger logger, string exceptionType, string traceId);
}
