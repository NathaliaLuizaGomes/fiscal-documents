using FiscalDocuments.Domain.Entities;
using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;

namespace FiscalDocuments.UnitTests.Domain.Entities;

[TestFixture]
public sealed class FiscalDocumentTests
{
    private static readonly DateTimeOffset CreatedAt =
        new(2025, 6, 16, 12, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset IssuedAt =
        new(2025, 6, 15, 10, 30, 0, TimeSpan.FromHours(-3));

    [Test]
    public void Create_ValidDocument_DerivesTypeAndPreservesFiscalValues()
    {
        var identity = CreateIdentity();
        var contentHash = CreateHash();
        var data = CreateData();

        var document = FiscalDocument.Create(identity, contentHash, data, CreatedAt);

        Assert.That(document.Id, Is.Not.EqualTo(Guid.Empty));
        Assert.That(document.Type, Is.EqualTo(FiscalDocumentType.NFe));
        Assert.That(document.Identity, Is.SameAs(identity));
        Assert.That(document.ContentHash, Is.SameAs(contentHash));
        Assert.That(document.IssuerTaxId, Is.EqualTo(data.IssuerTaxId));
        Assert.That(document.IssuedAt, Is.EqualTo(IssuedAt));
        Assert.That(document.CreatedAt, Is.EqualTo(CreatedAt));
        Assert.That(document.UpdatedAt, Is.Null);
    }

    [Test]
    public void Create_NullIdentity_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(
            () => FiscalDocument.Create(null, CreateHash(), CreateData(), CreatedAt));
    }

    [Test]
    public void Create_NullContentHash_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(
            () => FiscalDocument.Create(CreateIdentity(), null, CreateData(), CreatedAt));
    }

    [Test]
    public void Create_NullAdministrativeData_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(
            () => FiscalDocument.Create(CreateIdentity(), CreateHash(), null, CreatedAt));
    }

    [Test]
    public void Create_DefaultCreationTimestamp_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => FiscalDocument.Create(CreateIdentity(), CreateHash(), CreateData(), default));
    }

    [Test]
    public void Create_NonUtcCreationTimestamp_ThrowsArgumentException()
    {
        var localOffsetTimestamp = new DateTimeOffset(2025, 6, 16, 12, 0, 0, TimeSpan.FromHours(-3));

        Assert.Throws<ArgumentException>(
            () => FiscalDocument.Create(CreateIdentity(), CreateHash(), CreateData(), localOffsetTimestamp));
    }

    [Test]
    public void Reconstitute_ValidState_PreservesIdentityAndExactTimestamps()
    {
        var id = Guid.NewGuid();
        var updatedAt = CreatedAt.AddTicks(1);

        var document = FiscalDocument.Reconstitute(id, CreateIdentity(), CreateHash(), CreateData(), CreatedAt, updatedAt);

        Assert.That(document.Id, Is.EqualTo(id));
        Assert.That(document.CreatedAt, Is.EqualTo(CreatedAt));
        Assert.That(document.UpdatedAt, Is.EqualTo(updatedAt));
        Assert.That(document.IssuedAt.EqualsExact(IssuedAt), Is.True);
    }

    [Test]
    public void Reconstitute_InvalidIdOrTimestamps_RejectsState()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FiscalDocument.Reconstitute(Guid.Empty, CreateIdentity(), CreateHash(), CreateData(), CreatedAt, null));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FiscalDocument.Reconstitute(Guid.NewGuid(), CreateIdentity(), CreateHash(), CreateData(), CreatedAt, CreatedAt));
        Assert.Throws<ArgumentException>(() =>
            FiscalDocument.Reconstitute(Guid.NewGuid(), CreateIdentity(), CreateHash(), CreateData(), CreatedAt,
                CreatedAt.AddTicks(1).ToOffset(TimeSpan.FromHours(1))));
    }

    [Test]
    public void Reconstitute_UtcTimestampBoundaries_PreserveExactTicks()
    {
        var min = new DateTimeOffset(1, TimeSpan.Zero);
        var max = DateTimeOffset.MaxValue;

        var first = FiscalDocument.Reconstitute(Guid.NewGuid(), CreateIdentity(), CreateHash(), CreateData(), min, min.AddTicks(1));
        var last = FiscalDocument.Reconstitute(Guid.NewGuid(), CreateIdentity(), CreateHash(), CreateData(), max.AddTicks(-1), max);

        Assert.That(first.CreatedAt.UtcTicks, Is.EqualTo(1));
        Assert.That(first.UpdatedAt!.Value.UtcTicks, Is.EqualTo(2));
        Assert.That(last.CreatedAt.UtcTicks, Is.EqualTo(DateTime.MaxValue.Ticks - 1));
        Assert.That(last.UpdatedAt!.Value.UtcTicks, Is.EqualTo(DateTime.MaxValue.Ticks));
    }

    [Test]
    public void Reconstitute_DefaultAndNonIncreasingTimestamps_AreRejected()
    {
        var min = new DateTimeOffset(1, TimeSpan.Zero);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FiscalDocument.Reconstitute(Guid.NewGuid(), CreateIdentity(), CreateHash(), CreateData(), default, null));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FiscalDocument.Reconstitute(Guid.NewGuid(), CreateIdentity(), CreateHash(), CreateData(), min, default(DateTimeOffset)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            FiscalDocument.Reconstitute(Guid.NewGuid(), CreateIdentity(), CreateHash(), CreateData(), min, min));
    }

    [Test]
    public void UpdateAdministrativeData_ChangedValues_UpdatesAllEditableFieldsAndPreservesOriginalIdentity()
    {
        var identity = CreateIdentity();
        var contentHash = CreateHash();
        var document = FiscalDocument.Create(identity, contentHash, CreateData(), CreatedAt);
        var id = document.Id;
        var createdAt = document.CreatedAt;
        var updatedData = FiscalDocumentAdministrativeData.Create(
            "AB123456789012",
            new DateTimeOffset(2025, 6, 15, 12, 30, 0, TimeSpan.FromHours(2)),
            recipientTaxId: "recipient-2",
            stateCode: "rj",
            totalAmount: -42.75m,
            description: "corrected for administration");
        var updatedAt = CreatedAt.AddSeconds(1);

        var changed = document.UpdateAdministrativeData(updatedData, updatedAt);

        Assert.That(changed, Is.True);
        Assert.That(document.Id, Is.EqualTo(id));
        Assert.That(document.Type, Is.EqualTo(FiscalDocumentType.NFe));
        Assert.That(document.Identity, Is.SameAs(identity));
        Assert.That(document.ContentHash, Is.SameAs(contentHash));
        Assert.That(document.CreatedAt, Is.EqualTo(createdAt));
        Assert.That(document.IssuerTaxId, Is.EqualTo("AB123456789012"));
        Assert.That(document.RecipientTaxId, Is.EqualTo("recipient-2"));
        Assert.That(document.StateCode, Is.EqualTo("RJ"));
        Assert.That(document.IssuedAt.EqualsExact(updatedData.IssuedAt), Is.True);
        Assert.That(document.TotalAmount, Is.EqualTo(-42.75m));
        Assert.That(document.Description, Is.EqualTo("corrected for administration"));
        Assert.That(document.UpdatedAt, Is.EqualTo(updatedAt));
    }

    [Test]
    public void UpdateAdministrativeData_RemovingOptionalValues_SetsThemToNull()
    {
        var document = CreateDocument(
            FiscalDocumentAdministrativeData.Create(
                "issuer-1",
                IssuedAt,
                recipientTaxId: "recipient-1",
                stateCode: "SP",
                totalAmount: 10m,
                description: "previous"));
        var updatedData = FiscalDocumentAdministrativeData.Create("issuer-1", IssuedAt);

        var changed = document.UpdateAdministrativeData(updatedData, CreatedAt.AddSeconds(1));

        Assert.That(changed, Is.True);
        Assert.That(document.RecipientTaxId, Is.Null);
        Assert.That(document.StateCode, Is.Null);
        Assert.That(document.TotalAmount, Is.Null);
        Assert.That(document.Description, Is.Null);
    }

    [Test]
    public void UpdateAdministrativeData_NoEffectiveChanges_ReturnsFalseAndPreservesUpdatedAt()
    {
        var document = CreateDocument();

        var changed = document.UpdateAdministrativeData(CreateData(), CreatedAt);

        Assert.That(changed, Is.False);
        Assert.That(document.UpdatedAt, Is.Null);
    }

    [Test]
    public void UpdateAdministrativeData_NullData_ThrowsWithoutChangingDocument()
    {
        var document = CreateDocument();

        Assert.Throws<ArgumentNullException>(
            () => document.UpdateAdministrativeData(null!, CreatedAt.AddSeconds(1)));

        Assert.That(document.IssuerTaxId, Is.EqualTo("issuer-1"));
        Assert.That(document.UpdatedAt, Is.Null);
    }

    [Test]
    public void UpdateAdministrativeData_RepeatedValues_ReturnsFalseAndPreservesPreviousTimestamp()
    {
        var document = CreateDocument();
        var firstUpdatedAt = CreatedAt.AddSeconds(1);
        document.UpdateAdministrativeData(
            FiscalDocumentAdministrativeData.Create("issuer-2", IssuedAt),
            firstUpdatedAt);

        var changed = document.UpdateAdministrativeData(
            FiscalDocumentAdministrativeData.Create("issuer-2", IssuedAt),
            firstUpdatedAt.AddSeconds(1));

        Assert.That(changed, Is.False);
        Assert.That(document.UpdatedAt, Is.EqualTo(firstUpdatedAt));
    }

    [Test]
    public void UpdateAdministrativeData_DifferentIssueOffsetForSameInstant_IsAnEffectiveChange()
    {
        var document = CreateDocument();
        var sameInstantDifferentOffset = IssuedAt.ToOffset(TimeSpan.Zero);

        var changed = document.UpdateAdministrativeData(
            FiscalDocumentAdministrativeData.Create("issuer-1", sameInstantDifferentOffset),
            CreatedAt.AddSeconds(1));

        Assert.That(changed, Is.True);
        Assert.That(document.IssuedAt.EqualsExact(sameInstantDifferentOffset), Is.True);
    }

    [Test]
    public void UpdateAdministrativeData_InvalidTimestamp_LeavesDocumentUnchanged()
    {
        var document = CreateDocument();
        var originalIssuerTaxId = document.IssuerTaxId;
        var originalHash = document.ContentHash;
        var updatedData = FiscalDocumentAdministrativeData.Create("issuer-2", IssuedAt);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => document.UpdateAdministrativeData(updatedData, CreatedAt));

        Assert.That(document.IssuerTaxId, Is.EqualTo(originalIssuerTaxId));
        Assert.That(document.ContentHash, Is.SameAs(originalHash));
        Assert.That(document.UpdatedAt, Is.Null);
    }

    [Test]
    public void UpdateAdministrativeData_NonUtcTimestamp_LeavesDocumentUnchanged()
    {
        var document = CreateDocument();
        var updatedData = FiscalDocumentAdministrativeData.Create("issuer-2", IssuedAt);
        var nonUtcTimestamp = CreatedAt.AddSeconds(1).ToOffset(TimeSpan.FromHours(-3));

        Assert.Throws<ArgumentException>(
            () => document.UpdateAdministrativeData(updatedData, nonUtcTimestamp));

        Assert.That(document.IssuerTaxId, Is.EqualTo("issuer-1"));
        Assert.That(document.UpdatedAt, Is.Null);
    }

    [Test]
    public void UpdateAdministrativeData_InvalidAdministrativeDataCannotPartiallyChangeDocument()
    {
        var document = CreateDocument();

        Assert.Throws<ArgumentException>(
            () => FiscalDocumentAdministrativeData.Create(
                "issuer-2",
                IssuedAt,
                stateCode: "ZZ"));

        Assert.That(document.IssuerTaxId, Is.EqualTo("issuer-1"));
        Assert.That(document.StateCode, Is.Null);
        Assert.That(document.UpdatedAt, Is.Null);
    }

    [Test]
    public void UpdateAdministrativeData_NonIncreasingTimestamp_LeavesPreviousStateUnchanged()
    {
        var document = CreateDocument();
        var firstUpdatedAt = CreatedAt.AddSeconds(1);
        document.UpdateAdministrativeData(
            FiscalDocumentAdministrativeData.Create("issuer-2", IssuedAt),
            firstUpdatedAt);
        var previousTimestamp = document.UpdatedAt;

        Assert.Throws<ArgumentOutOfRangeException>(
            () => document.UpdateAdministrativeData(
                FiscalDocumentAdministrativeData.Create("issuer-3", IssuedAt),
                firstUpdatedAt));

        Assert.That(document.IssuerTaxId, Is.EqualTo("issuer-2"));
        Assert.That(document.UpdatedAt, Is.EqualTo(previousTimestamp));
    }

    private static FiscalDocument CreateDocument(
        FiscalDocumentAdministrativeData? administrativeData = null)
    {
        return FiscalDocument.Create(
            CreateIdentity(),
            CreateHash(),
            administrativeData ?? CreateData(),
            CreatedAt);
    }

    private static FiscalIdentity CreateIdentity()
    {
        return FiscalIdentity.Create(
            FiscalDocumentType.NFe,
            "00000000000000000000000000000000000000000000");
    }

    private static ContentHash CreateHash()
    {
        return ContentHash.Create("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789");
    }

    private static FiscalDocumentAdministrativeData CreateData()
    {
        return FiscalDocumentAdministrativeData.Create("issuer-1", IssuedAt);
    }
}
