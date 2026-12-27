using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Chaoguang.Desktop;

public sealed class VaultEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Site { get; set; }
    public string Username { get; set; }
    public string Password { get; set; }
    /// <summary>TOTP（RFC 6238）共享密钥，Base32 编码；空表示未启用两步验证。</summary>
    public string TotpSecret { get; set; } = "";
}

public enum UnlockOutcome { Success, WrongPassword, Locked, NoVault }

/// <summary>
/// 密码保险库：条目用随机 32 字节数据密钥（AES-GCM）加密；数据密钥由主密码经 PBKDF2 派生的 KEK 包裹。
/// 支持导出/导入随机密钥文件（.xll，二进制非明文）；连续输错 5 次锁定，需导入 .xll 才能再次查看。
/// </summary>
internal static class PasswordVault
{
    private static readonly object Gate = new();
    /// <summary>测试或自定义安装时可覆盖数据根目录；默认 %LOCALAPPDATA%\ChaoguangHighSpeedBrowser\password-vault。</summary>
    public static string RootOverride { get; set; }
    private static string Dir => string.IsNullOrWhiteSpace(RootOverride)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ChaoguangHighSpeedBrowser", "password-vault")
        : RootOverride;
    private static string MetaPath => Path.Combine(Dir, "vault.meta.json");
    private static string DataPath => Path.Combine(Dir, "vault.data.bin");

    private sealed class Meta
    {
        public string Salt { get; set; }
        public string WrappedKey { get; set; }
        public int FailedAttempts { get; set; }
        public bool Locked { get; set; }
    }
    private sealed class VaultData { public List<VaultEntry> Entries { get; set; } = new(); }

    private static byte[] sessionKey; // 已解锁时保存的数据密钥（仅内存）

    public static bool HasVault { get { lock (Gate) return File.Exists(MetaPath); } }
    public static bool IsUnlocked { get { lock (Gate) return sessionKey != null; } }
    public static bool IsLocked { get { lock (Gate) return ReadMeta()?.Locked == true; } }
    public static int FailedAttempts { get { lock (Gate) return ReadMeta()?.FailedAttempts ?? 0; } }

    private static Meta ReadMeta()
    {
        try { return File.Exists(MetaPath) ? JsonSerializer.Deserialize<Meta>(File.ReadAllText(MetaPath)) : null; }
        catch { return null; }
    }
    private static void WriteMeta(Meta meta)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllText(MetaPath, JsonSerializer.Serialize(meta));
    }

    // ---------- 首次设置 ----------
    public static void Setup(string masterPassword)
    {
        if (string.IsNullOrEmpty(masterPassword) || masterPassword.Length < 6)
            throw new ArgumentException("主密码至少需要 6 个字符。");
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] wrapKey = DeriveKey(masterPassword, salt);
        var meta = new Meta { Salt = Convert.ToBase64String(salt), WrappedKey = Convert.ToBase64String(Wrap(key, wrapKey)), FailedAttempts = 0, Locked = false };
        WriteMeta(meta);
        sessionKey = key;
        SaveEntries(new VaultData());
    }

    // ---------- 解锁 ----------
    public static UnlockOutcome Unlock(string masterPassword)
    {
        lock (Gate)
        {
            var meta = ReadMeta();
            if (meta == null) return UnlockOutcome.NoVault;
            if (meta.Locked) { sessionKey = null; return UnlockOutcome.Locked; }
            byte[] key = TryUnwrap(meta, masterPassword);
            if (key == null)
            {
                meta.FailedAttempts++;
                if (meta.FailedAttempts >= 5) meta.Locked = true;
                WriteMeta(meta);
                if (meta.Locked) sessionKey = null;
                return meta.Locked ? UnlockOutcome.Locked : UnlockOutcome.WrongPassword;
            }
            meta.FailedAttempts = 0;
            WriteMeta(meta);
            sessionKey = key;
            return UnlockOutcome.Success;
        }
    }

    public static void Lock() { lock (Gate) sessionKey = null; }

    private static byte[] TryUnwrap(Meta meta, string masterPassword)
    {
        try
        {
            byte[] salt = Convert.FromBase64String(meta.Salt);
            byte[] wrapKey = DeriveKey(masterPassword, salt);
            return Unwrap(Convert.FromBase64String(meta.WrappedKey), wrapKey);
        }
        catch { return null; }
    }

    // ---------- 条目 ----------
    public static List<VaultEntry> GetEntries()
    {
        lock (Gate)
        {
            if (sessionKey == null) throw new InvalidOperationException("保险库已锁定，请先解锁。");
            return LoadEntries().Entries;
        }
    }

    public static List<VaultEntry> MatchForUrl(string url)
    {
        lock (Gate)
        {
            if (sessionKey == null) return new();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return new();
            string host = uri.Host;
            return LoadEntries().Entries
                .Where(e => !string.IsNullOrWhiteSpace(e.Site) &&
                            (e.Site.Equals(host, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + e.Site, StringComparison.OrdinalIgnoreCase) || e.Site.EndsWith("." + host, StringComparison.OrdinalIgnoreCase)))
                .ToList();
        }
    }

    public static void AddOrUpdate(VaultEntry entry)
    {
        lock (Gate)
        {
            if (sessionKey == null) throw new InvalidOperationException("保险库已锁定，请先解锁。");
            var data = LoadEntries();
            var existing = data.Entries.FirstOrDefault(e => string.Equals(e.Site, entry.Site, StringComparison.OrdinalIgnoreCase)
                && string.Equals(e.Username, entry.Username, StringComparison.OrdinalIgnoreCase));
            if (existing != null) { existing.Password = entry.Password; existing.TotpSecret = entry.TotpSecret ?? ""; }
            else { if (string.IsNullOrWhiteSpace(entry.Id)) entry.Id = Guid.NewGuid().ToString("N"); data.Entries.Add(entry); }
            SaveEntries(data);
        }
    }

    public static void Delete(string id)
    {
        lock (Gate)
        {
            if (sessionKey == null) throw new InvalidOperationException("保险库已锁定，请先解锁。");
            var data = LoadEntries();
            data.Entries.RemoveAll(e => e.Id == id);
            SaveEntries(data);
        }
    }

    private static VaultData LoadEntries()
    {
        try
        {
            if (!File.Exists(DataPath)) return new VaultData();
            byte[] plain = Unwrap(File.ReadAllBytes(DataPath), sessionKey);
            return JsonSerializer.Deserialize<VaultData>(plain) ?? new VaultData();
        }
        catch { return new VaultData(); }
    }
    private static void SaveEntries(VaultData data)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllBytes(DataPath, Wrap(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(data)), sessionKey));
    }

    // ---------- 密钥文件（.xll 二进制） ----------
    private static readonly byte[] Magic = { (byte)'C', (byte)'G', (byte)'X', (byte)'L' };
    private static byte[] KeyPad()
    {
        using var sha = SHA256.Create();
        return sha.ComputeHash(Encoding.UTF8.GetBytes("Chaoguang.Vault.KeyPad.v1"));
    }

    /// <summary>导出随机数据密钥为 .xll（二进制混淆，绝不明文）。返回写出的字节数。</summary>
    public static int ExportKeyFile(string path)
    {
        lock (Gate)
        {
            if (sessionKey == null) throw new InvalidOperationException("保险库已锁定，请先解锁后再导出密钥。");
            byte[] pad = KeyPad();
            byte[] payload = new byte[Magic.Length + 1 + sessionKey.Length];
            Buffer.BlockCopy(Magic, 0, payload, 0, Magic.Length);
            payload[Magic.Length] = 1; // 版本
            for (int i = 0; i < sessionKey.Length; i++) payload[Magic.Length + 1 + i] = (byte)(sessionKey[i] ^ pad[i % pad.Length]);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, payload);
            return payload.Length;
        }
    }

    /// <summary>导入 .xll 密钥文件：校验后恢复数据密钥并解除锁定。</summary>
    public static bool ImportKeyFile(string path)
    {
        lock (Gate)
        {
            try
            {
                byte[] raw = File.ReadAllBytes(path);
                if (raw.Length != Magic.Length + 1 + 32) return false;
                for (int i = 0; i < Magic.Length; i++) if (raw[i] != Magic[i]) return false;
                if (raw[Magic.Length] != 1) return false;
                byte[] pad = KeyPad();
                byte[] key = new byte[32];
                for (int i = 0; i < 32; i++) key[i] = (byte)(raw[Magic.Length + 1 + i] ^ pad[i % pad.Length]);
                // 校验数据能否解密；能解密才接受
                if (File.Exists(DataPath))
                {
                    byte[] plain = Unwrap(File.ReadAllBytes(DataPath), key);
                    JsonSerializer.Deserialize<VaultData>(plain);
                }
                sessionKey = key;
                var meta = ReadMeta();
                if (meta != null) { meta.Locked = false; meta.FailedAttempts = 0; WriteMeta(meta); }
                return true;
            }
            catch { return false; }
        }
    }

    // ---------- 加密原语 ----------
    private static byte[] DeriveKey(string password, byte[] salt)
        => Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password ?? ""), salt, 120000, HashAlgorithmName.SHA256, 32);

    private const int NonceSize = 12, TagSize = 16;
    private static byte[] Wrap(byte[] plain, byte[] key)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, cipher, tag);
        byte[] output = new byte[NonceSize + TagSize + cipher.Length];
        Buffer.BlockCopy(nonce, 0, output, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, output, NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, output, NonceSize + TagSize, cipher.Length);
        return output;
    }
    private static byte[] Unwrap(byte[] input, byte[] key)
    {
        if (input == null || key == null || input.Length < NonceSize + TagSize) throw new CryptographicException("数据损坏。");
        byte[] nonce = new byte[NonceSize];
        byte[] tag = new byte[TagSize];
        byte[] cipher = new byte[input.Length - NonceSize - TagSize];
        Buffer.BlockCopy(input, 0, nonce, 0, NonceSize);
        Buffer.BlockCopy(input, NonceSize, tag, 0, TagSize);
        Buffer.BlockCopy(input, NonceSize + TagSize, cipher, 0, cipher.Length);
        byte[] plain = new byte[cipher.Length];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, cipher, tag, plain);
        return plain;
    }
}
