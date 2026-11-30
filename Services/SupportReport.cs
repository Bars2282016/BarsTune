using System.Text;
using BarsTune.Models;

namespace BarsTune.Services;

/// <summary>
/// Текст обращения на GitHub. Вынесен отдельно, чтобы состав отчёта
/// можно было проверить тестами без окна и без системы.
/// </summary>
public static class SupportReport
{
    public static string Build(
        string appVersion,
        string windowsName,
        string architecture,
        string framework,
        bool isAdministrator,
        bool hasBattery,
        IReadOnlyList<Tweak> appliedTweaks,
        bool journalExists)
    {
        var body = new StringBuilder();

        body.AppendLine("Что случилось:");
        body.AppendLine("(опишите шаги: что нажали и что ожидали увидеть)");
        body.AppendLine();
        body.AppendLine("--- Сведения о системе ---");
        body.AppendLine($"BarsTune: {appVersion}");
        body.AppendLine($"Windows: {windowsName}");
        body.AppendLine($"Архитектура: {architecture}");
        body.AppendLine($"Среда выполнения: {framework}");
        body.AppendLine($"Права администратора: {(isAdministrator ? "да" : "нет")}");
        body.AppendLine($"Ноутбук (есть батарея): {(hasBattery ? "да" : "нет")}");
        body.AppendLine($"Журнал отката: {(journalExists ? "есть" : "нет")}");
        body.AppendLine();

        body.AppendLine($"Применённые твики ({appliedTweaks.Count}):");
        if (appliedTweaks.Count == 0)
        {
            body.AppendLine("- нет");
        }
        else
        {
            foreach (var tweak in appliedTweaks)
                body.AppendLine($"- {tweak.Name} ({tweak.Id})");
        }

        body.AppendLine();
        body.AppendLine("Сведения собраны автоматически. Личные файлы и ключи реестра в отчёт не попадают.");

        return body.ToString();
    }
}
