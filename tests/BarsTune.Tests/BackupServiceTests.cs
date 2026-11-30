using System.IO;
using BarsTune.Models;
using BarsTune.Services;
using Microsoft.Win32;

namespace BarsTune.Tests;

/// <summary>Служебные твики должны попадать в резервную копию.</summary>
[Collection("Sequential")]
public sealed class BackupServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "bt-backup-" + Guid.NewGuid().ToString("N"));
    private readonly string _baseDir;
    private readonly string _journalPath;

    public BackupServiceTests()
    {
        _baseDir = Path.Combine(_root, "backups");
        _journalPath = Path.Combine(_root, "journal.json");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        TestCatalog.CleanupRegistry();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void ServiceActionsAreExportedAndPowerSchemeIsRecorded()
    {
        var registryPath = TestCatalog.NewRegistryPath();
        var subKey = registryPath["HKCU\\".Length..];
        using (var key = Registry.CurrentUser.CreateSubKey(subKey))
            key.SetValue("Value", 5, RegistryValueKind.DWord);

        File.WriteAllText(_journalPath, "[]");

        var serviceTweak = new Tweak
        {
            Id = "test-svc",
            Name = "Тестовая служба",
            Category = "Тест",
            Apply = { new TweakAction { Type = "service", Service = "Fax", Start = "disabled" } }
        };
        var registryTweak = TestCatalog.RegistryTweak(registryPath);

        var service = new BackupService(_baseDir, _journalPath);
        var directory = service.CreateBackup(new[] { serviceTweak, registryTweak }, "Тест");

        var info = File.ReadAllText(Path.Combine(directory, "info.txt"));
        Assert.Contains("Схема питания:", info);
        Assert.DoesNotContain("Схема питания: не определена", info);
        Assert.Contains("ветки служб", info);

        var serviceFile = Path.Combine(directory, "HKLM_SYSTEM_CurrentControlSet_Services_Fax.reg");
        var serviceKey = @"HKLM\SYSTEM\CurrentControlSet\Services\Fax";
        Assert.True(
            File.Exists(serviceFile) || info.Contains(serviceKey),
            "ветка службы должна быть выгружена или честно указана как невыгруженная");

        Assert.NotEmpty(Directory.GetFiles(directory, "*.reg"));
        Assert.True(File.Exists(Path.Combine(directory, "journal-before.json")));
    }

    [Fact]
    public async Task RegistryTweakBackupImportsBack()
    {
        var registryPath = TestCatalog.NewRegistryPath();
        var subKey = registryPath["HKCU\\".Length..];
        using (var key = Registry.CurrentUser.CreateSubKey(subKey))
            key.SetValue("Value", 42, RegistryValueKind.DWord);

        var service = new BackupService(_baseDir, _journalPath);
        var directory = service.CreateBackup(new[] { TestCatalog.RegistryTweak(registryPath) }, "Тест");
        var regFile = Path.Combine(directory, "HKCU_Software_BarsTuneTests_" + subKey.Split('\\').Last() + ".reg");
        Assert.True(File.Exists(regFile), "ключ HKCU должен выгружаться в .reg");

        using (var key = Registry.CurrentUser.OpenSubKey(subKey, writable: true))
            key!.SetValue("Value", 0, RegistryValueKind.DWord);

        var (ok, failed) = await service.RestoreRegistryAsync(directory, _ => { });

        Assert.Equal(1, ok);
        Assert.Equal(0, failed);
        using var restored = Registry.CurrentUser.OpenSubKey(subKey);
        Assert.Equal(42, restored!.GetValue("Value"));
    }
}
