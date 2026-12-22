namespace FiscalDocuments.Infrastructure.Persistence.Models;

public sealed class FiscalDocumentRecord
{
    private Guid version;

    public Guid Id { get; set; }
    public int DocumentType { get; set; }
    public string FiscalIdentity { get; set; } = null!;
    public string ContentHash { get; set; } = null!;
    public string IssuerTaxId { get; set; } = null!;
    public string? RecipientTaxId { get; set; }
    public string? StateCode { get; set; }
    public long IssuedAtUtcTicks { get; set; }
    public short IssuedAtOffsetMinutes { get; set; }
    public decimal? TotalAmount { get; set; }
    public string? Description { get; set; }
    public long CreatedAtUtcTicks { get; set; }
    public long? UpdatedAtUtcTicks { get; set; }
    public Guid Version
    {
        get => version != Guid.Empty
            ? version
            : throw new InvalidOperationException("The persisted concurrency version is invalid.");
        set => version = value != Guid.Empty
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), "The concurrency version must not be empty.");
    }
    public FiscalDocumentContentRecord? Content { get; set; }
}
