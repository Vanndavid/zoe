using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Encrypts database backups at rest.
/// </summary>
public interface IBackupProtector
{
    // File extension for backups this protector writes, e.g. ".db.dpapi".
    string Extension { get; }

    bool IsEncrypting { get; }

    byte[] Protect(byte[] data);

    byte[] Unprotect(byte[] data);
}

public static class BackupProtectors
{
    // DPAPI on Windows; elsewhere backups stay plain, since only the Windows app makes them.
    public static IBackupProtector ForCurrentPlatform() =>
        OperatingSystem.IsWindows() ? new DpapiBackupProtector() : PlainBackupProtector.Instance;
}

/// <summary>
/// Writes backups as plain SQLite files. Used where DPAPI isn't available (Linux and macOS).
/// </summary>
public sealed class PlainBackupProtector : IBackupProtector
{
    public static PlainBackupProtector Instance { get; } = new();

    public string Extension => ".db";

    public bool IsEncrypting => false;

    public byte[] Protect(byte[] data) => data;

    public byte[] Unprotect(byte[] data) => data;
}

/// <summary>
/// Encrypts backups with Windows DPAPI for the current user, so only this Windows account can read them.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiBackupProtector : IBackupProtector
{
    private const int CryptProtectUiForbidden = 0x1;

    // Extra entropy ties the data to Zoe; it is not a secret.
    private static readonly byte[] Entropy = "Zoe database backup v1"u8.ToArray();

    public string Extension => ".db.dpapi";

    public bool IsEncrypting => true;

    public byte[] Protect(byte[] data) => Transform(data, protect: true);

    public byte[] Unprotect(byte[] data) => Transform(data, protect: false);

    private static byte[] Transform(byte[] data, bool protect)
    {
        ArgumentNullException.ThrowIfNull(data);

        var input = Pin(data);
        var entropy = Pin(Entropy);
        var output = default(DataBlob);
        try
        {
            var ok = protect
                ? CryptProtectData(ref input.Blob, null, ref entropy.Blob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output)
                : CryptUnprotectData(ref input.Blob, IntPtr.Zero, ref entropy.Blob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output);

            if (!ok)
            {
                throw new Win32Exception(
                    Marshal.GetLastWin32Error(),
                    protect ? "Couldn't encrypt the backup." : "Couldn't decrypt the backup. It may belong to another Windows user.");
            }

            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            input.Handle.Free();
            entropy.Handle.Free();
            if (output.Data != IntPtr.Zero)
            {
                LocalFree(output.Data);
            }
        }
    }

    private static (GCHandle Handle, DataBlob Blob) Pin(byte[] bytes)
    {
        var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
        return (handle, new DataBlob { Size = bytes.Length, Data = handle.AddrOfPinnedObject() });
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        ref DataBlob entropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        ref DataBlob entropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
