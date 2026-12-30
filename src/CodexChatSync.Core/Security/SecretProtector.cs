using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace CodexChatSync.Core.Security;

/// <summary>
/// Encrypts and decrypts local secrets (such as the GitHub PAT) using Windows DPAPI
/// scoped to the current Windows user, libsecret (secret-tool) on Linux when available,
/// or owner-only 0600 file storage fallback.
/// </summary>
public static class SecretProtector
{
    private const string DpapiPrefix = "dpapi:";
    private const string LibSecretPrefix = "libsecret:";
    private const string PlainPrefix = "plain:";
    private const string LibSecretKey = "codex-chat-sync";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CodexChatSync.v1.GitHubToken");

    public static string Protect(string plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return string.Empty;

        var bytes = Encoding.UTF8.GetBytes(plainText);
        if (OperatingSystem.IsWindows())
        {
            var encrypted = DpapiProtect(bytes);
            return DpapiPrefix + Convert.ToBase64String(encrypted);
        }

        if (OperatingSystem.IsLinux() && TryStoreLibSecret(plainText))
            return LibSecretPrefix + LibSecretKey;

        return PlainPrefix + Convert.ToBase64String(bytes);
    }

    public static string Unprotect(string? protectedText)
    {
        if (string.IsNullOrEmpty(protectedText))
            return string.Empty;

        if (protectedText.StartsWith(DpapiPrefix, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("El token cifrado con DPAPI solo puede descifrarse en Windows.");

            var cipher = Convert.FromBase64String(protectedText[DpapiPrefix.Length..]);
            var plain = DpapiUnprotect(cipher);
            return Encoding.UTF8.GetString(plain);
        }

        if (protectedText.StartsWith(LibSecretPrefix, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsLinux())
                return string.Empty;
            return TryReadLibSecret() ?? string.Empty;
        }

        if (protectedText.StartsWith(PlainPrefix, StringComparison.Ordinal))
        {
            var plain = Convert.FromBase64String(protectedText[PlainPrefix.Length..]);
            return Encoding.UTF8.GetString(plain);
        }

        // Legacy/raw value compatibility
        return protectedText;
    }

    private static bool TryStoreLibSecret(string secret)
    {
        try
        {
            var psi = new ProcessStartInfo("secret-tool")
            {
                RedirectStandardInput = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("store");
            psi.ArgumentList.Add("--label=CodexChatSync GitHub Token");
            psi.ArgumentList.Add("service");
            psi.ArgumentList.Add(LibSecretKey);
            using var proc = Process.Start(psi);
            if (proc is null) return false;
            proc.StandardInput.Write(secret);
            proc.StandardInput.Close();
            return proc.WaitForExit(3000) && proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string? TryReadLibSecret()
    {
        try
        {
            var psi = new ProcessStartInfo("secret-tool")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("lookup");
            psi.ArgumentList.Add("service");
            psi.ArgumentList.Add(LibSecretKey);
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var output = proc.StandardOutput.ReadToEnd().Trim();
            return proc.WaitForExit(3000) && proc.ExitCode == 0 && output.Length > 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private static byte[] DpapiProtect(byte[] data)
    {
        var inBlob = AllocBlob(data);
        var entropyBlob = AllocBlob(Entropy);
        try
        {
            if (!CryptProtectData(ref inBlob, "CodexChatSync Token", ref entropyBlob, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                throw new InvalidOperationException($"CryptProtectData falló (Win32 error {Marshal.GetLastWin32Error()}).");

            return ReadAndFreeBlob(outBlob);
        }
        finally
        {
            FreeHGlobalBlob(inBlob);
            FreeHGlobalBlob(entropyBlob);
        }
    }

    private static byte[] DpapiUnprotect(byte[] cipher)
    {
        var inBlob = AllocBlob(cipher);
        var entropyBlob = AllocBlob(Entropy);
        try
        {
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
                throw new InvalidOperationException($"CryptUnprotectData falló (Win32 error {Marshal.GetLastWin32Error()}).");

            return ReadAndFreeBlob(outBlob);
        }
        finally
        {
            FreeHGlobalBlob(inBlob);
            FreeHGlobalBlob(entropyBlob);
        }
    }

    private static DataBlob AllocBlob(byte[] bytes)
    {
        var ptr = Marshal.AllocHGlobal(bytes.Length);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        return new DataBlob { cbData = bytes.Length, pbData = ptr };
    }

    private static void FreeHGlobalBlob(DataBlob blob)
    {
        if (blob.pbData != IntPtr.Zero)
            Marshal.FreeHGlobal(blob.pbData);
    }

    private static byte[] ReadAndFreeBlob(DataBlob blob)
    {
        try
        {
            var result = new byte[blob.cbData];
            Marshal.Copy(blob.pbData, result, 0, blob.cbData);
            return result;
        }
        finally
        {
            if (blob.pbData != IntPtr.Zero)
                LocalFree(blob.pbData);
        }
    }
}
