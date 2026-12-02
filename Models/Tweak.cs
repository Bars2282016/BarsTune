namespace BarsTune.Models;

public sealed class Tweak
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "";
    public string Risk { get; set; } = "low";
    /// <summary>Действие нельзя вернуть (например, удаление пакета Cortana).</summary>
    public bool Irreversible { get; set; }
    public List<TweakAction> Apply { get; set; } = new();
    public List<TweakAction> Revert { get; set; } = new();
}

public sealed class TweakAction
{
    /// <summary>registry | service | command</summary>
    public string Type { get; set; } = "registry";

    public string? Path { get; set; }
    public string? Name { get; set; }
    public string? Kind { get; set; }
    public string? Value { get; set; }
    public bool Delete { get; set; }

    public string? Service { get; set; }
    public string? Start { get; set; }

    public string? Command { get; set; }

    /// <summary>Подсказка для ошибки: что сделать вручную, если Windows
    /// защищает это значение от изменения программами.</summary>
    public string? Hint { get; set; }
}
