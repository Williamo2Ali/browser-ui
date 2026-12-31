using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BrowserUI.Services.Vault;

// Public header stored unencrypted in the superblock (reference §4.2):
// display data only, never secrets — it is readable (and forgeable) without
// the password; the SHA-256 in the superblock only detects torn writes.
public sealed class VaultHeader
{
    public uint V { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public long RecordCount { get; set; }
    public long UpdatedAtUnix { get; set; }
}

public sealed class DbExtent
{
    public ulong Off { get; set; }
    public ulong Len { get; set; } // stored length = SQLite bytes + 16 (GCM tag)
    public byte[] Nonce { get; set; } = Array.Empty<byte>();
}

// Encrypted index: points at the (single) database blob. No media/files here.
public sealed class VaultIndex
{
    public DbExtent? Db { get; set; }
}

// 4096-byte little-endian superblock (reference §4.1). Two slots alternate;
// a commit always writes the older slot, so a torn write keeps the other copy.
public sealed class Superblock
{
    public ulong Generation;
    public uint Flags;
    public byte[] Salt = new byte[VaultConstants.SaltSize];
    public byte[] WrapNonce = new byte[VaultConstants.NonceSize];
    public byte[] Wrapped = new byte[48];
    public ulong IndexOff;
    public uint IndexLen;
    public byte[] IndexNonce = new byte[VaultConstants.NonceSize];
    public VaultHeader Header = new();

    public byte[] Encode()
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(Header,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        const int jsonMax = VaultConstants.SuperblockSize - 128 - 32;
        if (json.Length > jsonMax)
            throw new InvalidDataException("Header too large for superblock.");
        byte[] b = new byte[VaultConstants.SuperblockSize];
        Encoding.ASCII.GetBytes(VaultConstants.Magic).CopyTo(b.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), VaultConstants.FormatVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8), Generation);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(16), Flags);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(20), (uint)VaultConstants.Pbkdf2Rounds);
        Salt.CopyTo(b.AsSpan(24));
        WrapNonce.CopyTo(b.AsSpan(40));
        Wrapped.CopyTo(b.AsSpan(52));
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(100), IndexOff);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(108), IndexLen);
        IndexNonce.CopyTo(b.AsSpan(112));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(124), (uint)json.Length);
        json.CopyTo(b.AsSpan(128));
        SHA256.HashData(b.AsSpan(0, VaultConstants.SuperblockSize - 32))
              .CopyTo(b.AsSpan(VaultConstants.SuperblockSize - 32));
        return b;
    }

    public static Superblock Decode(ReadOnlySpan<byte> b)
    {
        if (b.Length < VaultConstants.SuperblockSize ||
            !b[..4].SequenceEqual(Encoding.ASCII.GetBytes(VaultConstants.Magic)))
            throw new InvalidDataException("Invalid vault fingerprint.");
        var expect = SHA256.HashData(b[..(VaultConstants.SuperblockSize - 32)]);
        if (!expect.AsSpan().SequenceEqual(b[(VaultConstants.SuperblockSize - 32)..]))
            throw new InvalidDataException("Vault header is corrupt (SHA).");
        uint ver = BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
        if (ver != VaultConstants.FormatVersion)
            throw new InvalidDataException("Unsupported file format version.");
        uint rounds = BinaryPrimitives.ReadUInt32LittleEndian(b[20..]);
        if (rounds != VaultConstants.Pbkdf2Rounds)
            throw new InvalidDataException("Unsupported key derivation settings.");
        int jsonLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(b[124..]);
        if (jsonLen < 0 || jsonLen > VaultConstants.SuperblockSize - 128 - 32)
            throw new InvalidDataException("Invalid header length.");
        var header = JsonSerializer.Deserialize<VaultHeader>(b.Slice(128, jsonLen),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
            ?? throw new InvalidDataException("Header is corrupt.");
        return new Superblock
        {
            Generation = BinaryPrimitives.ReadUInt64LittleEndian(b[8..]),
            Flags = BinaryPrimitives.ReadUInt32LittleEndian(b[16..]),
            Salt = b.Slice(24, 16).ToArray(),
            WrapNonce = b.Slice(40, 12).ToArray(),
            Wrapped = b.Slice(52, 48).ToArray(),
            IndexOff = BinaryPrimitives.ReadUInt64LittleEndian(b[100..]),
            IndexLen = BinaryPrimitives.ReadUInt32LittleEndian(b[108..]),
            IndexNonce = b.Slice(112, 12).ToArray(),
            Header = header,
        };
    }
}

// Owns: path + master key in memory + last superblock/index read.
// Every write goes through Commit (reference §7): a new database blob, then
// a new index blob, then the superblock flip into the older slot — each
// flushed to disk, so an interruption at any point keeps the previous
// committed state readable from the other slot.
public sealed class EncryptedSqliteVault : IDisposable
{
    private readonly string _path;
    private byte[] _masterKey; // 32 bytes — zeroed on Dispose
    private Superblock _sb;
    private VaultIndex _index;
    private bool _disposed;

    private EncryptedSqliteVault(string path, byte[] masterKey, Superblock sb, VaultIndex index)
    {
        _path = path;
        _masterKey = masterKey;
        _sb = sb;
        _index = index;
    }

    public bool Locked => (_sb.Flags & VaultConstants.FlagKeyPlain) == 0;
    public VaultHeader Header => _sb.Header;

    // Create a new file (must not exist) and commit the first database image.
    public static EncryptedSqliteVault Create(string path, VaultHeader header, string? password, byte[] dbBytes)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        byte[] master = RandomNumberGenerator.GetBytes(VaultConstants.MasterKeySize);
        var (flags, salt, wrapNonce, wrapped) = VaultCrypto.WrapKey(master, password);
        using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            fs.Write(new byte[VaultConstants.DataStart]); // both slots zeroed initially
            fs.Flush(flushToDisk: true);
        }
        var vault = new EncryptedSqliteVault(path, master, new Superblock
        {
            Generation = 0, Flags = flags, Salt = salt, WrapNonce = wrapNonce,
            Wrapped = wrapped, IndexOff = 0, IndexLen = 0,
            IndexNonce = new byte[VaultConstants.NonceSize], Header = header,
        }, new VaultIndex());
        vault.Commit(dbBytes, header); // first Generation becomes 1
        return vault;
    }

    // Open: superblock -> unwrapped master key -> encrypted index.
    // The database blob itself is read afterwards via ReadDb().
    public static EncryptedSqliteVault Open(string path, string? password)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var sb = BestSuperblock(fs);
        byte[] key = VaultCrypto.UnwrapKey(sb, password); // wrong password => VaultPasswordException
        byte[] idxCt = ReadAt(fs, sb.IndexOff, sb.IndexLen);
        byte[] idxPlain = VaultCrypto.OpenCt(key, sb.IndexNonce, VaultConstants.IdxAad, idxCt);
        var index = JsonSerializer.Deserialize<VaultIndex>(idxPlain)
            ?? throw new InvalidDataException("Vault index is corrupt.");
        return new EncryptedSqliteVault(path, key, sb, index);
    }

    public byte[] ReadDb()
    {
        var db = _index.Db ?? throw new InvalidDataException("Vault database is missing from the index.");
        using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] ct = ReadAt(fs, db.Off, db.Len);
        return VaultCrypto.OpenCt(_masterKey, db.Nonce, VaultConstants.DbAad, ct);
    }

    // Atomic commit: (optional) new database -> new index -> superblock in
    // the older slot. Live extents are never overwritten before the flip.
    public void Commit(byte[]? newDbBytes, VaultHeader header)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(EncryptedSqliteVault));

        var newIndex = new VaultIndex
        {
            Db = _index.Db is null ? null : new DbExtent { Off = _index.Db.Off, Len = _index.Db.Len, Nonce = _index.Db.Nonce },
        };

        var reserved = new List<(ulong Off, ulong Len)>();
        if (_index.Db is { } oldDb) reserved.Add((oldDb.Off, oldDb.Len));

        if (newDbBytes is not null)
        {
            byte[] nonce = RandomNumberGenerator.GetBytes(VaultConstants.NonceSize);
            byte[] ct = VaultCrypto.Seal(_masterKey, nonce, VaultConstants.DbAad, newDbBytes);
            ulong off = Alloc((ulong)ct.Length, reserved);
            WriteAt(off, ct);
            newIndex.Db = new DbExtent { Off = off, Len = (ulong)ct.Length, Nonce = nonce };
        }

        if (newIndex.Db is { } nd) reserved.Add((nd.Off, nd.Len));

        byte[] idxPlain = JsonSerializer.SerializeToUtf8Bytes(newIndex);
        byte[] idxNonce = RandomNumberGenerator.GetBytes(VaultConstants.NonceSize);
        byte[] idxCt = VaultCrypto.Seal(_masterKey, idxNonce, VaultConstants.IdxAad, idxPlain);
        ulong idxOff = Alloc((ulong)idxCt.Length, reserved);
        WriteAt(idxOff, idxCt);

        var next = new Superblock
        {
            Generation = _sb.Generation + 1,
            Flags = _sb.Flags, Salt = _sb.Salt, WrapNonce = _sb.WrapNonce, Wrapped = _sb.Wrapped,
            IndexOff = idxOff, IndexLen = (uint)idxCt.Length, IndexNonce = idxNonce,
            Header = header,
        };
        byte[] block = next.Encode();
        WriteAt((next.Generation % 2) * (ulong)VaultConstants.SuperblockSize, block); // the atomic flip
        _sb = next;
        _index = newIndex;
    }

    // Lock / change / remove password: re-wrap the master key only — instant,
    // database bytes and extents untouched. newPassword null => no lock.
    public void Rewrap(string? newPassword, VaultHeader header)
    {
        var (flags, salt, wrapNonce, wrapped) = VaultCrypto.WrapKey(_masterKey, newPassword);
        var backup = (_sb.Flags, _sb.Salt, _sb.WrapNonce, _sb.Wrapped);
        _sb.Flags = flags; _sb.Salt = salt; _sb.WrapNonce = wrapNonce; _sb.Wrapped = wrapped;
        try { Commit(null, header); }
        catch
        {
            (_sb.Flags, _sb.Salt, _sb.WrapNonce, _sb.Wrapped) = backup;
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_masterKey is not null) CryptographicOperations.ZeroMemory(_masterKey);
    }

    /* ------------------------------------------------------------ static reads */

    // Highest-generation valid superblock; a torn slot is skipped, not fatal.
    public static Superblock BestSuperblock(Stream fs)
    {
        Superblock? best = null;
        byte[] buf = new byte[VaultConstants.SuperblockSize];
        for (ulong slot = 0; slot < 2; slot++)
        {
            try
            {
                fs.Seek((long)(slot * (ulong)VaultConstants.SuperblockSize), SeekOrigin.Begin);
                fs.ReadExactly(buf);
                var sb = Superblock.Decode(buf);
                if (best is null || sb.Generation > best.Generation) best = sb;
            }
            catch { /* torn/corrupt slot: ignore it and try the other one */ }
        }
        return best ?? throw new InvalidDataException("Vault file is corrupt or invalid.");
    }

    // For account lists before any password is entered.
    public static VaultHeader ReadHeader(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return BestSuperblock(fs).Header;
    }

    public static bool IsLocked(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return (BestSuperblock(fs).Flags & VaultConstants.FlagKeyPlain) == 0;
    }

    /* ------------------------------------------------------------ file helpers */

    private static byte[] ReadAt(Stream fs, ulong off, ulong len)
    {
        if (len > int.MaxValue) throw new InvalidDataException("Vault extent too large.");
        var buf = new byte[(int)len];
        fs.Seek((long)off, SeekOrigin.Begin);
        fs.ReadExactly(buf);
        return buf;
    }

    // Write at an offset and force it to disk (fsync equivalent).
    private void WriteAt(ulong off, byte[] data)
    {
        using var fs = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.None);
        fs.Seek((long)off, SeekOrigin.Begin);
        fs.Write(data);
        fs.Flush(flushToDisk: true);
    }

    // First gap starting at/after DataStart that fits len between live
    // extents (plus extra reservations), else append at the end.
    private ulong Alloc(ulong len, List<(ulong Off, ulong Len)> extra)
    {
        var live = new List<(ulong, ulong)>();
        if (_index.Db is { } d) live.Add((d.Off, d.Len));
        if (_sb.IndexLen > 0) live.Add((_sb.IndexOff, _sb.IndexLen));
        live.AddRange(extra);
        live.Sort();
        ulong cursor = (ulong)VaultConstants.DataStart;
        foreach (var (off, l) in live)
        {
            if (off >= cursor + len) return cursor;
            cursor = Math.Max(cursor, off + l);
        }
        return cursor;
    }
}
