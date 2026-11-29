namespace BarsTune.Models;

public sealed class TweakItem : ObservableObject
{
    private bool _isSelected;
    private string _status = "";

    public TweakItem(Tweak tweak) => Tweak = tweak;

    public Tweak Tweak { get; }

    public string Name => Tweak.Name;
    public string Description => Tweak.Description;
    public string Category => Tweak.Category;
    public string Risk => Tweak.Irreversible ? "high" : Tweak.Risk;

    public string RiskLabel => Tweak.Irreversible
        ? "Необратимо"
        : Tweak.Risk switch
        {
            "high" => "Высокий риск",
            "medium" => "Средний риск",
            _ => "Безопасно"
        };

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    public string Status
    {
        get => _status;
        set => Set(ref _status, value);
    }
}
