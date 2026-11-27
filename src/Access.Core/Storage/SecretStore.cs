using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Access.Core.Storage;

/// <summary>Everything the app needs to reconnect without the account password.</summary>
public sealed record StoredSecrets(string Username, string SessionAuthHash, string ProxyUsername, string ProxyPassword);

/// <summary>
/// Persists secrets encrypted with Windows DPAPI (CurrentUser scope), so only this Windows
/// account can decrypt them. The Windscribe password itself is never stored.
/// </summary>
public sealed class SecretStore
{
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Access.WindscribeTunnel.v1");
    readonly string _path;

    public SecretStore(string? path = null) => _path = path ?? Path.Combine(AppPaths.DataDir, "secrets.bin");

    public void Save(StoredSecrets secrets)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var plain = JsonSerializer.SerializeToUtf8Bytes(secrets);
        File.WriteAllBytes(_path, Dpapi.Protect(plain, Entropy));
        CryptographicZero(plain);
    }

    public StoredSecrets? Load()
    {
        if (!File.Exists(_path)) return null;
        try
        {
            var plain = Dpapi.Unprotect(File.ReadAllBytes(_path), Entropy);
            var s = JsonSerializer.Deserialize<StoredSecrets>(plain);
            CryptographicZero(plain);
            return s;
        }
        catch (Exception ex) when (ex is Win32Exception or JsonException) { return null; }
    }

    public void Clear() { if (File.Exists(_path)) File.Delete(_path); }

    static void CryptographicZero(byte[] b) => Array.Clear(b);
}

public static class Dpapi
{
    public static byte[] Protect(byte[] data, byte[] entropy) => Run(data, entropy, protect: true);
    public static byte[] Unprotect(byte[] data, byte[] entropy) => Run(data, entropy, protect: false);

    static byte[] Run(byte[] data, byte[] entropy, bool protect)
    {
        var inBlob = Blob.From(data);
        var entBlob = Blob.From(entropy);
        var outBlob = new DATA_BLOB();
        try
        {
            const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;
            bool ok = protect
                ? CryptProtectData(ref inBlob, null, ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref outBlob);
            if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            Blob.Free(inBlob); Blob.Free(entBlob);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct DATA_BLOB { public int cbData; public IntPtr pbData; }

    static class Blob
    {
        public static DATA_BLOB From(byte[] b)
        {
            var p = Marshal.AllocHGlobal(Math.Max(1, b.Length));
            Marshal.Copy(b, 0, p, b.Length);
            return new DATA_BLOB { cbData = b.Length, pbData = p };
        }
        public static void Free(DATA_BLOB b) { if (b.pbData != IntPtr.Zero) Marshal.FreeHGlobal(b.pbData); }
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr, ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, ref DATA_BLOB pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, ref DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr hMem);
}

public static class AppPaths
{
    /// <summary>
    /// %APPDATA%\Access by default. Set the ACCESS_DATA_DIR environment variable to use another folder,
    /// e.g. to debug with a clean profile without touching the saved session or a running tunnel.
    /// </summary>
    public static string DataDir { get; } =
        Environment.GetEnvironmentVariable("ACCESS_DATA_DIR") is { Length: > 0 } custom
            ? Path.GetFullPath(custom)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Access");
}
