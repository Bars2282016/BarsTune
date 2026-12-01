namespace BarsTune.Services;

public sealed record TweakMode(
    string Id,
    string Name,
    string Short,
    string Description,
    IReadOnlyList<string> TweakIds)
{
    public int Count => TweakIds.Count;
}

/// <summary>Счётчики режима: применено, не применилось и осталось.
/// Упавший твик не считается ожидающим, иначе кнопка «Применить» предлагала
/// бы вечно повторять одну и ту же ошибку.</summary>
public readonly record struct ModeCounts(int Total, int Applied, int Failed, int Pending)
{
    public bool CanApply => Pending > 0;
    public bool CanRevert => Applied > 0;

    public string ApplyLabel => Pending > 0
        ? "Применить"
        : Failed > 0
            ? $"{Failed} из {Total} не применилось"
            : "Уже применено";
}

public static class TweakModes
{
    public static readonly TweakMode Light = new(
        "light",
        "Лайт",
        "Только безопасное",
        "Телеметрия, реклама, Cortana, Bing, виджеты и уведомления.",
        new[]
        {
            "telemetry",
            "ads",
            "activity-history",
            "consumer-features",
            "delivery-optimization",
            "cortana",
            "cortana-remove",
            "bing-search",
            "store-web-search",
            "widgets",
            "notifications"
        });

    public static readonly TweakMode Normal = new(
        "normal",
        "Нормальный",
        "Баланс",
        "Всё из Лайта + расширения файлов, Game DVR и фоновые приложения.",
        Light.TweakIds
            .Concat(new[] { "file-extensions", "game-dvr", "background-apps" })
            .ToArray());

    public static readonly TweakMode Max = new(
        "max",
        "Максимальный",
        "Всё сразу",
        "Всё из Нормального + службы, гибернация и режим максимальной производительности.",
        Normal.TweakIds
            .Concat(new[]
            {
                "xbox-services",
                "remote-registry",
                "fax",
                "hibernation",
                "max-performance"
            })
            .ToArray());

    public static IReadOnlyList<TweakMode> All { get; } = new[] { Light, Normal, Max };

    public static TweakMode Get(string? id) =>
        All.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Light;

    /// <summary>Считает состояние режима по применённым и упавшим твикам.</summary>
    public static ModeCounts Count(
        TweakMode mode,
        IReadOnlySet<string> applied,
        IReadOnlySet<string> failed)
    {
        var appliedCount = 0;
        var failedCount = 0;

        foreach (var id in mode.TweakIds)
        {
            if (applied.Contains(id))
                appliedCount++;
            else if (failed.Contains(id))
                failedCount++;
        }

        return new ModeCounts(
            mode.TweakIds.Count,
            appliedCount,
            failedCount,
            mode.TweakIds.Count - appliedCount - failedCount);
    }
}
