using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using BarsTune.Models;

namespace BarsTune.Services;

/// <summary>
/// Быстрая резервная копия перед применением твиков:
/// выгружает затронутые ключи реестра в .reg и копирует журнал отката в Документы.
/// </summary>
public sealed class BackupService
{
    private readonly string _baseDirectory;
    private readonly string _journalPath;

    public BackupService(string? baseDirectory = null, string? journalPath = null)
    {
        _baseDirectory = baseDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "BarsTune");
        _journalPath = journalPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BarsTune",
            "journal.json");
    }

    public string BaseDirectory => _baseDirectory;

    public string LastBackupDirectory { get; private set; } = "";

    public string CreateBackup(IReadOnlyCollection<Tweak> tweaks, string modeName)
    {
        var baseName = Path.Combine(BaseDirectory, $"backup-{DateTime.Now:yyyy-MM-dd-HHmmss}");
        var directory = baseName;
        for (var i = 2; Directory.Exists(directory); i++)
            directory = $"{baseName}-{i}";

        Directory.CreateDirectory(directory);

        // Службы живут в реестре, но действий типа registry у них нет —
        // без отдельной выгрузки HKLM\SYSTEM\...\Services\<имя> в копии
        // не осталось бы ничего, что можно вернуть вручную.
        var keys = tweaks
            .SelectMany(t => t.Apply)
            .Select(action => action.Type.ToLowerInvariant() switch
            {
                "registry" => action.Path,
                "service" when !string.IsNullOrWhiteSpace(action.Service) =>
                    $@"HKLM\SYSTEM\CurrentControlSet\Services\{action.Service}",
                _ => null
            })
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!)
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
        info.AppendLine($"Схема питания: {ReadPowerScheme()}");
        info.AppendLine();
        info.AppendLine("Твики:");
        foreach (var tweak in tweaks)
            info.AppendLine($"  - {tweak.Name} ({tweak.Id})");
        info.AppendLine();
        info.AppendLine($"Выгружено ключей: {exported.Count} из {keys.Count}.");
        info.AppendLine("Файлы .reg содержат прежние значения ключей реестра, включая ветки служб");
        info.AppendLine(@"HKLM\SYSTEM\CurrentControlSet\Services\<имя>.");
        info.AppendLine("Чтобы вернуть значение вручную — двойной клик по нужному .reg.");

        if (missing.Count > 0)
        {
            info.AppendLine();
            info.AppendLine("Не выгружены (ключа ещё не было — после применения его нужно удалить):");
            foreach (var key in missing)
                info.AppendLine($"  - {key}");
        }

        File.WriteAllText(Path.Combine(directory, "info.txt"), info.ToString(), Encoding.UTF8);

        if (File.Exists(_journalPath))
            File.Copy(_journalPath, Path.Combine(directory, "journal-before.json"), overwrite: true);

        LastBackupDirectory = directory;
        return directory;
    }

    /// <summary>Кладёт актуальный журнал в уже созданную папку резервной копии.</summary>
    public void CopyJournalTo(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return;

        try
        {
            if (File.Exists(_journalPath))
                File.Copy(_journalPath, Path.Combine(directory, "journal.json"), overwrite: true);
        }
        catch
        {
            // журнал уже есть в резервной копии как journal-before.json
        }
    }

    private static string Sanitize(string key) =>
        key.Replace('\\', '_').Replace(':', '_').Replace('/', '_').Replace(' ', '_');

    /// <summary>Текущая схема питания: GUID и название, для info.txt.</summary>
    private static string ReadPowerScheme()
    {
        // chcp 65001 — иначе кириллица названия схемы приходит в OEM-кодировке.
        var output = RunCapture("cmd.exe", "/c chcp 65001>nul & powercfg.exe /getactivescheme");
        if (string.IsNullOrWhiteSpace(output))
            return "не определена";

        var guid = Regex.Match(output,
            "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        if (!guid.Success)
            return output.Trim();

        var name = Regex.Match(output, @"\(([^)]+)\)");
        return name.Success ? $"{guid.Value} ({name.Groups[1].Value})" : guid.Value;
    }

    private static string RunCapture(string fileName, string arguments, int timeoutMs = 15000)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };

            using var process = Process.Start(psi);
            if (process is null)
                return "";

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return "";
            }

            return (stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult()).Trim();
        }
        catch
        {
            return "";
        }
    }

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
                WindowStyle = ProcessWindowStyle.Hidden
            };

            using var process = Process.Start(psi);
            if (process is null)
                return false;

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
