using System.Data.Common;
using FiscalDocuments.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace FiscalDocuments.Api.Health;

public sealed class PostgreSqlReadinessHealthCheck(IServiceScopeFactory scopeFactory) : IHealthCheck
{
    private const string RequiredSchemaQuery = """
        SELECT to_regclass('public.fiscal_documents') IS NOT NULL
            AND to_regclass('public.fiscal_document_contents') IS NOT NULL
            AND to_regclass('public.fiscal_document_summaries') IS NOT NULL
            AND to_regclass('public.fiscal_document_inbox') IS NOT NULL
            AND to_regclass('public.administrative_audits') IS NOT NULL
            AND to_regclass('public.outbox_messages') IS NOT NULL AS "Value"
        """;

    private readonly IServiceScopeFactory scopeFactory =
        scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));

    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<FiscalDocumentsDbContext>().Database;

        try
        {
            if ((await database.GetPendingMigrationsAsync(cancellationToken)).Any())
            {
                return HealthCheckResult.Unhealthy("The database schema is not current.");
            }

            var schemaIsAvailable = await database
                .SqlQueryRaw<bool>(RequiredSchemaQuery)
                .SingleAsync(cancellationToken);
            return schemaIsAvailable
                ? HealthCheckResult.Healthy()
                : HealthCheckResult.Unhealthy("The required database schema is unavailable.");
        }
        catch (DbException)
        {
            return HealthCheckResult.Unhealthy("PostgreSQL is unavailable or its schema is incomplete.");
        }
    }
}
