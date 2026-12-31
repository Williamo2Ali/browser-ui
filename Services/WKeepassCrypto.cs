using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BrowserUI.Services;

public static class WKeepassCrypto
{
    public const int Iterations = 310_000, SaltSize = 16, KeySize = 32;
    const int NonceSize = 12, TagSize = 16;
    static readonly byte[] WrapAad = Encoding.UTF8.GetBytes("WKeepass-v1-wrap");
    static readonly byte[] ExportAad = Encoding.UTF8.GetBytes("WKPS1-export");

    // Bare hosts ("meta.ai") are accepted as https URLs; the result is the
    // lower-cased host without a leading "www.", or "" when unparsable.
    public static string NormalizeHost(string? url)
    {
        url = (url ?? "").Trim();
        if (url.Length == 0) return "";
        if (!url.Contains("://")) url = "https://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u is null) return "";
        string h = u.Host.ToLowerInvariant();
        return h.StartsWith("www.") ? h[4..] : h;
    }

    public static byte[] DeriveWrappingKey(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, KeySize);

    public static string Seal(byte[] key, byte[] plain, byte[] aad)
    {
        var output = new byte[NonceSize + plain.Length + TagSize];
        var nonce = output.AsSpan(0, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var gcm = new AesGcm(key, TagSize);
        gcm.Encrypt(nonce, plain, output.AsSpan(NonceSize, plain.Length),
            output.AsSpan(NonceSize + plain.Length), aad);
        return Convert.ToBase64String(output);
    }

    public static byte[] Open(byte[] key, string data, byte[] aad)
    {
        var input = Convert.FromBase64String(data);
        if (input.Length < NonceSize + TagSize) throw new CryptographicException("Invalid data");
        var plain = new byte[input.Length - NonceSize - TagSize];
        using var gcm = new AesGcm(key, TagSize);
        gcm.Decrypt(input.AsSpan(0, NonceSize), input.AsSpan(NonceSize, plain.Length),
            input.AsSpan(NonceSize + plain.Length), plain, aad);
        return plain;
    }

    public static string WrapDek(byte[] dek, string password, byte[] salt, int iterations)
    {
        var kek = DeriveWrappingKey(password, salt, iterations);
        try { return Seal(kek, dek, WrapAad); }
        finally { CryptographicOperations.ZeroMemory(kek); }
    }

    // Throws CryptographicException on a wrong password or tampered data.
    public static byte[] UnwrapDek(string wrapped, string password, byte[] salt, int iterations)
    {
        var kek = DeriveWrappingKey(password, salt, iterations);
        try { return Open(kek, wrapped, WrapAad); }
        finally { CryptographicOperations.ZeroMemory(kek); }
    }

    static byte[] FieldAad(string entryId, string field) =>
        Encoding.UTF8.GetBytes($"WKeepass-v1:{entryId}:{field}");

    public static string EncryptField(byte[] dek, string entryId, string field, string plain) =>
        plain.Length == 0 ? "" : Seal(dek, Encoding.UTF8.GetBytes(plain), FieldAad(entryId, field));

    public static string DecryptField(byte[] dek, string entryId, string field, string data) =>
        data.Length == 0 ? "" : Encoding.UTF8.GetString(Open(dek, data, FieldAad(entryId, field)));

    // Encrypted exchange envelope for ".wkeepass" export files (the only
    // supported export format): JSON with the KDF salt/iterations and the
    // nonce + ciphertext (ciphertext||tag) of the UTF-8 payload, sealed
    // with a key derived from the export password. Wrong passwords and
    // tampering surface as CryptographicException from the GCM open.
    public static string EncryptExport(string payloadJson, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var kek = DeriveWrappingKey(password, salt, Iterations);
        try
        {
            var nonce = new byte[NonceSize];
            RandomNumberGenerator.Fill(nonce);
            var plain = Encoding.UTF8.GetBytes(payloadJson);
            var cipher = new byte[plain.Length];
            var tag = new byte[TagSize];
            using var gcm = new AesGcm(kek, TagSize);
            gcm.Encrypt(nonce, plain, cipher, tag, ExportAad);
            var combined = new byte[cipher.Length + tag.Length];
            cipher.CopyTo(combined, 0);
            tag.CopyTo(combined, cipher.Length);
            return JsonSerializer.Serialize(new
            {
                magic = "WKPS1",
                version = 1,
                kdfSaltB64 = Convert.ToBase64String(salt),
                kdfIterations = Iterations,
                nonceB64 = Convert.ToBase64String(nonce),
                ciphertextB64 = Convert.ToBase64String(combined),
            });
        }
        finally { CryptographicOperations.ZeroMemory(kek); }
    }

    public static string DecryptExport(string envelopeJson, string password)
    {
        using var doc = JsonDocument.Parse(envelopeJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || root.GetProperty("magic").GetString() != "WKPS1"
            || root.GetProperty("version").GetInt32() != 1)
            throw new CryptographicException("Not a WKPS1 export file");
        var salt = Convert.FromBase64String(root.GetProperty("kdfSaltB64").GetString() ?? "");
        int iterations = root.GetProperty("kdfIterations").GetInt32();
        var nonce = Convert.FromBase64String(root.GetProperty("nonceB64").GetString() ?? "");
        var combined = Convert.FromBase64String(root.GetProperty("ciphertextB64").GetString() ?? "");
        if (combined.Length < TagSize) throw new CryptographicException("Invalid data");
        var kek = DeriveWrappingKey(password, salt, iterations);
        try
        {
            var plain = new byte[combined.Length - TagSize];
            using var gcm = new AesGcm(kek, TagSize);
            gcm.Decrypt(nonce, combined.AsSpan(0, plain.Length),
                combined.AsSpan(plain.Length), plain, ExportAad);
            return Encoding.UTF8.GetString(plain);
        }
        finally { CryptographicOperations.ZeroMemory(kek); }
    }
}
