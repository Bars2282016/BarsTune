using System.IO;
using System.Security;
using BarsTune.Services;

namespace BarsTune.Tests;

/// <summary>Ошибки реестра должны быть понятными и с контекстом, а не сырым
/// текстом исключения Windows.</summary>
public sealed class RegistryErrorTests
{
    [Fact]
    public void AccessDeniedGetsRussianHint()
    {
        var error = TweakService.RegistryFailure(
            "записать значение",
            @"HKLM\SOFTWARE\Test",
            "Value",
            new UnauthorizedAccessException("Access is denied."));

        Assert.Contains("Не удалось записать значение", error.Message);
        Assert.Contains(@"HKLM\SOFTWARE\Test", error.Message);
        Assert.Contains("«Value»", error.Message);
        Assert.Contains("права администратора", error.Message);
        Assert.IsType<UnauthorizedAccessException>(error.InnerException);
    }

    [Fact]
    public void SecurityExceptionIsTreatedAsAccessDenied()
    {
        var error = TweakService.RegistryFailure(
            "открыть ключ", @"HKLM\SECURITY", null, new SecurityException("denied"));

        Assert.Contains("права администратора", error.Message);
        Assert.DoesNotContain("«", error.Message);
    }

    [Fact]
    public void BusyKeyAndBadNameHaveOwnText()
    {
        var busy = TweakService.RegistryFailure(
            "открыть ключ", @"HKCU\Software\Test", null, new IOException("sharing violation"));
        var badName = TweakService.RegistryFailure(
            "записать значение", @"HKCU\Software\Test", "x", new ArgumentException("too long"));

        Assert.Contains("занят другим процессом", busy.Message);
        Assert.Contains("Недопустимое имя", badName.Message);
    }

    [Fact]
    public void UnknownErrorKeepsOriginalMessage()
    {
        var error = TweakService.RegistryFailure(
            "открыть ключ", @"HKCU\Software\Test", null,
            new InvalidOperationException("странная ошибка"));

        Assert.Contains("странная ошибка", error.Message);
    }

    [Fact]
    public async Task FailedSetValueIsReportedWithContextInsteadOfRawException()
    {
        var path = TestCatalog.NewRegistryPath();
        var tweak = TestCatalog.RegistryTweak(path, "test-long-name");
        // Имя значения длиннее 16 383 символов — реестр откажет независимо
        // от прав, поэтому тест одинаково работает и с администратором.
        tweak.Apply[0].Name = new string('a', 20000);

        var dataDir = Path.Combine(Path.GetTempPath(), "bt-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDir);
        try
        {
            var log = new List<string>();
            var service = new TweakService(dataDir, new[] { tweak });

            var result = await service.ApplyAsync(new[] { tweak }, log.Add);

            Assert.Equal(0, result.Applied);
            var line = Assert.Single(log, l => l.Contains("ошибка:"));
            Assert.Contains("Не удалось записать значение", line);
            Assert.Contains(path, line);
            Assert.Contains("Недопустимое имя", line);
        }
        finally
        {
            TestCatalog.CleanupRegistry();
            try { Directory.Delete(dataDir, recursive: true); } catch { }
        }
    }
}
