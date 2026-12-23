using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace FiscalDocuments.Api.Controllers;

public sealed class FiscalDocumentQueryOperationFilter : IOperationFilter
{
    private static readonly IReadOnlyDictionary<string, string> ListParameterDescriptions =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["pageNumber"] = "Número da página, começando em 1. Padrão: 1.",
            ["pageSize"] = "Itens por página, padrão: 20; mínimo: 1; máximo: 100.",
            ["issuedFrom"] = "Limite inferior inclusivo em ISO 8601 com Z ou offset explícito; comparação pelo instante UTC. Exemplo: 2025-01-02T10:30:00-03:00.",
            ["issuedBefore"] = "Limite superior exclusivo em ISO 8601 com Z ou offset explícito; comparação pelo instante UTC.",
            ["taxId"] = "Correspondência exata com emitente ou destinatário; espaços externos são removidos. Não valida CNPJ nem normaliza pontuação.",
            ["stateCode"] = "UF validada entre as 27 unidades federativas; espaços externos são removidos e letras são normalizadas para maiúsculas.",
            ["type"] = "Tipo público: NFe, CTe ou NFSe; nomes aceitos sem distinção entre maiúsculas e minúsculas."
        };

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var path = context.ApiDescription.RelativePath?.TrimEnd('/');
        var method = context.ApiDescription.HttpMethod;
        if (string.Equals(path, "api/v1/fiscal-documents", StringComparison.OrdinalIgnoreCase)
            && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            operation.Tags ??= new HashSet<OpenApiTagReference>();
            operation.Tags.Clear();
            operation.Tags.Add(new OpenApiTagReference("Fiscal Documents"));
            DescribeList(operation);
            return;
        }

        if (string.Equals(path, "api/v1/fiscal-documents/{id}", StringComparison.OrdinalIgnoreCase)
            && string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase))
        {
            operation.Tags ??= new HashSet<OpenApiTagReference>();
            operation.Tags.Clear();
            operation.Tags.Add(new OpenApiTagReference("Fiscal Documents"));
            DescribeDetails(operation);
        }
    }

    private static void DescribeList(OpenApiOperation operation)
    {
        operation.Summary = "Lista documentos fiscais.";
        operation.Description =
            "Requer a política `FiscalDocuments.Read` e API Key de perfil operacional ou administrativo. " +
            "`pageNumber` começa em 1 (padrão 1); `pageSize` tem padrão 20 e máximo 100. " +
            "`issuedFrom` é inclusivo e `issuedBefore` exclusivo; ambos exigem ISO 8601 com offset " +
            "explícito e são comparados pelo instante UTC. `taxId` é comparação exata com emitente ou " +
            "destinatário e não valida CNPJ; `stateCode` é normalizado para UF maiúscula; `type` aceita " +
            "`NFe`, `CTe` ou `NFSe`, sem distinção entre maiúsculas e minúsculas. Filtros podem ser combinados. " +
            "A ordenação é por emissão descendente e ID ascendente; " +
            "paginação e filtros são executados no banco, sem carregar o XML. `totalCount` e a página " +
            "são consultas separadas e podem divergir sob concorrência. A resposta contém os campos " +
            "`id`, `type`, `stateCode`, `issuedAt` e `totalAmount` e reflete dados cadastrais atuais; " +
            "a listagem omite identificadores fiscais do emitente e destinatário. Páginas válidas sem " +
            "resultados retornam 200 com `items: []`. Documentos sem UF, como o perfil atual de NFS-e, " +
            "não correspondem a filtro de UF. Exemplo sintético: `type=NFe&stateCode=SP&pageNumber=1&pageSize=20`. " +
            "Resposta sintética: `{\"items\":[{\"id\":\"00000000-0000-4000-8000-000000000001\"," +
            "\"type\":\"NFe\",\"stateCode\":\"SP\",\"issuedAt\":\"2025-01-02T10:30:00-03:00\"," +
            "\"totalAmount\":123.45}],\"totalCount\":1,\"pageNumber\":1,\"pageSize\":20,\"totalPages\":1}`.";
        DescribeParameters(operation, ListParameterDescriptions);
        AddResponseHeader(operation, "200", "Cache-Control", "no-store; a resposta contém dados fiscais.");
        SetResponseDescription(operation, "400", "Parâmetros inválidos ou combinação temporal inválida.");
        SetResponseDescription(operation, "401", "API Key ausente ou inválida.");
        SetResponseDescription(operation, "403", "Identidade autenticada sem a policy FiscalDocuments.Read.");
        SetResponseDescription(operation, "500", "Falha inesperada; Problem Details não revela detalhes internos.");
    }

    private static void DescribeDetails(OpenApiOperation operation)
    {
        operation.Summary = "Consulta os dados cadastrais atuais de um documento fiscal.";
        operation.Description =
            "Requer a política `FiscalDocuments.Read` e API Key de perfil operacional ou administrativo. " +
            "A resposta não inclui XML original, hash, identidade fiscal interna, versão de concorrência " +
            "ou histórico de auditoria. Obtenha o ETag forte desta resposta antes de executar PUT ou DELETE " +
            "com `If-Match`; uma atualização bem-sucedida retorna um ETag novo. Os campos são `id`, `type`, `issuerTaxId`, " +
            "`recipientTaxId`, `stateCode`, `issuedAt`, `totalAmount`, `description`, `createdAt` e " +
            "`updatedAt`. Exemplo de rota com UUID sintético: " +
            "`/api/v1/fiscal-documents/00000000-0000-4000-8000-000000000001`. " +
            "As respostas incluem `Cache-Control: no-store`. Resposta sintética: " +
            "`{\"id\":\"00000000-0000-4000-8000-000000000001\",\"type\":\"NFe\"," +
            "\"issuerTaxId\":\"00000000000000\",\"recipientTaxId\":null,\"stateCode\":\"SP\"," +
            "\"issuedAt\":\"2025-01-02T10:30:00-03:00\",\"totalAmount\":123.45," +
            "\"description\":null,\"createdAt\":\"2025-01-02T13:30:00Z\",\"updatedAt\":null}`.";
        if (operation.Parameters is not null)
        {
            foreach (var parameter in operation.Parameters)
            {
                if (parameter.Name == "id" && parameter is OpenApiParameter openApiParameter)
                {
                    openApiParameter.Description =
                        "UUID do documento. UUID malformado ou vazio retorna 400.";
                    if (openApiParameter.Schema is OpenApiSchema schema)
                    {
                        schema.Format = "uuid";
                    }
                }
            }
        }

        AddResponseHeader(operation, "200", "ETag", "ETag forte, entre aspas, derivado da versão opaca de concorrência.");
        AddResponseHeader(operation, "200", "Cache-Control", "no-store; a resposta contém dados fiscais.");
        SetResponseDescription(operation, "400", "UUID inválido ou vazio.");
        SetResponseDescription(operation, "401", "API Key ausente ou inválida.");
        SetResponseDescription(operation, "403", "Identidade autenticada sem a policy FiscalDocuments.Read.");
        SetResponseDescription(operation, "404", "Documento inexistente.");
        SetResponseDescription(operation, "500", "Falha inesperada; Problem Details não revela detalhes internos.");
    }

    private static void DescribeParameters(
        OpenApiOperation operation,
        IReadOnlyDictionary<string, string> descriptions)
    {
        if (operation.Parameters is null)
        {
            return;
        }

        foreach (var parameter in operation.Parameters)
        {
            if (descriptions.TryGetValue(parameter.Name ?? string.Empty, out var description)
                && parameter is OpenApiParameter openApiParameter)
            {
                openApiParameter.Description = description;
                if (openApiParameter.Name is "issuedFrom" or "issuedBefore"
                    && openApiParameter.Schema is OpenApiSchema schema)
                {
                    schema.Format = "date-time";
                }
            }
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

    private static void SetResponseDescription(OpenApiOperation operation, string statusCode, string description)
    {
        if (operation.Responses is not null
            && operation.Responses.TryGetValue(statusCode, out var response)
            && response is OpenApiResponse openApiResponse)
        {
            openApiResponse.Description = description;
        }
    }
}
