namespace BarsTune.Models;

/// <summary>Одна резервная копия из папки Документы\BarsTune.</summary>
public sealed class BackupInfo
{
    public string Directory { get; init; } = "";
    public DateTime Created { get; init; }
    public string Mode { get; init; } = "";
    public int RegistryFiles { get; init; }
    public long Bytes { get; init; }

    public string Title => $"{Created:dd.MM.yyyy HH:mm} · {Mode}";

    public string Details =>
        $"{RegistryFiles} файлов .reg · {CleanupArea.FormatSize(Bytes)}";
}
