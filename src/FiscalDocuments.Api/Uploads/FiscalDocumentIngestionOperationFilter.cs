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

        operation.Summary = "Ingere um documento fiscal XML.";
        operation.Description =
            "Recebe um único arquivo pelo campo `file` em multipart/form-data. " +
            "Aceita NFe 4.00, CTe 4.00 e NFS-e nacional 1.01, com limite de 5 MiB para o XML " +
            "e até 64 KiB de overhead multipart. O conteúdo original é preservado. " +
            "Reenvios idênticos retornam o identificador existente; a mesma identidade fiscal " +
            "com conteúdo divergente resulta em conflito. O resumo é processado assincronamente. " +
            "A operação não valida integralmente XSD, assinatura digital ou autenticidade fiscal; " +
            "para NFS-e nacional, `dhProc` é utilizado como aproximação temporal de emissão.";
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
                                Description = "Arquivo XML fiscal original; tamanho máximo de 5 MiB."
                            }
                        }
                    }
                }
            }
        };
    }
}
