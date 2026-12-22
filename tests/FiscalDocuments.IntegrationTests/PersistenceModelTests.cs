using System.Text;
using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;
using FiscalDocuments.Infrastructure;
using FiscalDocuments.Infrastructure.Persistence;
using FiscalDocuments.Infrastructure.Persistence.Mapping;
using FiscalDocuments.Infrastructure.Persistence.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace FiscalDocuments.IntegrationTests;

[TestFixture]
public sealed class PersistenceModelTests
{
    [Test]
    public void Model_MapsConstraintsIndexesAndSeparateContent()
    {
        using var context = CreateContext();
        var model = context.GetService<IDesignTimeModel>().Model;
        var document = model.FindEntityType(typeof(FiscalDocumentRecord))!;
        var content = model.FindEntityType(typeof(FiscalDocumentContentRecord))!;
        var audit = model.FindEntityType(typeof(AdministrativeAuditRecord))!;
        var outbox = model.FindEntityType(typeof(OutboxMessageRecord))!;

        Assert.Multiple(() =>
        {
            Assert.That(document.GetTableName(), Is.EqualTo("fiscal_documents"));
            Assert.That(document.FindPrimaryKey()!.Properties.Single().Name, Is.EqualTo(nameof(FiscalDocumentRecord.Id)));
            Assert.That(document.FindProperty(nameof(FiscalDocumentRecord.Version))!.IsConcurrencyToken, Is.True);
            Assert.That(document.FindProperty(nameof(FiscalDocumentRecord.Version))!.GetPropertyAccessMode(),
                Is.EqualTo(PropertyAccessMode.Property));
            Assert.That(document.FindProperty(nameof(FiscalDocumentRecord.FiscalIdentity))!.GetCollation(), Is.EqualTo("C"));
            Assert.That(document.FindProperty(nameof(FiscalDocumentRecord.ContentHash))!.GetMaxLength(), Is.EqualTo(64));
            Assert.That(document.FindProperty(nameof(FiscalDocumentRecord.TotalAmount))!.GetColumnType(), Is.EqualTo("numeric"));
            Assert.That(document.FindProperty(nameof(FiscalDocumentRecord.TotalAmount))!.IsNullable, Is.True);
            Assert.That(document.FindProperty(nameof(FiscalDocumentRecord.IssuedAtUtcTicks))!.GetColumnType(), Is.EqualTo("bigint"));
            Assert.That(document.GetIndexes().Single(x => x.GetDatabaseName() == "ux_fiscal_documents_type_identity").IsUnique, Is.True);
            Assert.That(document.GetIndexes().Single(x => x.GetDatabaseName() == "ux_fiscal_documents_content_hash").IsUnique, Is.True);
            Assert.That(document.GetCheckConstraints().Select(x => x.Name),
                Does.Contain("ck_fiscal_documents_content_hash").And.Contain("ck_fiscal_documents_issued_at")
                    .And.Contain("ck_fiscal_documents_total_amount").And.Contain("ck_fiscal_documents_id")
                    .And.Contain("ck_fiscal_documents_version"));
            Assert.That(content.FindProperty(nameof(FiscalDocumentContentRecord.OriginalContent))!.GetColumnType(), Is.EqualTo("bytea"));
            Assert.That(content.GetForeignKeys().Single().DeleteBehavior, Is.EqualTo(DeleteBehavior.Cascade));
            Assert.That(audit.GetForeignKeys(), Is.Empty);
            Assert.That(audit.GetCheckConstraints().Select(x => x.Name), Does.Contain("ck_administrative_audits_ids"));
            Assert.That(audit.FindProperty(nameof(AdministrativeAuditRecord.ChangedFields))!.GetColumnType(), Is.EqualTo("integer[]"));
            Assert.That(outbox.GetForeignKeys(), Is.Empty);
            Assert.That(outbox.GetCheckConstraints().Select(x => x.Name),
                Does.Contain("ck_outbox_messages_ids").And.Contain("ck_outbox_messages_dispatch_state")
                    .And.Contain("ck_outbox_messages_attempt_count").And.Contain("ck_outbox_messages_failure_code")
                    .And.Contain("ck_outbox_messages_terminal_failure_code"));
            Assert.That(outbox.FindProperty(nameof(OutboxMessageRecord.Payload))!.GetColumnType(), Is.EqualTo("jsonb"));
            Assert.That(outbox.FindProperty(nameof(OutboxMessageRecord.AttemptCount))!.GetColumnType(), Is.EqualTo("integer"));
            Assert.That(outbox.FindProperty(nameof(OutboxMessageRecord.LeaseId))!.GetColumnType(), Is.EqualTo("uuid"));
            Assert.That(outbox.GetIndexes().Single().GetFilter(),
                Is.EqualTo("processed_at_utc_ticks IS NULL AND terminal_at_utc_ticks IS NULL"));
        });
    }

    [Test]
    public void Migration_MatchesModelAndGeneratesSchemaWithoutConnecting()
    {
        using var context = CreateContext();

        var pendingChanges = context.Database.HasPendingModelChanges();
        var sql = context.GetService<IMigrator>().GenerateScript();

        Assert.Multiple(() =>
        {
            Assert.That(pendingChanges, Is.False);
            Assert.That(sql, Does.Contain("CREATE TABLE fiscal_documents"));
            Assert.That(sql, Does.Contain("CREATE UNIQUE INDEX ux_fiscal_documents_type_identity"));
            Assert.That(sql, Does.Contain("ON DELETE CASCADE"));
            Assert.That(sql, Does.Contain("CREATE TABLE administrative_audits"));
            Assert.That(sql, Does.Contain("CREATE TABLE outbox_messages"));
            Assert.That(sql, Does.Contain("CONSTRAINT ck_fiscal_documents_version CHECK"));
            Assert.That(sql, Does.Contain("CONSTRAINT ck_administrative_audits_ids CHECK"));
            Assert.That(sql, Does.Contain("CONSTRAINT ck_outbox_messages_ids CHECK"));
            Assert.That(sql, Does.Contain("UPDATE outbox_messages"));
        });
    }

    [Test]
    public void Model_TimestampChecksMatchDomainBounds()
    {
        using var context = CreateContext();
        var document = context.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(FiscalDocumentRecord))!;
        var checks = document.GetCheckConstraints();
        var issuedAt = checks.Single(x => x.Name == "ck_fiscal_documents_issued_at").Sql;
        var timestamps = checks.Single(x => x.Name == "ck_fiscal_documents_timestamps").Sql;

        Assert.Multiple(() =>
        {
            Assert.That(issuedAt, Does.Contain("issued_at_utc_ticks BETWEEN 1 AND 3155378975999999999"));
            Assert.That(issuedAt, Does.Contain("issued_at_offset_minutes BETWEEN -840 AND 840"));
            Assert.That(issuedAt, Does.Contain("BETWEEN 0 AND 3155378975999999999"));
            Assert.That(timestamps, Does.Contain("created_at_utc_ticks BETWEEN 1 AND 3155378975999999999"));
            Assert.That(timestamps, Does.Contain("updated_at_utc_ticks > created_at_utc_ticks"));
            Assert.That(timestamps, Does.Contain("updated_at_utc_ticks <= 3155378975999999999"));
        });
    }

    [Test]
    public void Mapper_MaximumNfseIdentityAndSubMicrosecondTimestamps_RoundTripExactlyInMemory()
    {
        var identity = FiscalIdentity.CreateNfse(new string('\u4e2d', 128), new string('\u4e2d', 512));
        var issuedAt = new DateTimeOffset(2025, 6, 1, 12, 0, 0, TimeSpan.FromMinutes(345)).AddTicks(7);
        var createdAt = new DateTimeOffset(2025, 6, 2, 0, 0, 0, TimeSpan.Zero).AddTicks(1);
        var updatedAt = createdAt.AddTicks(1);
        var original = FiscalDocument.Reconstitute(
            Guid.NewGuid(), identity, ContentHash.Create(new string('A', 64)),
            FiscalDocumentAdministrativeData.Create("tax-\U0001F600", issuedAt, totalAmount: decimal.MaxValue),
            createdAt, updatedAt);
        var version = Guid.NewGuid();

        var record = FiscalDocumentMapper.ToRecord(original, version);
        var restored = FiscalDocumentMapper.ToDomain(record);

        Assert.Multiple(() =>
        {
            Assert.That(identity.CanonicalValue.Length, Is.EqualTo(654));
            Assert.That(Encoding.UTF8.GetByteCount(identity.CanonicalValue), Is.EqualTo(1934));
            Assert.That(restored.Identity, Is.EqualTo(identity));
            Assert.That(restored.ContentHash, Is.EqualTo(original.ContentHash));
            Assert.That(restored.IssuedAt.EqualsExact(issuedAt), Is.True);
            Assert.That(restored.CreatedAt, Is.EqualTo(createdAt));
            Assert.That(restored.UpdatedAt, Is.EqualTo(updatedAt));
            Assert.That(restored.TotalAmount, Is.EqualTo(decimal.MaxValue));
            Assert.That(record.Version, Is.EqualTo(version));
        });
    }

    [Test]
    public void Mapper_NfseDelimitersAndSupplementaryCharacters_AreUnambiguous()
    {
        var identity = FiscalIdentity.CreateNfse("scope|:😀", "id:|😀");
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var document = FiscalDocument.Create(identity, ContentHash.Create(new string('0', 64)),
            FiscalDocumentAdministrativeData.Create("issuer", now), now);
        var record = FiscalDocumentMapper.ToRecord(document, Guid.NewGuid());

        Assert.That(FiscalDocumentMapper.ToDomain(record).Identity, Is.EqualTo(identity));
        record.FiscalIdentity += "x";
        Assert.Throws<InvalidOperationException>(() => FiscalDocumentMapper.ToDomain(record));
    }

    [Test]
    public void Mapper_ExtremeDecimalsAndDates_PreservesValuesInMemory()
    {
        var identity = FiscalIdentity.Create(FiscalDocumentType.NFe, new string('0', 44));
        var hash = ContentHash.Create(new string('f', 64));
        var createdAt = new DateTimeOffset(1, TimeSpan.Zero);
        var issuedAt = new DateTimeOffset(DateTime.MaxValue.Ticks, TimeSpan.Zero).ToOffset(TimeSpan.FromHours(-14));
        foreach (var amount in new decimal?[] { null, decimal.MinValue, decimal.MaxValue, 0.0000000000000000000000000001m })
        {
            var original = FiscalDocument.Create(identity, hash,
                FiscalDocumentAdministrativeData.Create("issuer", issuedAt, totalAmount: amount), createdAt);
            var restored = FiscalDocumentMapper.ToDomain(FiscalDocumentMapper.ToRecord(original, Guid.NewGuid()));

            Assert.That(restored.TotalAmount, Is.EqualTo(amount));
            Assert.That(restored.IssuedAt.EqualsExact(issuedAt), Is.True);
            Assert.That(restored.CreatedAt, Is.EqualTo(createdAt));
        }
    }

    [TestCase(1L, 840)]
    [TestCase(504000000000L, -840)]
    [TestCase(3155378471999999999L, 840)]
    [TestCase(3155378975999999999L, -840)]
    public void Mapper_IssueDateAtUtcAndOffsetBoundaries_PreservesExactValue(long utcTicks, short offsetMinutes)
    {
        var issuedAt = new DateTimeOffset(utcTicks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(offsetMinutes));
        var createdAt = new DateTimeOffset(1, TimeSpan.Zero);
        var original = FiscalDocument.Create(
            FiscalIdentity.Create(FiscalDocumentType.NFe, new string('0', 44)),
            ContentHash.Create(new string('f', 64)),
            FiscalDocumentAdministrativeData.Create("issuer", issuedAt),
            createdAt);

        var record = FiscalDocumentMapper.ToRecord(original, Guid.NewGuid());
        var restored = FiscalDocumentMapper.ToDomain(record);

        Assert.That(record.IssuedAtUtcTicks, Is.EqualTo(utcTicks));
        Assert.That(record.IssuedAtOffsetMinutes, Is.EqualTo(offsetMinutes));
        Assert.That(restored.IssuedAt.EqualsExact(issuedAt), Is.True);
    }

    [TestCase(0L, 840)]
    [TestCase(1L, -840)]
    [TestCase(3155378975999999999L, 840)]
    [TestCase(1L, 841)]
    public void Mapper_InvalidIssueUtcTicksOrOffset_RejectsPersistedState(long utcTicks, short offsetMinutes)
    {
        var record = CreateRecord();
        record.IssuedAtUtcTicks = utcTicks;
        record.IssuedAtOffsetMinutes = offsetMinutes;

        Assert.Catch<ArgumentException>(() => FiscalDocumentMapper.ToDomain(record));
    }

    [Test]
    public void Mapper_EmptyIdOrVersion_RejectsPersistedState()
    {
        var record = CreateRecord();
        record.Id = Guid.Empty;
        Assert.Throws<ArgumentOutOfRangeException>(() => FiscalDocumentMapper.ToDomain(record));
        Assert.Throws<ArgumentOutOfRangeException>(() => record.Version = Guid.Empty);

        var uninitialized = new FiscalDocumentRecord();
        Assert.Throws<InvalidOperationException>(() => _ = uninitialized.Version);
        Assert.Throws<InvalidOperationException>(() => FiscalDocumentMapper.ToDomain(uninitialized));
    }

    [Test]
    public void Mapper_DefaultOrNonIncreasingSystemTimestamps_RejectsPersistedState()
    {
        var record = CreateRecord();
        record.CreatedAtUtcTicks = 0;
        Assert.Throws<ArgumentOutOfRangeException>(() => FiscalDocumentMapper.ToDomain(record));

        record = CreateRecord();
        record.UpdatedAtUtcTicks = record.CreatedAtUtcTicks;
        Assert.Throws<ArgumentOutOfRangeException>(() => FiscalDocumentMapper.ToDomain(record));
    }

    [TestCase(FiscalDocumentType.NFe)]
    [TestCase(FiscalDocumentType.CTe)]
    public void Mapper_AccessKey_PreservesLeadingZeros(FiscalDocumentType type)
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var identity = FiscalIdentity.Create(type, new string('0', 43) + "1");
        var document = FiscalDocument.Create(identity, ContentHash.Create(new string('b', 64)),
            FiscalDocumentAdministrativeData.Create("issuer", now), now);

        var restored = FiscalDocumentMapper.ToDomain(FiscalDocumentMapper.ToRecord(document, Guid.NewGuid()));

        Assert.That(restored.Identity, Is.EqualTo(identity));
    }

    [Test]
    public void Infrastructure_RejectsSensitiveDatabaseLoggingOptions()
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>(() => services.AddInfrastructure("Host=localhost;Include Error Detail=true"));
        Assert.Throws<ArgumentException>(() => services.AddInfrastructure("Host=localhost;Log Parameters=true"));
        Assert.DoesNotThrow(() => services.AddInfrastructure("Host=localhost;Database=fiscaldocuments"));
    }

    [Test]
    public void Infrastructure_DoesNotEnableSensitiveDataLogging()
    {
        var services = new ServiceCollection().AddInfrastructure("Host=localhost;Database=fiscaldocuments");
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<FiscalDocumentsDbContext>();
        var coreOptions = context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>();

        Assert.That(coreOptions?.IsSensitiveDataLoggingEnabled ?? false, Is.False);
    }

    private static FiscalDocumentRecord CreateRecord()
    {
        var now = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var document = FiscalDocument.Create(
            FiscalIdentity.Create(FiscalDocumentType.NFe, new string('0', 44)),
            ContentHash.Create(new string('f', 64)),
            FiscalDocumentAdministrativeData.Create("issuer", now),
            now);
        return FiscalDocumentMapper.ToRecord(document, Guid.NewGuid());
    }

    private static FiscalDocumentsDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<FiscalDocumentsDbContext>().UseNpgsql().Options;
        return new FiscalDocumentsDbContext(options);
    }
}
