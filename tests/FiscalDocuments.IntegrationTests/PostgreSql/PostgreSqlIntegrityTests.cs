using System.Globalization;
using System.Text;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;
using FiscalDocuments.Infrastructure.Persistence.Stores;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace FiscalDocuments.IntegrationTests.PostgreSql;

public sealed partial class PostgreSqlIntegrationTests
{
    [TestCase("UPDATE fiscal_documents SET content_hash = 'invalid'", "ck_fiscal_documents_content_hash")]
    [TestCase("UPDATE fiscal_documents SET id = '00000000-0000-0000-0000-000000000000'", "ck_fiscal_documents_id")]
    [TestCase("UPDATE fiscal_documents SET version = '00000000-0000-0000-0000-000000000000'", "ck_fiscal_documents_version")]
    [TestCase("UPDATE fiscal_documents SET document_type = 99", "ck_fiscal_documents_document_type")]
    [TestCase("UPDATE fiscal_documents SET total_amount = 79228162514264337593543950336", "ck_fiscal_documents_total_amount")]
    [TestCase("UPDATE fiscal_documents SET issued_at_utc_ticks = 0", "ck_fiscal_documents_issued_at")]
    [TestCase("UPDATE fiscal_documents SET created_at_utc_ticks = 0", "ck_fiscal_documents_timestamps")]
    [TestCase("UPDATE fiscal_document_contents SET original_content = ''::bytea", "ck_fiscal_document_contents_nonempty")]
    public async Task Constraints_RejectInvalidValuesInPostgreSql(string sql, string constraint)
    {
        await using var context = CreateContext();
        await Create(context, Document(1, 1));
        var exception = Assert.ThrowsAsync<PostgresException>(async () =>
            await context.Database.ExecuteSqlRawAsync(sql));
        Assert.That(exception!.SqlState, Is.EqualTo(PostgresErrorCodes.CheckViolation));
        Assert.That(exception.ConstraintName, Is.EqualTo(constraint));
        await using var verify = CreateContext();
        Assert.That(await verify.FiscalDocuments.CountAsync(), Is.EqualTo(1));
        Assert.That(await verify.FiscalDocumentContents.CountAsync(), Is.EqualTo(1));
    }

    [TestCase("79228162514264337593543950335")]
    [TestCase("-79228162514264337593543950335")]
    [TestCase("0.0000000000000000000000000001")]
    [TestCase("-123456789.1234567890123456789")]
    [TestCase("1.2300")]
    public async Task RoundTrip_DecimalValuesPreserveNumericValue(string number)
    {
        var expected = decimal.Parse(number, CultureInfo.InvariantCulture);
        var document = Document(1, 1, amount: expected);
        await using var context = CreateContext();
        await Create(context, document);
        await using var verify = CreateContext();
        var loaded = await new FiscalDocumentReadStore(verify).GetByIdAsync(document.Id, CancellationToken.None);
        Assert.That(loaded!.TotalAmount, Is.EqualTo(expected));
    }

    [TestCase(-840)]
    [TestCase(-180)]
    [TestCase(345)]
    [TestCase(840)]
    public async Task RoundTrip_IssuedOffsetAndSubMicrosecondTicksArePreserved(int offsetMinutes)
    {
        var issued = Created.AddTicks(7).ToOffset(TimeSpan.FromMinutes(offsetMinutes));
        var document = Document(1, 1, issuedAt: issued);
        await using var context = CreateContext();
        await Create(context, document);
        await using var verify = CreateContext();
        var loaded = (await new FiscalDocumentAdministrativeStore(verify)
            .GetForChangeAsync(document.Id, CancellationToken.None))!;
        Assert.That(loaded.Document.IssuedAt.EqualsExact(issued), Is.True);
        Assert.That(loaded.Document.CreatedAt.EqualsExact(Created), Is.True);
        Assert.That(loaded.Document.UpdatedAt, Is.Null);
    }

    [Test]
    public async Task RoundTrip_UnicodeNfseAndMaximumIdentityPreserveOrdinalIdentity()
    {
        var maxIdentity = FiscalIdentity.CreateNfse(new string('\u0800', 128), new string('\u0800', 512));
        var unicodeIdentity = FiscalIdentity.CreateNfse("synthetic|😀", "synthetic:é|😀");
        var max = FiscalDocument.Create(maxIdentity, ContentHash.Create(1.ToString("x64")),
            FiscalDocumentAdministrativeData.Create("000-A", Created), Created);
        var unicode = FiscalDocument.Create(unicodeIdentity, ContentHash.Create(2.ToString("x64")),
            FiscalDocumentAdministrativeData.Create("ALPHA-012", Created), Created);
        await using var context = CreateContext();
        await Create(context, max);
        await Create(context, unicode);
        var store = new FiscalDocumentIngestionStore(context);
        var maxResult = await store.FindByIdentityAsync(maxIdentity, CancellationToken.None);
        var unicodeResult = await store.FindByIdentityAsync(unicodeIdentity, CancellationToken.None);
        await using var verify = CreateContext();
        var reconstructed = (await new FiscalDocumentAdministrativeStore(verify)
            .GetForChangeAsync(unicode.Id, CancellationToken.None))!;

        Assert.That(Encoding.UTF8.GetByteCount(maxIdentity.CanonicalValue), Is.EqualTo(1934));
        Assert.That(maxResult!.Id, Is.EqualTo(max.Id));
        Assert.That(unicodeResult!.Id, Is.EqualTo(unicode.Id));
        Assert.That(reconstructed.Document.Identity, Is.EqualTo(unicodeIdentity));
        Assert.That(reconstructed.Document.IssuerTaxId, Is.EqualTo("ALPHA-012"));
    }

    [Test]
    public async Task RoundTrip_NfseUnicodeNormalizationIsNotApplied()
    {
        var composed = FiscalIdentity.CreateNfse("synthetic", "\u00e9");
        var decomposed = FiscalIdentity.CreateNfse("synthetic", "e\u0301");
        var upper = FiscalIdentity.CreateNfse("synthetic", "\u00c9");
        var first = FiscalDocument.Create(composed, ContentHash.Create(1.ToString("x64")),
            FiscalDocumentAdministrativeData.Create("synthetic-1", Created), Created);
        var second = FiscalDocument.Create(decomposed, ContentHash.Create(2.ToString("x64")),
            FiscalDocumentAdministrativeData.Create("synthetic-2", Created), Created);
        var third = FiscalDocument.Create(upper, ContentHash.Create(3.ToString("x64")),
            FiscalDocumentAdministrativeData.Create("synthetic-3", Created), Created);
        await using var context = CreateContext();
        await Create(context, first);
        await Create(context, second);
        await Create(context, third);
        var store = new FiscalDocumentIngestionStore(context);
        Assert.That((await store.FindByIdentityAsync(composed, CancellationToken.None))!.Id, Is.EqualTo(first.Id));
        Assert.That((await store.FindByIdentityAsync(decomposed, CancellationToken.None))!.Id, Is.EqualTo(second.Id));
        Assert.That((await store.FindByIdentityAsync(upper, CancellationToken.None))!.Id, Is.EqualTo(third.Id));
    }

    [TestCase(1L)]
    [TestCase(3155378975999999999L)]
    public async Task RoundTrip_IssueTimestampAtUtcBoundaries(long ticks)
    {
        var issued = new DateTimeOffset(ticks, TimeSpan.Zero);
        var document = Document(1, 1, issuedAt: issued);
        await using var context = CreateContext();
        await Create(context, document);
        await using var verify = CreateContext();
        var loaded = await new FiscalDocumentReadStore(verify).GetByIdAsync(document.Id, CancellationToken.None);
        Assert.That(loaded!.IssuedAt.EqualsExact(issued), Is.True);
    }

    [TestCase(FiscalDocumentType.NFe)]
    [TestCase(FiscalDocumentType.CTe)]
    public async Task RoundTrip_AccessKeyPreservesLengthAndLeadingZeros(FiscalDocumentType type)
    {
        var document = Document(1, 1, type);
        await using var context = CreateContext();
        await Create(context, document);
        await using var verify = CreateContext();
        var stored = (await new FiscalDocumentAdministrativeStore(verify)
            .GetForChangeAsync(document.Id, CancellationToken.None))!;
        Assert.That(stored.Document.Identity.CanonicalValue, Is.EqualTo(document.Identity.CanonicalValue));
        Assert.That(stored.Document.Identity.CanonicalValue, Has.Length.EqualTo(44));
        Assert.That(stored.Document.Identity.CanonicalValue, Does.StartWith("000"));
    }

    [Test]
    public async Task Migration_CreatesNamedChecksAndForeignKeyInCatalog()
    {
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT conname FROM pg_catalog.pg_constraint
            WHERE connamespace = 'public'::regnamespace
            """, connection);
        var names = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        Assert.That(names, Does.Contain("ck_fiscal_documents_content_hash")
            .And.Contain("ck_fiscal_documents_version")
            .And.Contain("ck_fiscal_documents_total_amount")
            .And.Contain("fk_fiscal_document_contents_document")
            .And.Contain("ck_fiscal_document_contents_nonempty")
            .And.Contain("ck_outbox_messages_ids"));
    }
}
