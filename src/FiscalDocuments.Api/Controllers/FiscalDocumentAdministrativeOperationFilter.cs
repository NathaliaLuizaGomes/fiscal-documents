using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace FiscalDocuments.Api.Controllers;

public sealed class FiscalDocumentAdministrativeOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var path = context.ApiDescription.RelativePath?.TrimEnd('/');
        if (!string.Equals(path, "api/v1/fiscal-documents/{id}", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        switch (context.ApiDescription.HttpMethod?.ToUpperInvariant())
        {
            case "PUT":
                DescribeUpdate(operation, context);
                break;
            case "DELETE":
                DescribeDelete(operation);
                break;
        }
    }

    private static void DescribeUpdate(OpenApiOperation operation, OperationFilterContext context)
    {
        operation.Tags ??= new HashSet<OpenApiTagReference>();
        operation.Tags.Clear();
        operation.Tags.Add(new OpenApiTagReference("Fiscal Documents"));
        operation.Summary = "Atualiza os dados cadastrais de um documento fiscal.";
        operation.Description =
            "Operação administrativa destinada ao suporte interno para corrigir dados administrativos " +
            "do documento fiscal, preservando o XML fiscal original. Não constitui retificação fiscal oficial. " +
            "Exige autenticação por API Key administrativa e " +
            "a policy `FiscalDocuments.Write`, aplicada pelo servidor. Não é cancelamento, " +
            "substituição de XML ou alteração de assinatura. " +
            "É uma substituição completa: todas as propriedades do corpo devem estar presentes; " +
            "`recipientTaxId`, `stateCode`, `totalAmount` e `description` aceitam `null` explícito " +
            "para remover o valor. Propriedades desconhecidas são rejeitadas. Campos editáveis: " +
            "`issuerTaxId`, `issuedAt`, `recipientTaxId`, `stateCode`, `totalAmount` e `description`; " +
            "`reason` é obrigatório e registrado na auditoria. ID, tipo, identidade fiscal, hash, " +
            "XML original, criação, resumo derivado do XML e dados de eventos não são alteráveis. " +
            "O ator é obtido exclusivamente da identidade autenticada configurada no servidor; " +
            "a API Key compartilhada identifica um perfil/cliente, não uma pessoa. " +
            "Envie um único ETag forte obtido no GET individual em `If-Match`. Ausência retorna 428; " +
            "sintaxe inválida, wildcard ou lista de tags não suportada retorna 400; wildcard e listas " +
            "são formas válidas do protocolo HTTP, mas não são aceitas por este contrato. Tag fraca ou " +
            "versão desatualizada retorna 412; documento inexistente retorna 404 quando UUID e precondição " +
            "são válidos. A comparação final é atômica na persistência. " +
            "Sucesso retorna 200 com os dados cadastrais atuais, novo ETag e `Cache-Control: no-store`. " +
            "Os erros usam Problem Details sanitizado com `code`, `traceId` e `instance`; falhas HTTP " +
            "geradas antes do pipeline podem ter representação diferente. " +
            "Exemplo sintético: " +
            "```json\n" +
            "{\n" +
            "  \"issuerTaxId\": \"00000000000000\",\n" +
            "  \"issuedAt\": \"2025-01-02T10:30:00-03:00\",\n" +
            "  \"recipientTaxId\": null,\n" +
            "  \"stateCode\": \"SP\",\n" +
            "  \"totalAmount\": 125.50,\n" +
            "  \"description\": \"Correção cadastral sintética\",\n" +
            "  \"reason\": \"Correção solicitada em chamado sintético\"\n" +
            "}\n" +
            "```";

        if (operation.RequestBody is OpenApiRequestBody requestBody)
        {
            requestBody.Description =
                "Substituição completa dos dados administrativos. Todas as propriedades são obrigatórias " +
                "no JSON; opcionais removidos devem ser enviados explicitamente como `null`.";
            if (context.SchemaRepository.Schemas.TryGetValue(
                    nameof(FiscalDocumentUpdateRequest),
                    out var schemaReference)
                && schemaReference is OpenApiSchema schema)
            {
                schema.Required ??= new HashSet<string>(StringComparer.Ordinal);
                foreach (var name in new[]
                         {
                             "issuerTaxId", "issuedAt", "recipientTaxId", "stateCode",
                             "totalAmount", "description", "reason"
                         })
                {
                    schema.Required.Add(name);
                }

                schema.AdditionalPropertiesAllowed = false;
                SetPropertyType(schema, "issuerTaxId", JsonSchemaType.String, nullable: false);
                SetPropertyType(schema, "issuedAt", JsonSchemaType.String, nullable: false);
                SetPropertyType(schema, "recipientTaxId", JsonSchemaType.String, nullable: true);
                SetPropertyType(schema, "stateCode", JsonSchemaType.String, nullable: true);
                SetPropertyType(schema, "totalAmount", JsonSchemaType.Number, nullable: true);
                SetPropertyType(schema, "description", JsonSchemaType.String, nullable: true);
                SetPropertyType(schema, "reason", JsonSchemaType.String, nullable: false);
                DescribeProperty(schema, "issuerTaxId", "Obrigatório e não nulo; identificador fiscal cadastral do emitente.");
                DescribeProperty(schema, "issuedAt", "Obrigatório e não nulo; ISO 8601 com offset explícito.");
                DescribeProperty(schema, "recipientTaxId", "Obrigatório; string para corrigir ou null para remover.");
                DescribeProperty(schema, "stateCode", "Obrigatório; UF para corrigir ou null para remover.");
                DescribeProperty(schema, "totalAmount", "Obrigatório; decimal para corrigir ou null para remover.");
                DescribeProperty(schema, "description", "Obrigatório; texto para corrigir ou null para remover.");
                DescribeProperty(schema, "reason", "Obrigatório e não nulo; justificativa persistida na auditoria.");
            }
        }

        AddIfMatchParameter(operation);
        AddResponseHeader(operation, "200", "ETag", "Nova versão forte e opaca persistida, entre aspas.");
        AddResponseHeader(operation, "200", "Cache-Control", "no-store; a resposta contém dados fiscais.");
        AddResponseHeader(operation, "400", "Cache-Control", "no-store.");
        AddResponseHeader(operation, "412", "Cache-Control", "no-store.");
        AddResponseHeader(operation, "428", "Cache-Control", "no-store.");
        SetResponseDescription(operation, "200", "Dados administrativos atualizados; retorna novo ETag e Cache-Control: no-store.");
        SetResponseDescription(operation, "400", "UUID, corpo JSON ou If-Match inválido; wildcard e listas não são suportados.");
        SetResponseDescription(operation, "401", "API Key ausente ou inválida.");
        SetResponseDescription(operation, "403", "Identidade autenticada sem a policy FiscalDocuments.Write.");
        SetResponseDescription(operation, "404", "Documento inexistente para UUID e precondição válidos.");
        SetResponseDescription(operation, "412", "ETag fraco ou versão desatualizada.");
        SetResponseDescription(operation, "415", "Content-Type diferente de application/json.");
        SetResponseDescription(operation, "428", "Header If-Match ausente.");
        SetResponseDescription(operation, "500", "Falha inesperada, incluindo TimestampNotIncreasing; sem Retry-After.");
    }

    private static void DescribeDelete(OpenApiOperation operation)
    {
        operation.Tags ??= new HashSet<OpenApiTagReference>();
        operation.Tags.Clear();
        operation.Tags.Add(new OpenApiTagReference("Fiscal Documents"));
        operation.Summary = "Exclui um documento fiscal.";
        operation.Description =
            "Exige API Key administrativa e a policy `FiscalDocuments.Write`, aplicada pelo servidor, " +
            "além de um único ETag forte em `If-Match`. Não exige justificativa porque o caso de uso " +
            "existente não a define. Ausência de precondição retorna 428; header malformado, wildcard " +
            "ou lista de tags não suportada retorna 400; ETag fraco ou desatualizado retorna 412. " +
            "A exclusão física e a comparação de versão são transacionais: conteúdo XML e resumo " +
            "associados são removidos por cascade, eventos pendentes da Outbox são removidos, e Inbox, " +
            "auditorias existentes e eventos processados permanecem. Mensagens já publicadas, backups " +
            "e cópias externas não são revogados. O consumidor trata eventos tardios para documentos " +
            "ausentes como terminais. Não há registro de auditoria durável específico para DELETE. " +
            "Sucesso retorna 204 sem corpo; chamadas repetidas podem retornar 404. Respostas incluem " +
            "`Cache-Control: no-store`. Erros usam Problem Details sanitizado com `code`, `traceId` e " +
            "`instance`, sem garantir formato uniforme para rejeições geradas diretamente pelo servidor.";

        AddIfMatchParameter(operation);
        AddResponseHeader(operation, "204", "Cache-Control", "no-store.");
        AddResponseHeader(operation, "400", "Cache-Control", "no-store.");
        AddResponseHeader(operation, "412", "Cache-Control", "no-store.");
        AddResponseHeader(operation, "428", "Cache-Control", "no-store.");
        SetResponseDescription(operation, "204", "Documento excluído sem corpo.");
        SetResponseDescription(operation, "400", "UUID ou If-Match inválido; wildcard e listas não são suportados.");
        SetResponseDescription(operation, "401", "API Key ausente ou inválida.");
        SetResponseDescription(operation, "403", "Identidade autenticada sem a policy FiscalDocuments.Write.");
        SetResponseDescription(operation, "404", "Documento inexistente para UUID e precondição válidos.");
        SetResponseDescription(operation, "412", "ETag fraco ou versão desatualizada.");
        SetResponseDescription(operation, "428", "Header If-Match ausente.");
        SetResponseDescription(operation, "500", "Falha inesperada; Problem Details não revela detalhes internos.");
    }

    private static void AddIfMatchParameter(OpenApiOperation operation)
    {
        operation.Parameters ??= [];
        operation.Parameters.Add(new OpenApiParameter
        {
            Name = "If-Match",
            In = ParameterLocation.Header,
            Required = true,
            Description =
                "Um ETag forte único retornado pelo GET individual. Wildcard e listas de tags não são " +
                "suportados e retornam 400; tag fraca ou versão desatualizada retorna 412.",
            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
        });
    }

    private static void SetPropertyType(
        OpenApiSchema schema,
        string name,
        JsonSchemaType type,
        bool nullable)
    {
        if (schema.Properties is not null
            && schema.Properties.TryGetValue(name, out var property)
            && property is OpenApiSchema propertySchema)
        {
            propertySchema.Type = nullable ? type | JsonSchemaType.Null : type;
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

    private static void SetResponseDescription(OpenApiOperation operation, string statusCode, string description)
    {
        if (operation.Responses is not null
            && operation.Responses.TryGetValue(statusCode, out var response)
            && response is OpenApiResponse openApiResponse)
        {
            openApiResponse.Description = description;
        }
    }

    private static void AddResponseHeader(
        OpenApiOperation operation,
        string statusCode,
        string name,
        string description)
    {
        if (operation.Responses is null
            || !operation.Responses.TryGetValue(statusCode, out var response)
            || response is not OpenApiResponse openApiResponse)
        {
            return;
        }

        var headers = openApiResponse.Headers
            ?? new Dictionary<string, IOpenApiHeader>(StringComparer.Ordinal);
        openApiResponse.Headers = headers;
        headers[name] = new OpenApiHeader
        {
            Description = description,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
        };
    }
}
