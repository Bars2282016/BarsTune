using System.IO;
using BarsTune.Models;
using BarsTune.Services;
using Microsoft.Win32;

namespace BarsTune.Tests;

/// <summary>Откат ветвится на три случая: журнал, значения по умолчанию, необратимо.</summary>
[Collection("Sequential")]
public sealed class TweakServiceTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(
        Path.GetTempPath(), "bt-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _log = new();

    public TweakServiceTests() => Directory.CreateDirectory(_dataDir);

    public void Dispose()
    {
        TestCatalog.CleanupRegistry();
        try { Directory.Delete(_dataDir, recursive: true); } catch { }
    }

    private TweakService CreateService(IReadOnlyList<Tweak> catalog) => new(_dataDir, catalog);

    private void Log(string message) => _log.Add(message);

    private static object? ReadValue(string registryPath, string name)
    {
        var subKey = registryPath["HKCU\\".Length..];
        using var key = Registry.CurrentUser.OpenSubKey(subKey);
        return key?.GetValue(name);
    }

    [Fact]
    public async Task IrreversibleTweakIsSkippedAndStaysApplied()
    {
        var tweak = TestCatalog.Irreversible();
        var service = CreateService(new[] { tweak });

        var apply = await service.ApplyAsync(new[] { tweak }, Log);
        Assert.Equal(1, apply.Applied);
        Assert.True(service.IsApplied(tweak.Id));

        _log.Clear();
        var revert = await service.RevertAsync(new[] { tweak }, Log);

        Assert.Equal(0, revert.Reverted);
        Assert.Equal(1, revert.Skipped);
        Assert.True(service.IsApplied(tweak.Id));
        Assert.Contains(_log, line => line.Contains("необратимо"));
    }

    [Fact]
    public async Task RevertRestoresPreviousValueFromJournal()
    {
        var path = TestCatalog.NewRegistryPath();
        var subKey = path["HKCU\\".Length..];
        using (var key = Registry.CurrentUser.CreateSubKey(subKey))
            key.SetValue("Value", 7, RegistryValueKind.DWord);

        var tweak = TestCatalog.RegistryTweak(path);
        var service = CreateService(new[] { tweak });

        await service.ApplyAsync(new[] { tweak }, Log);
        Assert.Equal(1, ReadValue(path, "Value"));

        var revert = await service.RevertAsync(new[] { tweak }, Log);

        Assert.Equal(1, revert.Reverted);
        Assert.False(service.IsApplied(tweak.Id));
        Assert.Equal(7, ReadValue(path, "Value"));
    }

    [Fact]
    public async Task JournalIsWrittenAtomically()
    {
        var tweak = TestCatalog.RegistryTweak(TestCatalog.NewRegistryPath());
        var service = CreateService(new[] { tweak });

        await service.ApplyAsync(new[] { tweak }, Log);

        var journal = Path.Combine(_dataDir, "journal.json");
        Assert.True(File.Exists(journal));
        Assert.False(File.Exists(journal + ".tmp"));
        Assert.True(File.Exists(journal + ".bak"));
        Assert.NotEmpty(File.ReadAllText(journal));
    }

    [Fact]
    public async Task CorruptJournalIsRecoveredFromBackup()
    {
        var path = TestCatalog.NewRegistryPath();
        var tweak = TestCatalog.RegistryTweak(path);
        var service = CreateService(new[] { tweak });

        await service.ApplyAsync(new[] { tweak }, Log);

        var journal = Path.Combine(_dataDir, "journal.json");
        Assert.True(File.Exists(journal + ".bak"));
        File.WriteAllText(journal, "{ это не json");

        var restarted = CreateService(new[] { tweak });
        _log.Clear();
        var revert = await restarted.RevertAsync(new[] { tweak }, Log);

        Assert.Equal(1, revert.Reverted);
        Assert.Contains(_log, line => line.Contains("восстановлен из journal.json.bak"));
        var repaired = File.ReadAllText(journal);
        Assert.StartsWith("[", repaired.TrimStart());
    }

    [Fact]
    public async Task MissingJournalBlocksRevertAndNamesAffectedTweaks()
    {
        var registryTweak = TestCatalog.RegistryTweak(TestCatalog.NewRegistryPath());
        var commandTweak = TestCatalog.Command();
        var service = CreateService(new[] { registryTweak, commandTweak });

        await service.ApplyAsync(new[] { registryTweak, commandTweak }, Log);

        var journal = Path.Combine(_dataDir, "journal.json");
        File.Delete(journal);
        File.Delete(journal + ".bak");

        var restarted = CreateService(new[] { registryTweak, commandTweak });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => restarted.RevertAsync(new[] { registryTweak }, Log));

        Assert.Contains("Затронуты:", error.Message);
        Assert.Contains(registryTweak.Name, error.Message);
        Assert.DoesNotContain(commandTweak.Name, error.Message);
        Assert.True(restarted.IsApplied(registryTweak.Id));
    }

    [Fact]
    public async Task MissingJournalDoesNotBlockCommandOnlyRevert()
    {
        var tweak = TestCatalog.Command();
        var service = CreateService(new[] { tweak });

        await service.ApplyAsync(new[] { tweak }, Log);

        var journal = Path.Combine(_dataDir, "journal.json");
        File.Delete(journal);
        File.Delete(journal + ".bak");

        var restarted = CreateService(new[] { tweak });
        var revert = await restarted.RevertAsync(new[] { tweak }, Log);

        Assert.Equal(1, revert.Reverted);
        Assert.False(restarted.IsApplied(tweak.Id));
    }

    [Fact]
    public async Task AlreadyAppliedTweakIsNotAppliedTwice()
    {
        var tweak = TestCatalog.RegistryTweak(TestCatalog.NewRegistryPath());
        var service = CreateService(new[] { tweak });

        var first = await service.ApplyAsync(new[] { tweak }, Log);
        var second = await service.ApplyAsync(new[] { tweak }, Log);

        Assert.Equal(1, first.Applied);
        Assert.Equal(0, second.Applied);
        Assert.Equal(1, second.Skipped);
    }

    [Fact]
    public async Task NotAppliedTweakIsSkippedOnRevert()
    {
        var tweak = TestCatalog.Command();
        var service = CreateService(new[] { tweak });

        var revert = await service.RevertAsync(new[] { tweak }, Log);

        Assert.Equal(0, revert.Reverted);
        Assert.Equal(1, revert.Skipped);
    }

    [Fact]
    public async Task AppliedTweaksListsCatalogItemsForSupportReport()
    {
        var registry = TestCatalog.RegistryTweak(TestCatalog.NewRegistryPath());
        var command = TestCatalog.Command();
        var service = CreateService(new[] { registry, command });

        await service.ApplyAsync(new[] { registry }, Log);

        var applied = service.AppliedTweaks();

        Assert.Single(applied);
        Assert.Equal(registry.Id, applied[0].Id);
        Assert.Equal(registry.Name, applied[0].Name);
    }
}
