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
        "Всё из Нормального + службы, гибернация, UTC и режим максимальной производительности.",
        Normal.TweakIds
            .Concat(new[]
            {
                "xbox-services",
                "remote-registry",
                "fax",
                "hibernation",
                "utc-time",
                "max-performance"
            })
            .ToArray());

    public static IReadOnlyList<TweakMode> All { get; } = new[] { Light, Normal, Max };

    public static TweakMode Get(string? id) =>
        All.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)) ?? Light;
}
