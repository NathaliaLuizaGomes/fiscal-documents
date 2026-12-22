using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FiscalDocuments.IntegrationTests.PostgreSql;

public sealed partial class PostgreSqlIntegrationTests
{
    [Test]
    public async Task Migration_CreatesExpectedSchemaAndHasNoPendingMigrations()
    {
        await using var context = CreateContext();
        var applied = await context.Database.GetAppliedMigrationsAsync();
        var pending = await context.Database.GetPendingMigrationsAsync();
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT c.relname
            FROM pg_catalog.pg_class c
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND c.relkind IN ('r', 'i')
            """, connection);
        var objects = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            objects.Add(reader.GetString(0));
        }

        Assert.That(applied,
            Does.Contain("20261221235743_InitialFiscalDocumentsSchema")
                .And.Contain("20261222184134_TransactionalEventInboxAndDocumentSummary"));
        Assert.That(pending, Is.Empty);
        Assert.That(objects, Does.Contain("fiscal_documents")
            .And.Contain("fiscal_document_contents").And.Contain("administrative_audits")
            .And.Contain("outbox_messages").And.Contain("fiscal_document_inbox")
            .And.Contain("fiscal_document_summaries").And.Contain("ux_fiscal_documents_content_hash")
            .And.Contain("ux_fiscal_documents_type_identity"));

        await reader.DisposeAsync();
        await using var indexes = new NpgsqlCommand("""
            SELECT c.relname FROM pg_catalog.pg_index i
            JOIN pg_catalog.pg_class c ON c.oid = i.indexrelid
            JOIN pg_catalog.pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND i.indisunique
            """, connection);
        var uniqueIndexes = new List<string>();
        await using var indexReader = await indexes.ExecuteReaderAsync();
        while (await indexReader.ReadAsync())
        {
            uniqueIndexes.Add(indexReader.GetString(0));
        }

        Assert.That(uniqueIndexes, Does.Contain("ux_fiscal_documents_content_hash")
            .And.Contain("ux_fiscal_documents_type_identity")
            .And.Contain("pk_fiscal_document_inbox")
            .And.Contain("pk_fiscal_document_summaries"));
    }

    [Test]
    public async Task Database_FsyncAndCommitDurabilitySettingsAreEnabled()
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT current_setting('fsync'), current_setting('full_page_writes'), current_setting('synchronous_commit')",
            connection);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.That(await reader.ReadAsync(), Is.True);
        Assert.That(reader.GetString(0), Is.EqualTo("on"));
        Assert.That(reader.GetString(1), Is.EqualTo("on"));
        Assert.That(reader.GetString(2), Is.EqualTo("on"));
    }
}
