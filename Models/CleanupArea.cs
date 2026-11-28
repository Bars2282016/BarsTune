namespace BarsTune.Models;

public sealed class CleanupArea : ObservableObject
{
    private bool _isSelected;
    private long _size;
    private string _status = "";

    public CleanupArea(string id, string name, string description)
    {
        Id = id;
        Name = name;
        Description = description;
    }

    public string Id { get; }
    public string Name { get; }
    public string Description { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    public long Size
    {
        get => _size;
        set
        {
            if (Set(ref _size, value)) Raise(nameof(SizeText));
        }
    }

    public string SizeText => _size <= 0 ? "—" : FormatSize(_size);

    public string Status
    {
        get => _status;
        set => Set(ref _status, value);
    }

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 Б";
        string[] units = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value:0.#} {units[unit]}";
    }
}
