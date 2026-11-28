namespace BarsTune.Models;

public sealed record ProgramDef(string Name, string WingetId, string Description, string Icon);

public sealed class AppItem : ObservableObject
{
    private bool _isSelected;
    private bool _isInstalled;
    private string _status = "";

    public AppItem(ProgramDef def) => Def = def;

    public ProgramDef Def { get; }
    public string Name => Def.Name;
    public string Description => Def.Description;
    public string WingetId => Def.WingetId;
    public bool HasIcon => !string.IsNullOrWhiteSpace(Def.Icon);
    public string IconSource => HasIcon
        ? $"pack://application:,,,/Assets/icons/{Def.Icon}.png"
        : "";

    public string Initials => string.Concat(
        Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Take(2)
            .Select(part => char.ToUpperInvariant(part[0])));

    public bool IsInstalled
    {
        get => _isInstalled;
        set
        {
            if (Set(ref _isInstalled, value))
                Raise(nameof(CanSelect));
        }
    }

    public bool CanSelect => !IsInstalled;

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
