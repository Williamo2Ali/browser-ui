using System.Security.Cryptography;
using System.Text;
using BrowserUI.Services;
using Xunit;

// WKeepass unit tests (storage/crypto layer only, no UI): RFC 6238/4226
// TOTP vectors, Base32/otpauth parsing, password generation rules, host
// normalization, DEK wrap + field encryption, and the encrypted export
// envelope. Run with: dotnet test tests/VaultAcceptanceTests
public sealed class WKeepassTests
{
    private static readonly byte[] RfcSecretAscii = Encoding.ASCII.GetBytes("12345678901234567890");
    private static readonly byte[] RfcSecretSha256 = Encoding.ASCII.GetBytes("12345678901234567890123456789012");
    private static readonly byte[] RfcSecretSha512 = Encoding.ASCII.GetBytes("1234567890123456789012345678901234567890123456789012345678901234");

    [Theory]
    // RFC 6238 Appendix B, 8-digit codes.
    [InlineData("SHA1", 59, "94287082")]
    [InlineData("SHA1", 1111111109, "07081804")]
    [InlineData("SHA256", 59, "46119246")]
    [InlineData("SHA256", 1111111109, "68084774")]
    [InlineData("SHA512", 59, "90693936")]
    [InlineData("SHA512", 1111111109, "25091201")]
    public void TotpRfc6238EightDigit(string hash, long unixSeconds, string expected)
    {
        byte[] secret = hash switch
        {
            "SHA1" => RfcSecretAscii,
            "SHA256" => RfcSecretSha256,
            _ => RfcSecretSha512,
        };
        Assert.Equal(expected, TotpGenerator.GetCode(secret, 8, 30, hash, unixSeconds));
    }

    [Theory]
    // RFC 4226 Appendix D, 6-digit truncations of the same counters.
    [InlineData(0, "755224")]
    [InlineData(59, "287082")]
    [InlineData(1111111109, "081804")]
    public void TotpRfc4226SixDigit(long unixSeconds, string expected)
    {
        Assert.Equal(expected, TotpGenerator.GetCode(RfcSecretAscii, 6, 30, "SHA1", unixSeconds));
    }

    [Fact]
    public void TotpSecondsRemaining()
    {
        Assert.Equal(30, TotpGenerator.SecondsRemaining(30, 60));
        Assert.Equal(1, TotpGenerator.SecondsRemaining(30, 89));
        Assert.Equal(15, TotpGenerator.SecondsRemaining(30, 75));
    }

    [Theory]
    [InlineData("MY======", "f")]
    [InlineData("MZXQ====", "fo")]
    [InlineData("MZXW6===", "foo")]
    [InlineData("mzxw6", "foo")] // lower-case, padding-free tolerated
    public void Base32DecodeKnownVectors(string encoded, string expected)
    {
        Assert.Equal(Encoding.ASCII.GetBytes(expected), TotpGenerator.DecodeBase32(encoded));
    }

    [Fact]
    public void Base32DecodeRejectsInvalid()
    {
        Assert.Throws<FormatException>(() => TotpGenerator.DecodeBase32("not-base32!"));
        Assert.Throws<FormatException>(() => TotpGenerator.DecodeBase32(""));
    }

    [Fact]
    public void TotpParseOtpauthUri()
    {
        var cfg = TotpGenerator.Parse(
            "otpauth://totp/Example:user?secret=JBSWY3DPEHPK3PXP&algorithm=SHA256&digits=8&period=60");
        Assert.Equal(8, cfg.Digits);
        Assert.Equal(60, cfg.Period);
        Assert.Equal("SHA256", cfg.Hash);
        Assert.Equal(TotpGenerator.DecodeBase32("JBSWY3DPEHPK3PXP"), cfg.Secret);
    }

    [Fact]
    public void TotpParsePlainSecretDefaults()
    {
        var cfg = TotpGenerator.Parse("JBSWY3DPEHPK3PXP");
        Assert.Equal(6, cfg.Digits);
        Assert.Equal(30, cfg.Period);
        Assert.Equal("SHA1", cfg.Hash);
    }

    [Fact]
    public void TotpParseRejectsBadParams()
    {
        Assert.Throws<FormatException>(() => TotpGenerator.Parse("otpauth://totp/x?secret=JBSWY3DPEHPK3PXP&digits=7"));
        Assert.Throws<FormatException>(() => TotpGenerator.Parse("otpauth://hotp/x?secret=JBSWY3DPEHPK3PXP"));
    }

    [Theory]
    [InlineData("meta.ai", "meta.ai")]
    [InlineData("https://www.Example.COM/some/path?q=1", "example.com")]
    [InlineData("http://sub.example.co.uk", "sub.example.co.uk")]
    [InlineData("  https://example.com  ", "example.com")]
    [InlineData("", "")]
    [InlineData("://bad", "")]
    public void NormalizeHostCases(string input, string expected)
    {
        Assert.Equal(expected, WKeepassCrypto.NormalizeHost(input));
    }

    [Fact]
    public void PasswordGeneratorCoversEveryEnabledSet()
    {
        for (int i = 0; i < 25; i++)
        {
            string p = PasswordGenerator.Generate(20);
            Assert.Equal(20, p.Length);
            Assert.Contains(p, c => char.IsLower(c));
            Assert.Contains(p, c => char.IsUpper(c));
            Assert.Contains(p, c => char.IsDigit(c));
            Assert.Contains(p, c => !char.IsLetterOrDigit(c));
        }
    }

    [Fact]
    public void PasswordGeneratorAvoidsAmbiguousAndBounds()
    {
        string p = PasswordGenerator.Generate(24, avoidAmbiguous: true);
        Assert.Equal(24, p.Length);
        Assert.DoesNotContain(p, c => "0O1lI".Contains(c));
        Assert.Throws<ArgumentOutOfRangeException>(() => PasswordGenerator.Generate(11));
        Assert.Throws<ArgumentOutOfRangeException>(() => PasswordGenerator.Generate(33));
    }

    [Fact]
    public void DekWrapRoundtripAndWrongPasswordThrows()
    {
        var dek = RandomNumberGenerator.GetBytes(WKeepassCrypto.KeySize);
        var salt = RandomNumberGenerator.GetBytes(WKeepassCrypto.SaltSize);
        string wrapped = WKeepassCrypto.WrapDek(dek, "correct master password", salt, 10_000);
        Assert.Equal(dek, WKeepassCrypto.UnwrapDek(wrapped, "correct master password", salt, 10_000));
        Assert.ThrowsAny<CryptographicException>(
            () => WKeepassCrypto.UnwrapDek(wrapped, "wrong master password", salt, 10_000));
    }

    [Fact]
    public void FieldEncryptionRoundtripsAndBindsToFieldName()
    {
        var dek = RandomNumberGenerator.GetBytes(WKeepassCrypto.KeySize);
        string enc = WKeepassCrypto.EncryptField(dek, "entry-1", "password", "s3cret!");
        Assert.Equal("s3cret!", WKeepassCrypto.DecryptField(dek, "entry-1", "password", enc));
        // AAD binds ciphertext to its entry+field: moving it must fail.
        Assert.ThrowsAny<CryptographicException>(
            () => WKeepassCrypto.DecryptField(dek, "entry-1", "username", enc));
        Assert.ThrowsAny<CryptographicException>(
            () => WKeepassCrypto.DecryptField(dek, "entry-2", "password", enc));
        Assert.Equal("", WKeepassCrypto.EncryptField(dek, "entry-1", "notes", ""));
        Assert.Equal("", WKeepassCrypto.DecryptField(dek, "entry-1", "notes", ""));
    }

    [Fact]
    public void ExportEnvelopeRoundtripsAndRejectsWrongPassword()
    {
        const string payload = "{\"entries\":[{\"Title\":\"x\"}],\"neverAsk\":[\"example.com\"]}";
        string envelope = WKeepassCrypto.EncryptExport(payload, "export password 123");
        Assert.Contains("WKPS1", envelope);
        Assert.Equal(payload, WKeepassCrypto.DecryptExport(envelope, "export password 123"));
        Assert.ThrowsAny<CryptographicException>(() => WKeepassCrypto.DecryptExport(envelope, "nope-nope-nope"));
    }
}
