using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace BrowserUI.Services.Vault;

// Windows DPAPI protection (CurrentUser scope) for account vault passwords,
// so the account active at close can reopen on the next launch without a
// password prompt on this machine for this Windows user. The stored blob in
// global.db is useless copied to another machine or Windows user account;
// it is never the password itself. Optional entropy binds each blob to one
// account id, so blobs cannot be swapped between accounts.
public static class DpapiPasswordProtector
{
    private const uint CryptProtectUiForbidden = 0x01;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint CbData;
        public IntPtr PbData;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CryptProtectPromptStruct
    {
        public uint CbSize;
        public uint DwPromptFlags;
        public IntPtr HwndApp;
        public string? SzPrompt;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn, string? szDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, ref CryptProtectPromptStruct pPromptStruct,
        uint dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn, string? szDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, ref CryptProtectPromptStruct pPromptStruct,
        uint dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static byte[] Protect(string accountId, string password)
    {
        byte[] plain = Encoding.UTF8.GetBytes(password);
        byte[] entropy = EntropyFor(accountId);
        IntPtr plainPtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        try
        {
            plainPtr = AllocCopy(plain);
            entropyPtr = AllocCopy(entropy);
            var inBlob = new DataBlob { CbData = (uint)plain.Length, PbData = plainPtr };
            var entropyBlob = new DataBlob { CbData = (uint)entropy.Length, PbData = entropyPtr };
            var prompt = NewPromptStruct();
            if (!CryptProtectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero,
                    ref prompt, CryptProtectUiForbidden, out var outBlob))
            {
                throw new CryptographicException(
                    $"DPAPI protect failed ({Marshal.GetLastWin32Error()}).");
            }
            try { return CopyOut(outBlob); }
            finally { Free(outBlob.PbData); }
        }
        finally
        {
            Free(plainPtr);
            Free(entropyPtr);
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(entropy);
        }
    }

    // Null on any failure (other user/machine, wrong account entropy, tampered
    // blob): callers fall back to prompting for the password.
    public static string? Unprotect(string accountId, byte[] protectedBytes)
    {
        if (protectedBytes.Length == 0) return null;
        byte[] entropy = EntropyFor(accountId);
        IntPtr inPtr = IntPtr.Zero;
        IntPtr entropyPtr = IntPtr.Zero;
        try
        {
            inPtr = AllocCopy(protectedBytes);
            entropyPtr = AllocCopy(entropy);
            var inBlob = new DataBlob { CbData = (uint)protectedBytes.Length, PbData = inPtr };
            var entropyBlob = new DataBlob { CbData = (uint)entropy.Length, PbData = entropyPtr };
            var prompt = NewPromptStruct();
            if (!CryptUnprotectData(ref inBlob, null, ref entropyBlob, IntPtr.Zero,
                    ref prompt, CryptProtectUiForbidden, out var outBlob))
            {
                return null;
            }
            try
            {
                byte[] plain = CopyOut(outBlob);
                try { return Encoding.UTF8.GetString(plain); }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
            finally { Free(outBlob.PbData); }
        }
        catch
        {
            return null;
        }
        finally
        {
            Free(inPtr);
            Free(entropyPtr);
            CryptographicOperations.ZeroMemory(entropy);
        }
    }

    private static byte[] EntropyFor(string accountId) =>
        Encoding.UTF8.GetBytes("BrowserUI-vault-password-v1:" + accountId);

    private static CryptProtectPromptStruct NewPromptStruct() => new()
    {
        CbSize = (uint)Marshal.SizeOf<CryptProtectPromptStruct>(),
    };

    private static IntPtr AllocCopy(byte[] bytes)
    {
        var ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return ptr;
    }

    private static byte[] CopyOut(DataBlob blob)
    {
        if (blob.CbData == 0 || blob.PbData == IntPtr.Zero) return Array.Empty<byte>();
        var bytes = new byte[blob.CbData];
        Marshal.Copy(blob.PbData, bytes, 0, bytes.Length);
        return bytes;
    }

    private static void Free(IntPtr ptr)
    {
        if (ptr != IntPtr.Zero) LocalFree(ptr);
    }
}
