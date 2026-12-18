using Accordry.Api.Telemetry;
using Microsoft.AspNetCore.Diagnostics;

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
}
