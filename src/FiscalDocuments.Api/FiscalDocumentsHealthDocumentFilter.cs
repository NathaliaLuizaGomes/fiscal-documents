using System;
using System.Linq;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace FiscalDocuments.Api;

public sealed class FiscalDocumentsHealthDocumentFilter : IDocumentFilter
{
    public void Apply(OpenApiDocument swaggerDoc, DocumentFilterContext context)
    {
        foreach (var path in swaggerDoc.Paths.Keys
                     .Where(path => path.StartsWith("/__test/", StringComparison.Ordinal))
                     .ToArray())
        {
            swaggerDoc.Paths.Remove(path);
        }

        swaggerDoc.Paths["/health/live"] = CreateHealthPath(
            "Verifica se o processo está ativo.",
            "A rota é anônima e verifica somente o processo, sem acessar dependências. " +
            "GET retorna JSON; HEAD retorna os mesmos status sem corpo. Outros métodos retornam 405 " +
            "com `Allow: GET, HEAD`. " +
            "Exemplo sintético: `{ \"status\": \"Healthy\" }`.",
            includeUnavailableResponse: false);
        swaggerDoc.Paths["/health/ready"] = CreateHealthPath(
            "Verifica a prontidão do serviço.",
            "A rota é anônima e verifica PostgreSQL, schema e migrations. Não depende do RabbitMQ " +
            "e não garante disponibilidade de todas as operações. Respostas expõem somente o estado geral. " +
            "GET retorna JSON; HEAD retorna os mesmos status sem corpo. Outros métodos retornam 405 " +
            "com `Allow: GET, HEAD`. " +
            "Exemplos sintéticos: `{ \"status\": \"Healthy\" }` ou `{ \"status\": \"Unhealthy\" }`.",
            includeUnavailableResponse: true);
    }

    private static OpenApiPathItem CreateHealthPath(
        string summary,
        string description,
        bool includeUnavailableResponse)
    {
        return new OpenApiPathItem
        {
            Operations = new Dictionary<HttpMethod, OpenApiOperation>
            {
                [HttpMethod.Get] = CreateHealthOperation(
                    summary, description, includeUnavailableResponse, isHead: false),
                [HttpMethod.Head] = CreateHealthOperation(
                    summary, description, includeUnavailableResponse, isHead: true)
            }
        };
    }

    private static OpenApiOperation CreateHealthOperation(
        string summary,
        string description,
        bool includeUnavailableResponse,
        bool isHead)
    {
        var responses = new OpenApiResponses
        {
            ["200"] = isHead
                ? new OpenApiResponse { Description = "Health check aprovado; sem corpo na resposta HEAD." }
                : JsonResponse("Health check aprovado.")
        };
        if (includeUnavailableResponse)
        {
            responses["503"] = isHead
                ? new OpenApiResponse
                {
                    Description = "Health check indisponível; resposta HEAD sem corpo e sem detalhes internos."
                }
                : JsonResponse("Health check indisponível; detalhes internos não são expostos.");
        }

        return new OpenApiOperation
        {
            Tags = new HashSet<OpenApiTagReference> { new("Health") },
            Summary = summary,
            Description = description,
            Security = [],
            Responses = responses
        };
    }

    private static OpenApiResponse JsonResponse(string description) =>
        new()
        {
            Description = description,
            Content = new Dictionary<string, IOpenApiMediaType>(StringComparer.Ordinal)
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Required = new HashSet<string>(StringComparer.Ordinal) { "status" },
                        Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
                        {
                            ["status"] = new OpenApiSchema
                            {
                                Type = JsonSchemaType.String,
                                Description = "Estado geral do health check."
                            }
                        }
                    }
                }
            }
        };
}
