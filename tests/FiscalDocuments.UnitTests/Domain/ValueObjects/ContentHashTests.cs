using FiscalDocuments.Domain.ValueObjects;

namespace FiscalDocuments.UnitTests.Domain.ValueObjects;

[TestFixture]
public sealed class ContentHashTests
{
    private const string LowercaseHash = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";

    [Test]
    public void Create_ValidUppercaseSha256_NormalizesToLowercase()
    {
        var hash = ContentHash.Create(LowercaseHash.ToUpperInvariant());

        Assert.That(hash.HexValue, Is.EqualTo(LowercaseHash));
    }

    [Test]
    public void Create_EquivalentHexValues_HaveValueEquality()
    {
        var lowercase = ContentHash.Create(LowercaseHash);
        var uppercase = ContentHash.Create(LowercaseHash.ToUpperInvariant());

        Assert.That(lowercase, Is.EqualTo(uppercase));
        Assert.That(lowercase.GetHashCode(), Is.EqualTo(uppercase.GetHashCode()));
    }

    [TestCase("")]
    [TestCase("abcdef")]
    [TestCase("abcdef0123456789abcdef0123456789abcdef0123456789abcdef012345678g")]
    [TestCase("abcdef0123456789abcdef0123456789abcdef0123456789abcdef012345678é")]
    public void Create_InvalidValue_ThrowsArgumentException(string? value)
    {
        Assert.Throws<ArgumentException>(() => ContentHash.Create(value));
    }

    [Test]
    public void Create_NullValue_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => ContentHash.Create(null));
    }

    [Test]
    public void ToString_DoesNotExposeTheHashValue()
    {
        var hash = ContentHash.Create(LowercaseHash);

        Assert.That(hash.ToString(), Does.Not.Contain(LowercaseHash));
    }
}
