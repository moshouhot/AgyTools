using System.Runtime.InteropServices;
using System.Text;
using AgyTools.Core.Models;

namespace AgyTools.Core.Services;

public interface ICredentialSlot
{
    WindowsCredentialData? Get();
    void Put(WindowsCredentialData item);
    bool ClearIfUnchanged(WindowsCredentialData expected);
}

public static class WinDpapi
{
    private const uint CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn, IntPtr szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    public static byte[] Protect(byte[] plaintext, byte[]? entropy = null) =>
        Crypt(plaintext, entropy, decrypt: false);

    public static byte[] Unprotect(byte[] ciphertext, byte[]? entropy = null) =>
        Crypt(ciphertext, entropy, decrypt: true);

    private static byte[] Crypt(byte[] bytes, byte[]? entropy, bool decrypt)
    {
        var inputBuffer = Marshal.AllocHGlobal(Math.Max(1, bytes.Length));
        var entropyBuffer = IntPtr.Zero;
        var entropyBlobPtr = IntPtr.Zero;
        try
        {
            if (bytes.Length > 0) Marshal.Copy(bytes, 0, inputBuffer, bytes.Length);
            var inputBlob = new DataBlob { Size = (uint)bytes.Length, Data = inputBuffer };
            if (entropy is { Length: > 0 })
            {
                entropyBuffer = Marshal.AllocHGlobal(entropy.Length);
                Marshal.Copy(entropy, 0, entropyBuffer, entropy.Length);
                entropyBlobPtr = Marshal.AllocHGlobal(Marshal.SizeOf<DataBlob>());
                Marshal.StructureToPtr(new DataBlob { Size = (uint)entropy.Length, Data = entropyBuffer }, entropyBlobPtr, false);
            }

            var ok = decrypt
                ? CryptUnprotectData(ref inputBlob, IntPtr.Zero, entropyBlobPtr, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var outputBlob)
                : CryptProtectData(ref inputBlob, IntPtr.Zero, entropyBlobPtr, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outputBlob);
            if (!ok)
                throw new DomainException("dpapi_error", $"Windows DPAPI operation failed (error {Marshal.GetLastWin32Error()}).");
            try
            {
                var result = new byte[outputBlob.Size];
                if (outputBlob.Size > 0) Marshal.Copy(outputBlob.Data, result, 0, result.Length);
                return result;
            }
            finally
            {
                LocalFree(outputBlob.Data);
            }
        }
        finally
        {
            if (entropyBlobPtr != IntPtr.Zero) Marshal.FreeHGlobal(entropyBlobPtr);
            if (entropyBuffer != IntPtr.Zero) Marshal.FreeHGlobal(entropyBuffer);
            Marshal.FreeHGlobal(inputBuffer);
        }
    }
}

public sealed class WindowsCredentialSlot : ICredentialSlot
{
    private const uint CredTypeGeneric = 1;
    private const int ErrorNotFound = 1168;
    private readonly string _target;

    public WindowsCredentialSlot(string target = AppConstants.CredentialTarget)
    {
        _target = target;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public FileTime LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, uint flags, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW(ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);

    public WindowsCredentialData? Get()
    {
        if (!CredReadW(_target, CredTypeGeneric, 0, out var ptr))
        {
            var err = Marshal.GetLastWin32Error();
            if (err == ErrorNotFound) return null;
            throw new DomainException("backup_vault", $"Windows could not read the AGY login (error {err}).");
        }
        try
        {
            var rec = Marshal.PtrToStructure<NativeCredential>(ptr);
            if (rec.AttributeCount != 0 || rec.Flags != 0 || rec.TargetAlias != IntPtr.Zero)
                throw new DomainException("backup_format", "Unsupported AGY credential metadata.");
            var bytes = new byte[rec.CredentialBlobSize];
            if (rec.CredentialBlobSize > 0 && rec.CredentialBlob != IntPtr.Zero)
                Marshal.Copy(rec.CredentialBlob, bytes, 0, bytes.Length);
            string text;
            try
            {
                text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                throw new DomainException("backup_format", "Unsupported AGY login encoding.");
            }
            return new WindowsCredentialData
            {
                Data = text,
                User = rec.UserName == IntPtr.Zero ? null : Marshal.PtrToStringUni(rec.UserName),
                Persist = (int)rec.Persist,
                Comment = rec.Comment == IntPtr.Zero ? null : Marshal.PtrToStringUni(rec.Comment),
            };
        }
        finally
        {
            CredFree(ptr);
        }
    }

    public void Put(WindowsCredentialData item)
    {
        var utf8 = Encoding.UTF8.GetBytes(item.Data);
        var blobPtr = Marshal.AllocHGlobal(Math.Max(1, utf8.Length));
        var targetPtr = Marshal.StringToHGlobalUni(_target);
        var userPtr = item.User is null ? IntPtr.Zero : Marshal.StringToHGlobalUni(item.User);
        var commentPtr = item.Comment is null ? IntPtr.Zero : Marshal.StringToHGlobalUni(item.Comment);
        try
        {
            if (utf8.Length > 0) Marshal.Copy(utf8, 0, blobPtr, utf8.Length);
            var rec = new NativeCredential
            {
                Type = CredTypeGeneric,
                TargetName = targetPtr,
                Comment = commentPtr,
                CredentialBlobSize = (uint)utf8.Length,
                CredentialBlob = blobPtr,
                Persist = (uint)item.Persist,
                UserName = userPtr,
            };
            if (!CredWriteW(ref rec, 0))
            {
                var err = Marshal.GetLastWin32Error();
                throw new DomainException("backup_vault", $"Windows could not write the AGY login (error {err}).");
            }
        }
        finally
        {
            if (commentPtr != IntPtr.Zero) Marshal.FreeHGlobal(commentPtr);
            if (userPtr != IntPtr.Zero) Marshal.FreeHGlobal(userPtr);
            Marshal.FreeHGlobal(targetPtr);
            Marshal.FreeHGlobal(blobPtr);
        }
    }

    public bool ClearIfUnchanged(WindowsCredentialData expected)
    {
        var current = Get();
        if (current is null || !current.Equals(expected)) return false;
        if (!CredDeleteW(_target, CredTypeGeneric, 0)) return false;
        return Get() is null;
    }
}
