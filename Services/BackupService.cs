using System.Diagnostics;
using System.IO;
using System.Text;
using BarsTune.Models;

namespace BarsTune.Services;

/// <summary>
/// Быстрая резервная копия перед применением твиков:
/// выгружает затронутые ключи реестра в .reg и копирует журнал отката в Документы.
/// </summary>
public sealed class BackupService
{
    public string BaseDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "BarsTune");

    public string LastBackupDirectory { get; private set; } = "";

    public string CreateBackup(IReadOnlyCollection<Tweak> tweaks, string modeName)
    {
        var baseName = Path.Combine(BaseDirectory, $"backup-{DateTime.Now:yyyy-MM-dd-HHmmss}");
        var directory = baseName;
        for (var i = 2; Directory.Exists(directory); i++)
            directory = $"{baseName}-{i}";

        Directory.CreateDirectory(directory);

        var keys = tweaks
            .SelectMany(t => t.Apply)
            .Where(a => string.Equals(a.Type, "registry", StringComparison.OrdinalIgnoreCase))
            .Select(a => a.Path ?? "")
            .Where(path => path.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var exported = new List<string>();
        var missing = new List<string>();
        foreach (var key in keys)
        {
            var file = Path.Combine(directory, Sanitize(key) + ".reg");
            if (ExportKey(key, file))
                exported.Add(key);
            else
                missing.Add(key);
        }

        var info = new StringBuilder();
        info.AppendLine("BarsTune — быстрая резервная копия");
        info.AppendLine($"Режим:    {modeName}");
        info.AppendLine($"Дата:     {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        info.AppendLine($"Компьютер: {Environment.MachineName}");
        info.AppendLine();
        info.AppendLine("Твики:");
        foreach (var tweak in tweaks)
            info.AppendLine($"  - {tweak.Name} ({tweak.Id})");
        info.AppendLine();
        info.AppendLine($"Выгружено ключей: {exported.Count} из {keys.Count}.");
        info.AppendLine("Файлы .reg содержат прежние значения ключей реестра.");
        info.AppendLine("Чтобы вернуть значение вручную — двойной клик по нужному .reg.");

        if (missing.Count > 0)
        {
            info.AppendLine();
            info.AppendLine("Не выгружены (ключа ещё не было — после применения его нужно удалить):");
            foreach (var key in missing)
                info.AppendLine($"  - {key}");
        }

        File.WriteAllText(Path.Combine(directory, "info.txt"), info.ToString(), Encoding.UTF8);

        var journal = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BarsTune",
            "journal.json");

        if (File.Exists(journal))
            File.Copy(journal, Path.Combine(directory, "journal-before.json"), overwrite: true);

        LastBackupDirectory = directory;
        return directory;
    }

    /// <summary>Кладёт актуальный журнал в уже созданную папку резервной копии.</summary>
    public void CopyJournalTo(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return;

        var journal = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BarsTune",
            "journal.json");

        try
        {
            if (File.Exists(journal))
                File.Copy(journal, Path.Combine(directory, "journal.json"), overwrite: true);
        }
        catch
        {
            // журнал уже есть в резервной копии как journal-before.json
        }
    }

    private static string Sanitize(string key) =>
        key.Replace('\\', '_').Replace(':', '_').Replace('/', '_').Replace(' ', '_');

    /// <summary>Список резервных копий, отсортированный от новых к старым.</summary>
    public IReadOnlyList<BackupInfo> ListBackups()
    {
        var list = new List<BackupInfo>();
        if (!Directory.Exists(BaseDirectory))
            return list;

        try
        {
            foreach (var directory in Directory.EnumerateDirectories(BaseDirectory, "backup-*"))
            {
                try
                {
                    var created = Directory.GetCreationTime(directory);
                    var mode = "—";

                    var info = Path.Combine(directory, "info.txt");
                    if (File.Exists(info))
                    {
                        foreach (var line in File.ReadLines(info))
                        {
                            if (line.StartsWith("Режим:", StringComparison.Ordinal))
                                mode = line["Режим:".Length..].Trim();
                            else if (line.StartsWith("Дата:", StringComparison.Ordinal) &&
                                     DateTime.TryParse(line["Дата:".Length..].Trim(), out var date))
                                created = date;
                        }
                    }

                    var regs = Directory.GetFiles(directory, "*.reg");
                    long bytes = 0;
                    foreach (var reg in regs)
                    {
                        try { bytes += new FileInfo(reg).Length; }
                        catch { }
                    }

                    list.Add(new BackupInfo
                    {
                        Directory = directory,
                        Created = created,
                        Mode = string.IsNullOrWhiteSpace(mode) ? "—" : mode,
                        RegistryFiles = regs.Length,
                        Bytes = bytes
                    });
                }
                catch
                {
                    // папку могли удалить прямо во время обхода
                }
            }
        }
        catch
        {
            // нет доступа к Документам
        }

        return list.OrderByDescending(b => b.Created).ToList();
    }

    /// <summary>Импортирует все .reg из резервной копии. Возвращает число успешных и неудачных файлов.</summary>
    public async Task<(int Ok, int Failed)> RestoreRegistryAsync(
        string directory,
        Action<string> log,
        CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(directory))
        {
            log("Папка резервной копии не найдена.");
            return (0, 0);
        }

        var files = Directory.GetFiles(directory, "*.reg");
        var ok = 0;
        var failed = 0;

        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var psi = new ProcessStartInfo("reg.exe", $"import \"{file}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };

                using var process = Process.Start(psi);
                if (process is null)
                {
                    failed++;
                    log($"  {Path.GetFileName(file)}: не удалось запустить reg.exe");
                    continue;
                }

                var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
                var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
                await process.WaitForExitAsync(cancellationToken);
                var output = ((await stdout) + (await stderr)).Trim();

                if (process.ExitCode == 0)
                {
                    ok++;
                }
                else
                {
                    failed++;
                    var reason = string.IsNullOrWhiteSpace(output) ? $"код {process.ExitCode}" : output;
                    log($"  {Path.GetFileName(file)}: {reason}");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                log($"  {Path.GetFileName(file)}: {ex.Message}");
            }
        }

        log($"Импорт реестра: успешно {ok}, с ошибками {failed}.");
        return (ok, failed);
    }

    private static bool ExportKey(string key, string file)
    {
        try
        {
            var psi = new ProcessStartInfo("reg.exe", $"export \"{key}\" \"{file}\" /y")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var process = Process.Start(psi);
            if (process is null)
                return false;

            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit(15000);
            return process.HasExited && process.ExitCode == 0 && File.Exists(file);
        }
        catch
        {
            // ключ мог ещё не существовать — пропускаем
            return false;
        }
    }
}
