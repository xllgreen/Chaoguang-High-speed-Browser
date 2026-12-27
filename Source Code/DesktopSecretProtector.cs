using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Chaoguang.Desktop;

/// <summary>
/// 本机密钥保护：使用 Windows DPAPI（CryptProtectData/CryptUnprotectData）对敏感文本（WebDAV 密码、AI 密钥等）做静态加密，
/// 仅当前 Windows 用户 / 当前机器可解密；读取时兼容旧版明文（无前缀）。另提供可选的同步包口令加密（PBKDF2 + AES-GCM）。
/// </summary>
internal static class SecretProtector
{
    private const string DpapiPrefix = "dpapi1:";
    private const string PackagePrefix = "cgpp1:";

    // ---------- DPAPI（本机静态加密） ----------

    public static string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return plaintext;
        if (plaintext.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return plaintext;
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(plaintext);
            var blobIn = new DataBlob { cbData = bytes.Length, pbData = Marshal.AllocHGlobal(bytes.Length) };
            try
            {
                Marshal.Copy(bytes, 0, blobIn.pbData, bytes.Length);
                if (!CryptProtectData(ref blobIn, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var blobOut)) return plaintext;
                try
                {
                    byte[] outBytes = new byte[blobOut.cbData];
                    Marshal.Copy(blobOut.pbData, outBytes, 0, blobOut.cbData);
                    return DpapiPrefix + Convert.ToBase64String(outBytes);
                }
                finally { LocalFree(blobOut.pbData); }
            }
            finally { Marshal.FreeHGlobal(blobIn.pbData); }
        }
        catch { return plaintext; }
    }

    /// <summary>返回解密后的明文；旧版明文（无前缀）原样返回；解密失败返回空字符串。</summary>
    public static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return stored;
        if (!stored.StartsWith(DpapiPrefix, StringComparison.Ordinal)) return stored;
        try
        {
            byte[] bytes = Convert.FromBase64String(stored.Substring(DpapiPrefix.Length));
            var blobIn = new DataBlob { cbData = bytes.Length, pbData = Marshal.AllocHGlobal(bytes.Length) };
            try
            {
                Marshal.Copy(bytes, 0, blobIn.pbData, bytes.Length);
                if (!CryptUnprotectData(ref blobIn, out _, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var blobOut)) return "";
                try
                {
                    byte[] outBytes = new byte[blobOut.cbData];
                    Marshal.Copy(blobOut.pbData, outBytes, 0, blobOut.cbData);
                    return Encoding.UTF8.GetString(outBytes);
                }
                finally { LocalFree(blobOut.pbData); }
            }
            finally { Marshal.FreeHGlobal(blobIn.pbData); }
        }
        catch { return ""; }
    }

    // ---------- 同步包口令加密（PBKDF2 + AES-GCM，可跨设备） ----------

    public static string ProtectWithPassphrase(string plaintext, string passphrase)
    {
        if (string.IsNullOrEmpty(plaintext) || string.IsNullOrEmpty(passphrase)) return plaintext;
        try
        {
            byte[] salt = RandomNumberGenerator.GetBytes(16);
            byte[] key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, 100000, HashAlgorithmName.SHA256, 32);
            const int nonceSize = 12, tagSize = 16;
            byte[] nonce = RandomNumberGenerator.GetBytes(nonceSize);
            byte[] cipher = new byte[Encoding.UTF8.GetByteCount(plaintext)];
            byte[] tag = new byte[tagSize];
            using (var aes = new AesGcm(key, tagSize))
                aes.Encrypt(nonce, Encoding.UTF8.GetBytes(plaintext), cipher, tag);
            // salt(16) + nonce(12) + tag(16) + cipher
            byte[] output = new byte[16 + nonceSize + tagSize + cipher.Length];
            Buffer.BlockCopy(salt, 0, output, 0, 16);
            Buffer.BlockCopy(nonce, 0, output, 16, nonceSize);
            Buffer.BlockCopy(tag, 0, output, 16 + nonceSize, tagSize);
            Buffer.BlockCopy(cipher, 0, output, 16 + nonceSize + tagSize, cipher.Length);
            return PackagePrefix + Convert.ToBase64String(output);
        }
        catch { return plaintext; }
    }

    /// <summary>返回解密后的明文；无前缀（旧版明文）原样返回；有前缀但解密失败返回 null。</summary>
    public static string UnprotectWithPassphrase(string stored, string passphrase)
    {
        if (string.IsNullOrEmpty(stored)) return stored;
        if (!stored.StartsWith(PackagePrefix, StringComparison.Ordinal)) return stored;
        if (string.IsNullOrEmpty(passphrase)) return null;
        try
        {
            byte[] data = Convert.FromBase64String(stored.Substring(PackagePrefix.Length));
            if (data.Length < 16 + 12 + 16) return null;
            byte[] salt = new byte[16]; Buffer.BlockCopy(data, 0, salt, 0, 16);
            byte[] nonce = new byte[12]; Buffer.BlockCopy(data, 16, nonce, 0, 12);
            byte[] tag = new byte[16]; Buffer.BlockCopy(data, 28, tag, 0, 16);
            byte[] cipher = new byte[data.Length - 44]; Buffer.BlockCopy(data, 44, cipher, 0, cipher.Length);
            byte[] key = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, 100000, HashAlgorithmName.SHA256, 32);
            byte[] plain = new byte[cipher.Length];
            using (var aes = new AesGcm(key, 16)) aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob pDataIn, string szDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob pDataIn, out string szDataDescr, IntPtr pOptionalEntropy, IntPtr pvReserved, IntPtr pPromptStruct, uint dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}