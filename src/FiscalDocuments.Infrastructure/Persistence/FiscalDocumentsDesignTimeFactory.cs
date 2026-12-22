using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace FiscalDocuments.Infrastructure.Persistence;

public sealed class FiscalDocumentsDesignTimeFactory : IDesignTimeDbContextFactory<FiscalDocumentsDbContext>
{
    public FiscalDocumentsDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<FiscalDocumentsDbContext>();
        var connectionString = Environment.GetEnvironmentVariable("ConnectionStrings__FiscalDocuments");
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            options.UseNpgsql();
        }
        else
        {
            options.UseNpgsql(DependencyInjection.ValidateConnectionString(connectionString));
        }

        return new FiscalDocumentsDbContext(options.Options);
    }
}
