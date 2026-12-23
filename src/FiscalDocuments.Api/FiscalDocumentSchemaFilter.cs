using FiscalDocuments.Api.Controllers;
using FiscalDocuments.Api.Uploads;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace FiscalDocuments.Api;

public sealed class FiscalDocumentSchemaFilter : ISchemaFilter
{
    public void Apply(IOpenApiSchema schema, SchemaFilterContext context)
    {
        if (schema is not OpenApiSchema openApiSchema)
        {
            return;
        }

        if (context.Type == typeof(FiscalDocumentIngestionResponse))
        {
            openApiSchema.Description = "Identificador do documento persistido; o resumo é processado assincronamente.";
            DescribeProperty(openApiSchema, "id", "UUID opaco do documento fiscal.");
        }
        else if (context.Type == typeof(FiscalDocumentListResponse))
        {
            openApiSchema.Description =
                "Página de documentos fiscais com dados cadastrais atuais. Não inclui identificadores fiscais ou XML.";
            DescribeProperty(openApiSchema, "items", "Itens da página; tax IDs não são expostos na listagem.");
            DescribeProperty(openApiSchema, "totalCount", "Quantidade total que corresponde aos filtros.");
            DescribeProperty(openApiSchema, "pageNumber", "Número da página, começando em 1.");
            DescribeProperty(openApiSchema, "pageSize", "Quantidade máxima de itens solicitada para a página.");
            DescribeProperty(openApiSchema, "totalPages", "Quantidade total de páginas; zero quando não há itens.");
        }
        else if (context.Type == typeof(FiscalDocumentListItemResponse))
        {
            openApiSchema.Description =
                "Resumo cadastral de listagem. Os valores refletem o cadastro atual e não incluem tax IDs.";
            DescribeProperty(openApiSchema, "id", "UUID opaco do documento fiscal.");
            DescribeProperty(openApiSchema, "type", "Tipo público: NFe, CTe ou NFSe.");
            DescribeProperty(openApiSchema, "stateCode", "UF atual, quando disponível.");
            DescribeProperty(openApiSchema, "issuedAt", "Instante de emissão com o offset preservado.");
            DescribeProperty(openApiSchema, "totalAmount", "Valor total atual, quando disponível.");
        }
        else if (context.Type == typeof(FiscalDocumentDetailsResponse))
        {
            openApiSchema.Description =
                "Dados cadastrais atuais do documento. O XML original, hash e identidade fiscal interna não são expostos.";
            DescribeProperty(openApiSchema, "id", "UUID opaco do documento fiscal.");
            DescribeProperty(openApiSchema, "type", "Tipo público: NFe, CTe ou NFSe.");
            DescribeProperty(openApiSchema, "issuerTaxId", "Identificador fiscal cadastrado do emitente.");
            DescribeProperty(openApiSchema, "recipientTaxId", "Identificador fiscal cadastrado do destinatário, quando disponível.");
            DescribeProperty(openApiSchema, "stateCode", "UF cadastrada, quando disponível.");
            DescribeProperty(openApiSchema, "issuedAt", "Instante fiscal cadastrado com o offset preservado.");
            DescribeProperty(openApiSchema, "totalAmount", "Valor total cadastrado, quando disponível.");
            DescribeProperty(openApiSchema, "description", "Descrição cadastral atual, quando disponível.");
            DescribeProperty(openApiSchema, "createdAt", "Instante UTC de criação do registro.");
            DescribeProperty(openApiSchema, "updatedAt", "Instante UTC da última correção cadastral, quando houver.");
        }
        else if (context.Type == typeof(ProblemDetails))
        {
            openApiSchema.Description =
                "Erro HTTP sanitizado no formato Problem Details (RFC 9457), com código estável e traceId. " +
                "Exemplo sintético para entrada inválida: " +
                "{\"type\":\"about:blank\",\"title\":\"Invalid request\",\"status\":400," +
                "\"detail\":\"The request is invalid.\",\"instance\":\"/api/v1/fiscal-documents\"," +
                "\"code\":\"invalid_input\",\"traceId\":\"synthetic-trace-id\"}.";
            AddStringProperty(openApiSchema, "code", "Código público estável do erro.");
            AddStringProperty(openApiSchema, "traceId", "Identificador de correlação da requisição.");
            openApiSchema.Required ??= new HashSet<string>(StringComparer.Ordinal);
            openApiSchema.Required.Add("code");
            openApiSchema.Required.Add("traceId");
        }
    }

    private static void DescribeProperty(OpenApiSchema schema, string name, string description)
    {
        if (schema.Properties is not null
            && schema.Properties.TryGetValue(name, out var property)
            && property is OpenApiSchema propertySchema)
        {
            propertySchema.Description = description;
        }
    }

    private static void AddStringProperty(OpenApiSchema schema, string name, string description)
    {
        schema.Properties ??= new Dictionary<string, IOpenApiSchema>(StringComparer.Ordinal);
        schema.Properties[name] = new OpenApiSchema
        {
            Type = JsonSchemaType.String,
            Description = description
        };
    }
}
