using FiscalDocuments.Domain.Entities;

namespace FiscalDocuments.UnitTests.Domain.Entities;

[TestFixture]
public sealed class FiscalDocumentAdministrativeDataTests
{
    private static readonly DateTimeOffset IssuedAt =
        new(2025, 6, 15, 10, 30, 0, TimeSpan.FromHours(-3));

    [Test]
    public void Create_ValidData_PreservesTaxIdentifiersAndIssueOffset()
    {
        var data = FiscalDocumentAdministrativeData.Create(
            " SYN-00000000001 ",
            IssuedAt,
            " SYN-00000000000123 ",
            " sp ",
            125.50m,
            " synthetic document ");

        Assert.That(data.IssuerTaxId, Is.EqualTo("SYN-00000000001"));
        Assert.That(data.RecipientTaxId, Is.EqualTo("SYN-00000000000123"));
        Assert.That(data.StateCode, Is.EqualTo("SP"));
        Assert.That(data.IssuedAt, Is.EqualTo(IssuedAt));
        Assert.That(data.IssuedAt.Offset, Is.EqualTo(TimeSpan.FromHours(-3)));
        Assert.That(data.TotalAmount, Is.EqualTo(125.50m));
        Assert.That(data.Description, Is.EqualTo("synthetic document"));
    }

    [Test]
    public void Create_OptionalValuesOmitted_PreservesAbsence()
    {
        var data = FiscalDocumentAdministrativeData.Create("A0000000000001", IssuedAt);

        Assert.That(data.RecipientTaxId, Is.Null);
        Assert.That(data.StateCode, Is.Null);
        Assert.That(data.TotalAmount, Is.Null);
        Assert.That(data.Description, Is.Null);
    }

    [Test]
    public void Create_AlphanumericTaxIdentifier_IsAcceptedAsString()
    {
        var data = FiscalDocumentAdministrativeData.Create("AB123456789012", IssuedAt);

        Assert.That(data.IssuerTaxId, Is.EqualTo("AB123456789012"));
    }

    [Test]
    public void Create_MaximumTaxIdentifierLength_IsAccepted()
    {
        var value = new string('A', FiscalDocumentAdministrativeData.MaximumTaxIdentifierLength);

        var data = FiscalDocumentAdministrativeData.Create(value, IssuedAt);

        Assert.That(data.IssuerTaxId, Has.Length.EqualTo(FiscalDocumentAdministrativeData.MaximumTaxIdentifierLength));
    }

    [TestCase("")]
    [TestCase("   ")]
    public void Create_InvalidIssuerTaxIdentifier_ThrowsArgumentException(string? issuerTaxId)
    {
        Assert.Throws<ArgumentException>(
            () => FiscalDocumentAdministrativeData.Create(issuerTaxId, IssuedAt));
    }

    [Test]
    public void Create_NullIssuerTaxIdentifier_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(
            () => FiscalDocumentAdministrativeData.Create(null, IssuedAt));
    }

    [Test]
    public void Create_OversizedIssuerTaxIdentifier_ThrowsArgumentException()
    {
        var value = new string('1', FiscalDocumentAdministrativeData.MaximumTaxIdentifierLength + 1);

        Assert.Throws<ArgumentException>(() => FiscalDocumentAdministrativeData.Create(value, IssuedAt));
    }

    [Test]
    public void Create_EmptyOptionalRecipientTaxIdentifier_IsRejectedInsteadOfCleared()
    {
        Assert.Throws<ArgumentException>(
            () => FiscalDocumentAdministrativeData.Create("issuer-1", IssuedAt, recipientTaxId: " "));
    }

    [TestCase("ZZ")]
    [TestCase("S")]
    [TestCase("")]
    [TestCase("   ")]
    public void Create_InvalidStateCode_ThrowsArgumentException(string stateCode)
    {
        Assert.Throws<ArgumentException>(
            () => FiscalDocumentAdministrativeData.Create("issuer-1", IssuedAt, stateCode: stateCode));
    }

    [Test]
    public void Create_DefaultIssueDate_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => FiscalDocumentAdministrativeData.Create("issuer-1", default));
    }

    [Test]
    public void Create_ZeroUtcTicksWithPositiveOffset_RejectsDefaultInstant()
    {
        var sameInstantAsDefault = DateTimeOffset.MinValue.ToOffset(TimeSpan.FromHours(14));

        Assert.That(sameInstantAsDefault.UtcTicks, Is.Zero);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => FiscalDocumentAdministrativeData.Create("issuer-1", sameInstantAsDefault));
    }

    [Test]
    public void Create_EmptyDescription_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(
            () => FiscalDocumentAdministrativeData.Create("issuer-1", IssuedAt, description: " "));
    }

    [Test]
    public void Create_OversizedDescription_ThrowsArgumentException()
    {
        var description = new string('x', FiscalDocumentAdministrativeData.MaximumDescriptionLength + 1);

        Assert.Throws<ArgumentException>(
            () => FiscalDocumentAdministrativeData.Create("issuer-1", IssuedAt, description: description));
    }

    [Test]
    public void Create_InvalidUnicodeOrNullCharacter_RejectsAffectedFields()
    {
        Assert.Throws<ArgumentException>(() => FiscalDocumentAdministrativeData.Create("x\ud800", IssuedAt));
        Assert.Throws<ArgumentException>(() => FiscalDocumentAdministrativeData.Create("issuer", IssuedAt, recipientTaxId: "\udc00"));
        Assert.Throws<ArgumentException>(() => FiscalDocumentAdministrativeData.Create("issuer", IssuedAt, description: "x\0y"));
        Assert.Throws<ArgumentException>(() => FiscalDocumentAdministrativeData.Create("issuer", IssuedAt, description: "x\ud800"));
    }

    [Test]
    public void Create_ValidSupplementaryUnicode_PreservesText()
    {
        var data = FiscalDocumentAdministrativeData.Create("tax-\U0001F600", IssuedAt, description: "note-\U0001F600");

        Assert.That(data.IssuerTaxId, Is.EqualTo("tax-\U0001F600"));
        Assert.That(data.Description, Is.EqualTo("note-\U0001F600"));
    }

    [Test]
    public void ToString_DoesNotExposeAdministrativeData()
    {
        var data = FiscalDocumentAdministrativeData.Create("synthetic-tax-id", IssuedAt);

        Assert.That(data.ToString(), Does.Not.Contain("synthetic-tax-id"));
    }
}
