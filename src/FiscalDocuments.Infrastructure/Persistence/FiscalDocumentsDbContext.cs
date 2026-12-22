using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;

namespace FiscalDocuments.Infrastructure.Persistence;

public sealed class FiscalDocumentsDbContext(DbContextOptions<FiscalDocumentsDbContext> options)
    : DbContext(options)
{
    public DbSet<FiscalDocumentRecord> FiscalDocuments => Set<FiscalDocumentRecord>();
    public DbSet<FiscalDocumentContentRecord> FiscalDocumentContents => Set<FiscalDocumentContentRecord>();
    public DbSet<FiscalDocumentInboxRecord> FiscalDocumentInbox => Set<FiscalDocumentInboxRecord>();
    public DbSet<FiscalDocumentSummaryRecord> FiscalDocumentSummaries => Set<FiscalDocumentSummaryRecord>();
    public DbSet<AdministrativeAuditRecord> AdministrativeAudits => Set<AdministrativeAuditRecord>();
    public DbSet<OutboxMessageRecord> OutboxMessages => Set<OutboxMessageRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(FiscalDocumentsDbContext).Assembly);
    }
}
