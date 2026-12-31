using System.Text;

namespace BrowserUI.Services.Vault;

// File-format and crypto constants for the single-file encrypted SQLite
// vault (reference §3.1). Values must never change for existing files:
// Pbkdf2Rounds is stored in the superblock and checked for equality on read.
public static class VaultConstants
{
    public const string Magic = "DCR1";                  // file fingerprint, 4 bytes
    public const uint FormatVersion = 1;
    public const int SuperblockSize = 4096;
    public const long DataStart = 2L * SuperblockSize;   // 8192
    public const int Pbkdf2Rounds = 120_000;             // PBKDF2-HMAC-SHA256
    public const int SaltSize = 16;
    public const int NonceSize = 12;                     // 96-bit for AES-GCM
    public const int TagSize = 16;                       // GCM authentication tag
    public const int MasterKeySize = 32;                 // AES-256
    public const uint FlagKeyPlain = 1;                  // "no lock" bit in flags
    public const int MinPasswordLength = 4;              // if a password is set at all

    public static readonly byte[] WrapAad = Encoding.UTF8.GetBytes("DCR1-wrap");
    public static readonly byte[] DbAad = Encoding.UTF8.GetBytes("DCR1-db");
    public static readonly byte[] IdxAad = Encoding.UTF8.GetBytes("DCR1-idx");
}
