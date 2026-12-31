using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace BrowserUI.Services;

public record TotpConfig(byte[] Secret, int Digits = 6, int Period = 30, string Hash = "SHA1");

public static class TotpGenerator
{
    public static string GetCode(byte[] secret, int digits, int period, string hash, long unixSeconds)
    {
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, unixSeconds / period);
        byte[] h = hash.ToUpperInvariant() switch
        {
            "SHA1" => HMACSHA1.HashData(secret, counter),
            "SHA256" => HMACSHA256.HashData(secret, counter),
            "SHA512" => HMACSHA512.HashData(secret, counter),
            _ => throw new ArgumentException("Unsupported hash")
        };
        int o = h[^1] & 0x0F;
        int value = BinaryPrimitives.ReadInt32BigEndian(h.AsSpan(o, 4)) & 0x7FFFFFFF;
        int mod = digits == 8 ? 100_000_000 : 1_000_000;
        return (value % mod).ToString().PadLeft(digits, '0');
    }

    public static int SecondsRemaining(int period, long unixSeconds) =>
        period - (int)(unixSeconds % period);

    public static byte[] DecodeBase32(string text)
    {
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (char raw in text.ToUpperInvariant())
        {
            if (raw is ' ' or '-' or '=') continue;
            int v = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567".IndexOf(raw);
            if (v < 0) throw new FormatException("Invalid Base32");
            buffer = ((buffer << 5) | v) & 0xFFFF;
            bits += 5;
            if (bits >= 8) { bits -= 8; bytes.Add((byte)(buffer >> bits)); }
        }
        if (bytes.Count == 0) throw new FormatException("Empty secret");
        return bytes.ToArray();
    }

    // Accepts a plain Base32 secret or a full otpauth://totp/ URI.
    public static TotpConfig Parse(string input)
    {
        input = input.Trim();
        if (!input.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
            return new(DecodeBase32(input));

        var uri = new Uri(input);
        if (!uri.Host.Equals("totp", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Only TOTP is supported");

        var q = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in uri.Query.TrimStart('?').Split('&'))
        {
            var kv = part.Split('=', 2);
            if (kv.Length == 2) q[kv[0]] = Uri.UnescapeDataString(kv[1]);
        }
        int digits = q.TryGetValue("digits", out var d) ? int.Parse(d) : 6;
        int period = q.TryGetValue("period", out var p) ? int.Parse(p) : 30;
        string hash = q.TryGetValue("algorithm", out var a) ? a.ToUpperInvariant() : "SHA1";
        if (digits is not (6 or 8) || period <= 0 || hash is not ("SHA1" or "SHA256" or "SHA512"))
            throw new FormatException("Invalid TOTP parameters");
        return new(DecodeBase32(q.GetValueOrDefault("secret", "")), digits, period, hash);
    }
}
