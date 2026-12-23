using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace FiscalDocuments.Api.Uploads;

public sealed class FiscalDocumentIngestionOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (!string.Equals(
                context.ApiDescription.RelativePath?.TrimEnd('/'),
                "api/v1/fiscal-documents",
                StringComparison.OrdinalIgnoreCase)
            || !string.Equals(context.ApiDescription.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        operation.Tags ??= new HashSet<OpenApiTagReference>();
        operation.Tags.Clear();
        operation.Tags.Add(new OpenApiTagReference("Fiscal Documents"));
        operation.Summary = "Ingere um documento fiscal XML.";
        operation.Description =
            "Requer API Key e a policy `FiscalDocuments.Ingest`. Recebe um único arquivo pelo campo " +
            "`file` em multipart/form-data. " +
            "Aceita NFe 4.00, CTe 4.00 e NFS-e nacional 1.01, com limite de 5 MiB para o XML " +
            "e até 64 KiB de overhead multipart (limite HTTP total de 5 MiB + 64 KiB). " +
            "O upload deve conter somente o arquivo `file`; MIME e extensão não identificam o tipo fiscal. " +
            "O conteúdo original é preservado. Um documento novo retorna 201 e `Location`; " +
            "reenvio idêntico retorna 200 com o identificador existente; a mesma identidade fiscal " +
            "com conteúdo divergente retorna 409. A persistência da Outbox é transacional e a resposta " +
            "não aguarda publicação RabbitMQ nem a geração do resumo, que é processado assincronamente. " +
            "A operação não valida integralmente XSD, assinatura digital ou autenticidade fiscal; " +
            "para NFS-e nacional, `dhProc` é utilizado como aproximação temporal de emissão. " +
            "Exemplo sintético de arquivo: `samples/xml/nfe/nfe.xml`. Erros Problem Details são " +
            "sanitizados e incluem `code`, `traceId` e `instance`, sem refletir XML ou valores recebidos.";
        operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Content = new Dictionary<string, IOpenApiMediaType>(StringComparer.Ordinal)
            {
                ["multipart/form-data"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Required = new HashSet<string>(StringComparer.Ordinal) { "file" },
                        Properties = new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal)
                        {
                            ["file"] = new OpenApiSchema
                            {
                                Type = JsonSchemaType.String,
                                Format = "binary",
                                Description =
                                    "Arquivo XML fiscal original; obrigatório, único e limitado a 5 MiB. " +
                                    "A parte pode usar application/octet-stream."
                            }
                        }
                    }
                }
            }
        };

        SetResponseDescription(operation, "201", "Documento novo persistido; `Location` aponta para a consulta individual.");
        SetResponseDescription(operation, "200", "Reenvio idêntico; retorna o identificador do documento existente.");
        SetResponseDescription(operation, "400", "Multipart, XML ou perfil fiscal inválido/não suportado.");
        SetResponseDescription(operation, "401", "API Key ausente ou inválida.");
        SetResponseDescription(operation, "403", "Identidade autenticada sem a policy FiscalDocuments.Ingest.");
        SetResponseDescription(operation, "409", "Identidade fiscal existente com conteúdo divergente.");
        SetResponseDescription(operation, "413", "XML acima de 5 MiB ou request acima de 5 MiB + 64 KiB.");
        SetResponseDescription(operation, "415", "Content-Type HTTP diferente de multipart/form-data.");
        SetResponseDescription(operation, "500", "Falha inesperada; Problem Details não revela detalhes internos.");
        AddLocationHeader(operation);
    }

    private static void SetResponseDescription(OpenApiOperation operation, string statusCode, string description)
    {
        if (operation.Responses is not null
            && operation.Responses.TryGetValue(statusCode, out var response)
            && response is OpenApiResponse openApiResponse)
        {
            openApiResponse.Description = description;
        }
    }

    private static void AddLocationHeader(OpenApiOperation operation)
    {
        if (operation.Responses is null
            || !operation.Responses.TryGetValue("201", out var response)
            || response is not OpenApiResponse openApiResponse)
        {
            return;
        }

        openApiResponse.Headers ??= new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
        openApiResponse.Headers["Location"] = new OpenApiHeader
        {
            Description = "URI relativa da consulta individual do documento recém-criado.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
        };
    }
}
