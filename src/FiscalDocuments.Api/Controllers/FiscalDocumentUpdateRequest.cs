using System.Text.Json.Serialization;

namespace FiscalDocuments.Api.Controllers;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FiscalDocumentUpdateRequest(
    [property: JsonRequired] string? IssuerTaxId,
    [property: JsonRequired] string? IssuedAt,
    [property: JsonRequired] string? RecipientTaxId,
    [property: JsonRequired] string? StateCode,
    [property: JsonRequired] decimal? TotalAmount,
    [property: JsonRequired] string? Description,
    [property: JsonRequired] string? Reason);
