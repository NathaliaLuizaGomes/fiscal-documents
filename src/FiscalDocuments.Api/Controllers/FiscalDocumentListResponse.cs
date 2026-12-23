namespace FiscalDocuments.Api.Controllers;

public sealed record FiscalDocumentListItemResponse(
    Guid Id,
    string Type,
    string? StateCode,
    DateTimeOffset IssuedAt,
    decimal? TotalAmount);

public sealed record FiscalDocumentListResponse(
    IReadOnlyList<FiscalDocumentListItemResponse> Items,
    long TotalCount,
    int PageNumber,
    int PageSize,
    long TotalPages);
