using System.Text;
using Chaoguang.Desktop;

// 隔离测试数据目录
string tempRoot = Path.Combine(Path.GetTempPath(), "cg-vault-selftest-" + Guid.NewGuid().ToString("N"));
string vaultDir = Path.Combine(tempRoot, "password-vault");
PasswordVault.RootOverride = vaultDir;

int passed = 0, failed = 0;
void Check(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine("PASS : " + name + (detail.Length > 0 ? " : " + detail : "")); }
    else { failed++; Console.WriteLine("FAIL : " + name + (detail.Length > 0 ? " : " + detail : "")); }
}

try
{
    Check("no-vault-initially", !PasswordVault.HasVault);

    PasswordVault.Setup("correct-horse");
    Check("setup-creates-vault", PasswordVault.HasVault);
    Check("setup-unlocks", PasswordVault.IsUnlocked);

    PasswordVault.AddOrUpdate(new VaultEntry { Site = "example.com", Username = "alice", Password = "S3cr3t!Pass" });
    var entries = PasswordVault.GetEntries();
    Check("entry-saved", entries.Count == 1 && entries[0].Password == "S3cr3t!Pass");

    // 磁盘上不得出现明文
    string dataFile = Path.Combine(vaultDir, "vault.data.bin");
    byte[] raw = File.ReadAllBytes(dataFile);
    string rawText = Encoding.UTF8.GetString(raw);
    Check("data-not-plaintext", !rawText.Contains("S3cr3t!Pass") && !rawText.Contains("example.com"));

    // 更新同一站点账号 -> 不新增重复条目
    PasswordVault.AddOrUpdate(new VaultEntry { Site = "example.com", Username = "alice", Password = "NewPass#2" });
    entries = PasswordVault.GetEntries();
    Check("dedupe-update", entries.Count == 1 && entries[0].Password == "NewPass#2");

    // 匹配子域
    var matches = PasswordVault.MatchForUrl("https://login.example.com/signin");
    Check("match-subdomain", matches.Count == 1 && matches[0].Username == "alice");

    // 导出 .xll：二进制、带魔数、不含明文
    string keyFile = Path.Combine(tempRoot, "key.xll");
    int bytes = PasswordVault.ExportKeyFile(keyFile);
    byte[] keyRaw = File.ReadAllBytes(keyFile);
    Check("keyfile-size", bytes == 4 + 1 + 32, bytes.ToString());
    Check("keyfile-magic", keyRaw[0] == 'C' && keyRaw[1] == 'G' && keyRaw[2] == 'X' && keyRaw[3] == 'L');
    Check("keyfile-not-plaintext", !Encoding.UTF8.GetString(keyRaw).Contains("correct-horse"));
    byte[] keyCopy = (byte[])keyRaw.Clone();

    // 锁定后条目不可读
    PasswordVault.Lock();
    Check("lock-works", !PasswordVault.IsUnlocked);
    bool threw = false;
    try { PasswordVault.GetEntries(); } catch (InvalidOperationException) { threw = true; }
    Check("locked-blocks-read", threw);

    // 错误密码 5 次 -> 锁定
    UnlockOutcome outcome = UnlockOutcome.WrongPassword;
    for (int i = 0; i < 5; i++) outcome = PasswordVault.Unlock("wrong-password");
    Check("five-failures-locks", outcome == UnlockOutcome.Locked, outcome.ToString());
    Check("islocked-report", PasswordVault.IsLocked);
    Check("correct-password-while-locked", PasswordVault.Unlock("correct-horse") == UnlockOutcome.Locked);

    // 导入 .xll 解除锁定并恢复
    Check("import-keyfile", PasswordVault.ImportKeyFile(keyFile));
    Check("import-unlocks", PasswordVault.IsUnlocked && !PasswordVault.IsLocked);
    entries = PasswordVault.GetEntries();
    Check("import-recovers-entries", entries.Count == 1 && entries[0].Password == "NewPass#2");

    // 重新锁定后仍可用主密码解锁（fail count 已重置）
    PasswordVault.Lock();
    Check("unlock-after-import-with-password", PasswordVault.Unlock("correct-horse") == UnlockOutcome.Success);

    // 另建密码库：旧密钥文件应被拒绝
    PasswordVault.Setup("another-password");
    string foreignKey = Path.Combine(tempRoot, "foreign.xll");
    File.WriteAllBytes(foreignKey, keyCopy);
    PasswordVault.Lock();
    Check("foreign-key-rejected", !PasswordVault.ImportKeyFile(foreignKey));
    Check("foreign-key-not-unlocked", !PasswordVault.IsUnlocked);
}
catch (Exception ex)
{
    failed++;
    Console.WriteLine("FAIL : unexpected-exception : " + ex);
}
finally
{
    try { Directory.Delete(tempRoot, true); } catch { }
}

Console.WriteLine("SUMMARY: " + passed + " passed, " + failed + " failed");
return failed == 0 ? 0 : 1;
