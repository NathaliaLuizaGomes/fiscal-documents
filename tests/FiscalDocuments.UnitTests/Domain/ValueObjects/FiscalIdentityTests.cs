using FiscalDocuments.Domain.Enums;
using FiscalDocuments.Domain.ValueObjects;

namespace FiscalDocuments.UnitTests.Domain.ValueObjects;

[TestFixture]
public sealed class FiscalIdentityTests
{
    private const string SyntheticAccessKey = "00000000000000000000000000000000000000000000";

    [TestCase(FiscalDocumentType.NFe)]
    [TestCase(FiscalDocumentType.CTe)]
    public void Create_AccessKeyDocument_PreservesFortyFourDigits(FiscalDocumentType type)
    {
        var identity = FiscalIdentity.Create(type, SyntheticAccessKey);

        Assert.That(identity.Type, Is.EqualTo(type));
        Assert.That(identity.CanonicalValue, Is.EqualTo(SyntheticAccessKey));
    }

    [Test]
    public void Create_TrimsOuterWhitespaceWithoutChangingLeadingZeros()
    {
        var identity = FiscalIdentity.Create(FiscalDocumentType.NFe, $" {SyntheticAccessKey} ");

        Assert.That(identity.CanonicalValue, Is.EqualTo(SyntheticAccessKey));
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("0000000000000000000000000000000000000000000")]
    [TestCase("000000000000000000000000000000000000000000000")]
    [TestCase("0000000000000000000000000000000000000000000A")]
    [TestCase("0000000000000000000000000000000000000000000١")]
    public void Create_InvalidAccessKey_ThrowsArgumentException(string? value)
    {
        Assert.Throws<ArgumentException>(() => FiscalIdentity.Create(FiscalDocumentType.NFe, value));
    }

    [Test]
    public void Create_NullAccessKey_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(
            () => FiscalIdentity.Create(FiscalDocumentType.NFe, null));
    }

    [Test]
    public void Create_UndefinedType_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => FiscalIdentity.Create((FiscalDocumentType)99, SyntheticAccessKey));
    }

    [Test]
    public void Create_SameAccessKeyForDifferentDocumentTypes_HasDifferentIdentity()
    {
        var nfeIdentity = FiscalIdentity.Create(FiscalDocumentType.NFe, SyntheticAccessKey);
        var cteIdentity = FiscalIdentity.Create(FiscalDocumentType.CTe, SyntheticAccessKey);

        Assert.That(nfeIdentity, Is.Not.EqualTo(cteIdentity));
    }

    [Test]
    public void Create_NfseType_RequiresOriginScopedFactory()
    {
        Assert.Throws<ArgumentException>(
            () => FiscalIdentity.Create(FiscalDocumentType.NFSe, "invoice-1"));
    }

    [Test]
    public void CreateNfse_SameComponents_HaveValueEquality()
    {
        var first = FiscalIdentity.CreateNfse("municipal-layout-1", "0000123");
        var second = FiscalIdentity.CreateNfse("municipal-layout-1", "0000123");

        Assert.That(first, Is.EqualTo(second));
        Assert.That(first.GetHashCode(), Is.EqualTo(second.GetHashCode()));
        Assert.That(first.Type, Is.EqualTo(FiscalDocumentType.NFSe));
    }

    [Test]
    public void CreateNfse_DifferentOriginScopes_DoNotCollide()
    {
        var first = FiscalIdentity.CreateNfse("municipality-a", "0000123");
        var second = FiscalIdentity.CreateNfse("municipality-b", "0000123");

        Assert.That(first, Is.Not.EqualTo(second));
    }

    [Test]
    public void CreateNfse_LengthFraming_DistinguishesAmbiguousComponentBoundaries()
    {
        var first = FiscalIdentity.CreateNfse("AB", "C");
        var second = FiscalIdentity.CreateNfse("A", "BC");

        Assert.That(first.CanonicalValue, Is.Not.EqualTo(second.CanonicalValue));
    }

    [Test]
    public void CreateNfse_NormalizesOuterWhitespaceAndPreservesIdentifierZeros()
    {
        var identity = FiscalIdentity.CreateNfse(" scope ", " 0000123 ");

        Assert.That(identity.CanonicalValue, Is.EqualTo("NFSE|5:scope|7:0000123"));
    }

    [Test]
    public void CreateNfse_RejectsEmptyOrOversizedComponents()
    {
        Assert.Throws<ArgumentException>(() => FiscalIdentity.CreateNfse(" ", "id"));
        Assert.Throws<ArgumentException>(
            () => FiscalIdentity.CreateNfse("scope", new string('x', FiscalIdentity.MaximumNfseIdentifierLength + 1)));
    }

    [Test]
    public void CreateNfse_RejectsNullComponents()
    {
        Assert.Throws<ArgumentNullException>(() => FiscalIdentity.CreateNfse(null, "id"));
        Assert.Throws<ArgumentNullException>(() => FiscalIdentity.CreateNfse("scope", null));
    }

    [Test]
    public void CreateNfse_MalformedUnicode_IsRejectedWhileValidPairsArePreserved()
    {
        Assert.Throws<ArgumentException>(() => FiscalIdentity.CreateNfse("scope\ud800", "id"));
        Assert.Throws<ArgumentException>(() => FiscalIdentity.CreateNfse("scope", "\udc00id"));
        var valid = FiscalIdentity.CreateNfse("scope\U0001F600", "id");
        Assert.That(valid.CanonicalValue, Does.Contain("\U0001F600"));
    }

    [Test]
    public void ToString_DoesNotExposeTheFiscalIdentifier()
    {
        var identity = FiscalIdentity.Create(FiscalDocumentType.NFe, SyntheticAccessKey);

        Assert.That(identity.ToString(), Does.Not.Contain(SyntheticAccessKey));
    }
}
