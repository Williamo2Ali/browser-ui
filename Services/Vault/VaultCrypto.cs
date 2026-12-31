using System.Security.Cryptography;
using System.Text;

namespace BrowserUI.Services.Vault;

// AES-256-GCM + PBKDF2-HMAC-SHA256 key wrapping (reference §3.4).
// The password never encrypts the database directly; it wraps the random
// master key, so changing the password only re-wraps 32 bytes.
public sealed class VaultPasswordException(string message) : Exception(message)
{
}

public static class VaultCrypto
{
    // PBKDF2-HMAC-SHA256; the password is encoded as UTF-8 explicitly.
    public static byte[] DeriveKey(string password, ReadOnlySpan<byte> salt)
    {
        byte[] pw = Encoding.UTF8.GetBytes(password);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(
                pw, salt, VaultConstants.Pbkdf2Rounds, HashAlgorithmName.SHA256, VaultConstants.MasterKeySize);
        }
        finally { CryptographicOperations.ZeroMemory(pw); }
    }

    // Encrypt and append the tag at the end: stored blob = ct || tag(16).
    public static byte[] Seal(byte[] key, byte[] nonce, byte[] aad, ReadOnlySpan<byte> plain)
    {
        byte[] ct = new byte[plain.Length];
        byte[] tag = new byte[VaultConstants.TagSize];
        using (var aes = new AesGcm(key, VaultConstants.TagSize))
            aes.Encrypt(nonce, plain, ct, tag, aad);
        byte[] blob = new byte[ct.Length + tag.Length];
        ct.CopyTo(blob, 0);
        tag.CopyTo(blob, ct.Length);
        return blob;
    }

    // Decrypt: any wrong key/tag/tampering throws CryptographicException here.
    public static byte[] OpenCt(byte[] key, byte[] nonce, byte[] aad, ReadOnlySpan<byte> blob)
    {
        if (blob.Length < VaultConstants.TagSize)
            throw new InvalidDataException("Vault blob too short / corrupt.");
        var ct = blob[..^VaultConstants.TagSize];
        var tag = blob[^VaultConstants.TagSize..];
        byte[] plain = new byte[ct.Length];
        using (var aes = new AesGcm(key, VaultConstants.TagSize))
            aes.Decrypt(nonce, ct, tag, plain, aad);
        return plain;
    }

    // Wrap the master key. password null/empty => plain storage with the
    // Plain flag: the salt/nonce are still generated and stored unused.
    public static (uint Flags, byte[] Salt, byte[] WrapNonce, byte[] Wrapped) WrapKey(
        byte[] master, string? password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(VaultConstants.SaltSize);
        byte[] nonce = RandomNumberGenerator.GetBytes(VaultConstants.NonceSize);
        byte[] wrapped = new byte[48]; // 32-byte master key + 16-byte tag
        if (!string.IsNullOrEmpty(password))
        {
            if (password.Length < VaultConstants.MinPasswordLength)
                throw new ArgumentException("Password too short (minimum 4 characters).");
            byte[] wk = DeriveKey(password, salt);
            try
            {
                byte[] ct = Seal(wk, nonce, VaultConstants.WrapAad, master);
                ct.CopyTo(wrapped, 0);
            }
            finally { CryptographicOperations.ZeroMemory(wk); }
            return (0, salt, nonce, wrapped);
        }
        master.CopyTo(wrapped, 0);
        return (VaultConstants.FlagKeyPlain, salt, nonce, wrapped);
    }

    public static byte[] UnwrapKey(Superblock sb, string? password)
    {
        if ((sb.Flags & VaultConstants.FlagKeyPlain) != 0)
        {
            byte[] k = new byte[32];
            sb.Wrapped.AsSpan(0, 32).CopyTo(k);
            return k;
        }
        if (string.IsNullOrEmpty(password))
            throw new VaultPasswordException("Enter the account data password.");
        byte[] wk = DeriveKey(password, sb.Salt);
        try
        {
            byte[] plain = OpenCt(wk, sb.WrapNonce, VaultConstants.WrapAad, sb.Wrapped);
            if (plain.Length != 32) throw new InvalidDataException("Master key is corrupt.");
            return plain;
        }
        catch (CryptographicException)
        {
            // A wrong password fails the GCM tag check; there is no stored
            // verifier value — successful unwrapping is the proof.
            throw new VaultPasswordException("Incorrect account data password.");
        }
        finally { CryptographicOperations.ZeroMemory(wk); }
    }
}
