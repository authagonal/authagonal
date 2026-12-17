using System.Buffers.Binary;
using System.Security.Cryptography;
using Authagonal.Server.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace Authagonal.Tests;

public class PasswordHasherTests
{
    private readonly PasswordHasher _hasher = new();

    [Fact]
    public void HashPassword_ProducesPbkdf2PrefixedHash()
    {
        var hash = _hasher.HashPassword("Test1234!");
        // v2 records the iteration count in the hash. v1 did not, so verification re-derived at
        // whatever Auth:Pbkdf2Iterations currently said and the setting could never be changed.
        Assert.StartsWith("PBKDF2v2$", hash);
    }

    [Fact]
    public void HashPassword_ProducesDifferentHashesForSamePassword()
    {
        var hash1 = _hasher.HashPassword("Test1234!");
        var hash2 = _hasher.HashPassword("Test1234!");
        Assert.NotEqual(hash1, hash2); // Different salts
    }

    [Fact]
    public void VerifyPassword_SucceedsForCorrectPassword()
    {
        var hash = _hasher.HashPassword("MyP@ssw0rd");
        var result = _hasher.VerifyPassword("MyP@ssw0rd", hash);
        Assert.Equal(PasswordVerifyResult.Success, result);
    }

    [Fact]
    public void VerifyPassword_FailsForWrongPassword()
    {
        var hash = _hasher.HashPassword("MyP@ssw0rd");
        var result = _hasher.VerifyPassword("WrongPassword!", hash);
        Assert.Equal(PasswordVerifyResult.Failed, result);
    }

    [Fact]
    public void VerifyPassword_FailsForMalformedHash()
    {
        var result = _hasher.VerifyPassword("password", "PBKDF2v1$notbase64!!!");
        Assert.Equal(PasswordVerifyResult.Failed, result);
    }

    [Fact]
    public void VerifyPassword_FailsForTruncatedHash()
    {
        var result = _hasher.VerifyPassword("password", "PBKDF2v1$" + Convert.ToBase64String(new byte[10]));
        Assert.Equal(PasswordVerifyResult.Failed, result);
    }

    [Fact]
    public void VerifyPassword_FailsForUnknownPrefix()
    {
        var result = _hasher.VerifyPassword("password", "UNKNOWN$" + Convert.ToBase64String(new byte[49]));
        Assert.Equal(PasswordVerifyResult.Failed, result);
    }

    [Fact]
    public void VerifyPassword_BcryptHash_ReturnsRehashNeeded()
    {
        // Pre-computed BCrypt hash for "password123"
        var bcryptHash = BCrypt.Net.BCrypt.HashPassword("password123");
        var result = _hasher.VerifyPassword("password123", bcryptHash);
        Assert.Equal(PasswordVerifyResult.SuccessRehashNeeded, result);
    }

    [Fact]
    public void VerifyPassword_BcryptHash_FailsForWrongPassword()
    {
        var bcryptHash = BCrypt.Net.BCrypt.HashPassword("password123");
        var result = _hasher.VerifyPassword("wrongpassword", bcryptHash);
        Assert.Equal(PasswordVerifyResult.Failed, result);
    }

    [Fact]
    public void HashPassword_ThrowsForNull()
    {
        Assert.Throws<ArgumentNullException>(() => _hasher.HashPassword(null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void HashPassword_ThrowsForEmptyOrWhitespace(string password)
    {
        Assert.Throws<ArgumentException>(() => _hasher.HashPassword(password));
    }

    [Fact]
    public void VerifyPassword_ThrowsForNull()
    {
        Assert.Throws<ArgumentNullException>(() => _hasher.VerifyPassword(null!, "hash"));
        Assert.Throws<ArgumentNullException>(() => _hasher.VerifyPassword("pass", null!));
    }

    [Fact]
    public void VerifyPassword_ThrowsForEmpty()
    {
        Assert.Throws<ArgumentException>(() => _hasher.VerifyPassword("", "hash"));
    }

    // -----------------------------------------------------------------------
    // ASP.NET Identity V3 hash compatibility (used by bullclip-backend)
    // -----------------------------------------------------------------------

    [Fact]
    public void VerifyPassword_AspNetIdentityV3_Sha256_ReturnsRehashNeeded()
    {
        var hash = CreateAspNetIdentityV3Hash("Test1234!", prf: 1, iterations: 100_000);
        var result = _hasher.VerifyPassword("Test1234!", hash);
        Assert.Equal(PasswordVerifyResult.SuccessRehashNeeded, result);
    }

    [Fact]
    public void VerifyPassword_AspNetIdentityV3_Sha512_ReturnsRehashNeeded()
    {
        // Microsoft's KeyDerivationPrf numbering: HMACSHA1 = 0, HMACSHA256 = 1, HMACSHA512 = 2.
        var hash = CreateAspNetIdentityV3Hash("Test1234!", prf: 2, iterations: 100_000);
        var result = _hasher.VerifyPassword("Test1234!", hash);
        Assert.Equal(PasswordVerifyResult.SuccessRehashNeeded, result);
    }

    [Fact]
    public void VerifyPassword_AspNetIdentityV3_WrongPassword_Fails()
    {
        var hash = CreateAspNetIdentityV3Hash("Test1234!", prf: 1, iterations: 100_000);
        var result = _hasher.VerifyPassword("WrongPassword!", hash);
        Assert.Equal(PasswordVerifyResult.Failed, result);
    }

    [Fact]
    public void VerifyPassword_AspNetIdentityV3_10kIterations_Works()
    {
        // .NET 6 default: 100k, .NET 8 default: 600k — test lower iteration count too
        var hash = CreateAspNetIdentityV3Hash("password123", prf: 1, iterations: 10_000);
        var result = _hasher.VerifyPassword("password123", hash);
        Assert.Equal(PasswordVerifyResult.SuccessRehashNeeded, result);
    }

    private static string BuildV3BlobWithRawPrf(string password, uint prf, HashAlgorithmName derivedWith)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var subkey = Rfc2898DeriveBytes.Pbkdf2(password, salt, 1_000, derivedWith, 32);
        var blob = new byte[13 + salt.Length + subkey.Length];
        blob[0] = 0x01;
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(1), prf);
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(5), 1_000);
        BinaryPrimitives.WriteUInt32BigEndian(blob.AsSpan(9), (uint)salt.Length);
        salt.CopyTo(blob.AsSpan(13));
        subkey.CopyTo(blob.AsSpan(13 + salt.Length));
        return Convert.ToBase64String(blob);
    }

    [Fact]
    public void VerifyPassword_AspNetIdentityV3_LegacyPrf3Alias_VerifiesAsSha512()
    {
        // PRF 3 is not a Microsoft KeyDerivationPrf value, but v0.1.5 through v0.32.0 accepted it as
        // HMAC-SHA512, so it stays accepted as a backward-compatible alias.
        var hash = BuildV3BlobWithRawPrf("Test1234!", prf: 3, HashAlgorithmName.SHA512);
        Assert.Equal(PasswordVerifyResult.SuccessRehashNeeded, _hasher.VerifyPassword("Test1234!", hash));
        Assert.Equal(PasswordVerifyResult.Failed, _hasher.VerifyPassword("WrongPassword!", hash));
    }

    [Fact]
    public void VerifyPassword_AspNetIdentityV3_Prf4_Fails()
    {
        var hash = BuildV3BlobWithRawPrf("Test1234!", prf: 4, HashAlgorithmName.SHA512);
        Assert.Equal(PasswordVerifyResult.Failed, _hasher.VerifyPassword("Test1234!", hash));
    }

    [Fact]
    public void VerifyPassword_AspNetIdentityV3_FromMicrosoftHasherWithDefaultOptions_Verifies()
    {
        // Microsoft's own PasswordHasher<T> with default options: marker 0x01, KeyDerivationPrf 2
        // (HMAC-SHA512 — not SHA-384), 100000 iterations (the default per
        // dotnet/aspnetcore PasswordHasher.cs:30). Generated at test time so nothing here is hand-assumed.
        var msHasher = new Microsoft.AspNetCore.Identity.PasswordHasher<object>();
        var hash = msHasher.HashPassword(new object(), "Test1234!");

        Assert.Equal(0x01, Convert.FromBase64String(hash)[0]);
        Assert.Equal(PasswordVerifyResult.SuccessRehashNeeded, _hasher.VerifyPassword("Test1234!", hash));
        Assert.Equal(PasswordVerifyResult.Failed, _hasher.VerifyPassword("WrongPassword!", hash));
    }

    // -----------------------------------------------------------------------
    // ASP.NET Identity V2 hash compatibility (marker 0x00, PBKDF2-HMAC-SHA1, 1000 iterations)
    // -----------------------------------------------------------------------

    private static string MicrosoftV2Hash(string password)
    {
        var msHasher = new Microsoft.AspNetCore.Identity.PasswordHasher<object>(
            Options.Create(new PasswordHasherOptions { CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2 }));
        return msHasher.HashPassword(new object(), password);
    }

    [Fact]
    public void VerifyPassword_AspNetIdentityV2_FromMicrosoftHasher_ReturnsRehashNeeded()
    {
        var hash = MicrosoftV2Hash("Test1234!");

        var blob = Convert.FromBase64String(hash);
        Assert.Equal(0x00, blob[0]);
        Assert.Equal(49, blob.Length);

        Assert.Equal(PasswordVerifyResult.SuccessRehashNeeded, _hasher.VerifyPassword("Test1234!", hash));
    }

    [Fact]
    public void VerifyPassword_AspNetIdentityV2_WrongPassword_Fails()
    {
        var hash = MicrosoftV2Hash("Test1234!");
        Assert.Equal(PasswordVerifyResult.Failed, _hasher.VerifyPassword("WrongPassword!", hash));
    }

    [Fact]
    public void VerifyPassword_AspNetIdentityV2_AlteredSubkey_Fails()
    {
        var blob = Convert.FromBase64String(MicrosoftV2Hash("Test1234!"));
        Assert.Equal(49, blob.Length);
        blob[^1] ^= 0xFF; // flip the last subkey byte
        Assert.Equal(PasswordVerifyResult.Failed, _hasher.VerifyPassword("Test1234!", Convert.ToBase64String(blob)));
    }

    [Fact]
    public void VerifyPassword_AspNetIdentityV2_WrongLength_Fails()
    {
        // A V2 blob must be exactly 1 + 16 + 32 bytes; a longer one is not a V2 hash.
        var blob = Convert.FromBase64String(MicrosoftV2Hash("Test1234!")).Concat(new byte[] { 0x00 }).ToArray();
        Assert.Equal(50, blob.Length);
        Assert.Equal(PasswordVerifyResult.Failed, _hasher.VerifyPassword("Test1234!", Convert.ToBase64String(blob)));
    }

    /// <summary>
    /// Builds an ASP.NET Identity V3 hash blob.
    /// Format: marker(1) + prf(4 BE) + iterCount(4 BE) + saltLen(4 BE) + salt + subkey(32)
    /// </summary>
    private static string CreateAspNetIdentityV3Hash(string password, uint prf, int iterations)
    {
        var algorithm = prf switch
        {
            0 => HashAlgorithmName.SHA1,
            1 => HashAlgorithmName.SHA256,
            2 => HashAlgorithmName.SHA512,
            _ => throw new ArgumentOutOfRangeException(nameof(prf))
        };

        const int saltLength = 16;
        const int subkeyLength = 32;
        var salt = RandomNumberGenerator.GetBytes(saltLength);
        var subkey = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, algorithm, subkeyLength);

        var output = new byte[13 + saltLength + subkeyLength];
        output[0] = 0x01; // V3 marker
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(1), prf);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(5), (uint)iterations);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(9), saltLength);
        salt.CopyTo(output.AsSpan(13));
        subkey.CopyTo(output.AsSpan(13 + saltLength));

        return Convert.ToBase64String(output);
    }
}
