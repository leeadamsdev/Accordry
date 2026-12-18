using Microsoft.OpenApi;

namespace Accordry.Api.Http;

internal static class ApiContract
{
    public static void AddApiContract(this IServiceCollection services)
    {
        services.AddOpenApi("v1", options =>
        {
            options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;
            options.AddOperationTransformer((operation, _, _) =>
            {
                if (operation.Responses is { } responses)
                {
                    foreach (OpenApiResponse response in responses.Values.OfType<OpenApiResponse>())
                    {
                        response.Headers ??= new Dictionary<string, IOpenApiHeader>();
                        response.Headers["X-Trace-Id"] = new OpenApiHeader
                        {
                            Description = "Trace identifier for correlating the response with API diagnostics.",
                            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                        };
                    }
                }

                return Task.CompletedTask;
            });
            options.AddDocumentTransformer((document, _, _) =>
            {
                document.Info.Title = "Accordry API";
                document.Info.Version = "v1";
                // Keep the contract portable across hosts and independent of the request's Host header.
                document.Servers = [new OpenApiServer { Url = "/" }];
                return Task.CompletedTask;
            });
        });
    }
}
