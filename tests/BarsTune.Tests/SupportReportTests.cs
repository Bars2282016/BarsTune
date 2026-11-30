using BarsTune.Models;
using BarsTune.Services;

namespace BarsTune.Tests;

/// <summary>Отчёт для GitHub: версия Windows и применённые твики подставляются сами.</summary>
public sealed class SupportReportTests
{
    private static Tweak Tweak(string id, string name) => new()
    {
        Id = id,
        Name = name,
        Category = "Тест",
        Apply = { new TweakAction { Type = "command", Command = "cmd /c exit 0" } }
    };

    [Fact]
    public void ReportContainsSystemAndAppliedTweaks()
    {
        var body = SupportReport.Build(
            appVersion: "0.2.0",
            windowsName: "Windows 11 Pro 24H2 (сборка 26100.1)",
            architecture: "X64",
            framework: ".NET 10.0.4",
            isAdministrator: true,
            hasBattery: true,
            appliedTweaks: new[]
            {
                Tweak("telemetry", "Отключить телеметрию"),
                Tweak("cortana-remove", "Удалить Cortana")
            },
            journalExists: true);

        Assert.Contains("BarsTune: 0.2.0", body);
        Assert.Contains("Windows 11 Pro 24H2", body);
        Assert.Contains("Права администратора: да", body);
        Assert.Contains("Ноутбук (есть батарея): да", body);
        Assert.Contains("Журнал отката: есть", body);
        Assert.Contains("Применённые твики (2):", body);
        Assert.Contains("Отключить телеметрию (telemetry)", body);
        Assert.Contains("Удалить Cortana (cortana-remove)", body);
        Assert.Contains("Что случилось:", body);
    }

    [Fact]
    public void EmptyReportSaysNoTweaksInsteadOfBlankSection()
    {
        var body = SupportReport.Build(
            appVersion: "0.2.0",
            windowsName: "Windows 10 Pro",
            architecture: "X64",
            framework: ".NET 10.0.4",
            isAdministrator: false,
            hasBattery: false,
            appliedTweaks: Array.Empty<Tweak>(),
            journalExists: false);

        Assert.Contains("Применённые твики (0):", body);
        Assert.Contains("- нет", body);
        Assert.Contains("Права администратора: нет", body);
        Assert.Contains("Журнал отката: нет", body);
    }

    [Fact]
    public void ProtectionStatusWithoutAdminIsUnknown()
    {
        // В тестах приложение запускается без администратора; на машине
        // с админскими правами проверка честно вернёт реальное состояние.
        if (DiagnosticsService.IsAdministrator())
            return;

        var status = new SystemProtectionService().GetStatus();

        Assert.False(status.Known);
    }
}
