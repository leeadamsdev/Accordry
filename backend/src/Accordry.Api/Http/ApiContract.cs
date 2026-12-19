using Accordry.Api.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Accordry.Api.Http;

internal static class ApiContract
{
    public static void AddApiContract(this IServiceCollection services)
    {
        services.AddOpenApi("v1", options =>
        {
            options.OpenApiVersion = OpenApiSpecVersion.OpenApi3_1;
            options.AddSchemaTransformer((schema, context, _) =>
            {
                ApplySchemaRules(schema, context.JsonTypeInfo.Type);
                return Task.CompletedTask;
            });
            options.AddOperationTransformer((operation, context, _) =>
            {
                AddBrowserContract(operation, context);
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
                document.Components ??= new OpenApiComponents();
                document.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    ["session"] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.ApiKey,
                        In = ParameterLocation.Cookie,
                        Name = BrowserAuthentication.CookieName
                    }
                };
                return Task.CompletedTask;
            });
        });
    }

    private static void ApplySchemaRules(OpenApiSchema schema, Type type)
    {
        if (type == typeof(ApiProblem))
        {
            schema.Required?.Remove("errors");
        }
        else if ((type == typeof(VerifyEmailRequest) || type == typeof(ResetPasswordRequest))
            && schema.Properties?["password"] is OpenApiSchema password)
        {
            // OpenAPI counts Unicode code points. The binding limit counts UTF-16 code units.
            password.MinLength = AccountCredentials.MinimumPasswordLength;
            password.MaxLength = AccountCredentials.MaximumPasswordLength;
            password.Description = "Include at least one non-whitespace character.";
        }
    }

    private static void AddBrowserContract(OpenApiOperation operation, OpenApiOperationTransformerContext context)
    {
        if (!context.Description.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any())
        {
            var scheme = new OpenApiSecuritySchemeReference("session", context.Document);
            operation.Security = [new OpenApiSecurityRequirement { [scheme] = [] }];
        }

        if (context.Description.HttpMethod is "POST" or "DELETE" or "PATCH" or "PUT")
        {
            operation.Parameters ??= [];
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = BrowserAuthentication.AntiforgeryHeader,
                In = ParameterLocation.Header,
                Required = true,
                Description = "Fetch a fresh token from /api/v1/auth/csrf after each change of identity.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.String }
            });
        }

        if (operation.Responses?.TryGetValue("429", out IOpenApiResponse? response) == true
            && response is OpenApiResponse throttled)
        {
            throttled.Headers ??= new Dictionary<string, IOpenApiHeader>();
            throttled.Headers["Retry-After"] = new OpenApiHeader
            {
                Description = "Seconds until another attempt is permitted.",
                Schema = new OpenApiSchema { Type = JsonSchemaType.Integer }
            };
        }
    }
}
