using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using BarsTune.Models;

namespace BarsTune.Services;

public sealed record ApplyResult(int Applied, int Skipped);

public sealed record RevertResult(int Reverted, int Skipped);

public sealed class TweakService
{
    private const string JournalFileName = "journal.json";
    private const string AppliedFileName = "applied.json";
    private readonly string _journalPath;
    private readonly string _appliedPath;
    private readonly IReadOnlyList<Tweak>? _catalogOverride;
    private readonly IReadOnlyList<Tweak> _catalog;
    private readonly HashSet<string> _irreversible;
    private readonly HashSet<string> _journalBased;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<JournalEntry> _journal;
    private HashSet<string> _applied;
    private bool _journalRecovered;
    private bool _seedAppliedFromJournal;

    public TweakService(string? dataDirectory = null, IReadOnlyList<Tweak>? catalog = null)
    {
        _catalogOverride = catalog;
        var dir = dataDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BarsTune");
        Directory.CreateDirectory(dir);
        _journalPath = Path.Combine(dir, JournalFileName);
        _appliedPath = Path.Combine(dir, AppliedFileName);
        _journal = LoadJournal();
        _applied = LoadApplied();
        _catalog = LoadCatalog();
        _irreversible = _catalog
            .Where(t => t.Irreversible)
            .Select(t => t.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Твики с действиями реестра/служб/схемы питания хранят прежние
        // значения только в журнале — для них его потеря критична.
        _journalBased = _catalog
            .Where(t => t.Apply.Any(a => !string.Equals(a.Type, "command", StringComparison.OrdinalIgnoreCase)))
            .Select(t => t.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        SeedAppliedFromJournal();
    }

    public string JournalPath => _journalPath;

    /// <summary>Твик уже применён и не требует повторного прогона.</summary>
    public bool IsApplied(string tweakId) => _applied.Contains(tweakId);

    /// <summary>Есть что откатывать: твик применён или для него остались
    /// записи журнала после частичного применения. Если журнал потерян,
    /// RevertAsync сам объяснит это пользователю.</summary>
    public bool HasRevertData(string tweakId) =>
        _applied.Contains(tweakId) ||
        _journal.Any(e => string.Equals(e.TweakId, tweakId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Применённые твики из каталога — для отчёта об ошибке.</summary>
    public IReadOnlyList<Tweak> AppliedTweaks() =>
        _catalog
            .Where(t => _applied.Contains(t.Id))
            .OrderBy(t => t.Category, StringComparer.CurrentCulture)
            .ThenBy(t => t.Name, StringComparer.CurrentCulture)
            .ToList();

    public IReadOnlyList<Tweak> LoadCatalog() => _catalogOverride ?? LoadEmbeddedCatalog();

    private static IReadOnlyList<Tweak> LoadEmbeddedCatalog()
    {
        var assembly = typeof(TweakService).Assembly;
        using var stream = assembly.GetManifestResourceStream("BarsTune.Data.tweaks.json")
            ?? throw new InvalidOperationException("Не найден встроенный каталог твиков.");
        var catalog = JsonSerializer.Deserialize<Catalog>(stream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        return catalog?.Tweaks ?? new List<Tweak>();
    }

    public async Task<ApplyResult> ApplyAsync(IEnumerable<Tweak> tweaks, Action<string> log)
    {
        await _gate.WaitAsync();
        try
        {
            var applied = 0;
            var skipped = 0;
            foreach (var tweak in tweaks)
            {
                log($"→ {tweak.Name}");

                if (_applied.Contains(tweak.Id))
                {
                    skipped++;
                    log("   уже применено — пропущено");
                    continue;
                }

                if (tweak.Irreversible)
                    log("   внимание: действие необратимо");

                var allOk = true;
                foreach (var action in tweak.Apply)
                {
                    try
                    {
                        await ExecuteAsync(action, tweak.Id, log, isRevert: false);
                    }
                    catch (Exception ex)
                    {
                        allOk = false;
                        log($"   ошибка: {ex.Message}");
                    }
                }

                if (allOk)
                {
                    applied++;
                    _applied.Add(tweak.Id);
                    SaveApplied();
                    log("   применено");
                }
            }

            SaveJournal();
            SaveApplied();
            return new ApplyResult(applied, skipped);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<RevertResult> RevertAsync(IEnumerable<Tweak> tweaks, Action<string> log)
    {
        await _gate.WaitAsync();
        try
        {
            // Если applied.json непустой, а журнала нет, откат вернул бы
            // захардкоженные значения вместо прежних настроек пользователя.
            var lost = LostJournalTweaks();
            if (lost.Count > 0)
                throw new InvalidOperationException(
                    "Журнал изменений повреждён или отсутствует, поэтому откат заблокирован: " +
                    "иначе вернулись бы значения по умолчанию вместо ваших. " +
                    $"Затронуты: {string.Join(", ", lost.Select(DisplayName))}. " +
                    "Восстановите реестр из резервной копии в Документах\\BarsTune.");

            if (_journalRecovered)
                log("   журнал восстановлен из journal.json.bak");

            var reverted = 0;
            var skipped = 0;
            foreach (var tweak in tweaks)
            {
                log($"← {tweak.Name}");
                var entries = _journal
                    .Where(e => e.TweakId == tweak.Id)
                    .Reverse()
                    .ToList();

                // Откат никогда не применявшегося твика менял бы настройки
                // на «значения по умолчанию» без ведома пользователя.
                if (entries.Count == 0 && !_applied.Contains(tweak.Id))
                {
                    skipped++;
                    log("   не применялся — пропущено");
                    continue;
                }

                // Необратимые действия (удаление Cortana) нельзя вернуть:
                // не выдаём «откат выполнен» и не убираем твик из applied.json.
                if (tweak.Irreversible)
                {
                    skipped++;
                    log("   необратимо — пропущено (вернуть нельзя)");
                    continue;
                }

                var allOk = true;
                var restored = new List<JournalEntry>();
                if (entries.Count > 0)
                {
                    foreach (var entry in entries)
                    {
                        try
                        {
                            RestoreEntry(entry);
                            restored.Add(entry);
                        }
                        catch (Exception ex)
                        {
                            allOk = false;
                            log($"   ошибка отката: {ex.Message}");
                        }
                    }
                }
                else
                {
                    foreach (var action in tweak.Revert)
                    {
                        try
                        {
                            await ExecuteAsync(action, tweak.Id, log, isRevert: true);
                        }
                        catch (Exception ex)
                        {
                            allOk = false;
                            log($"   ошибка отката: {ex.Message}");
                        }
                    }
                }

                if (allOk)
                {
                    reverted++;
                    // Сначала снимаем отметку «применён»: если запись журнала
                    // не сохранится, при следующем запуске твик не будет
                    // выглядеть применённым без данных для отката.
                    _applied.Remove(tweak.Id);
                    SaveApplied();

                    if (entries.Count > 0)
                    {
                        _journal.RemoveAll(restored.Contains);
                        SaveJournal();
                    }

                    log("   откат выполнен");
                }
                else if (restored.Count > 0)
                {
                    // Удаляем только успешно восстановленные записи, чтобы
                    // неудачный откат можно было повторить.
                    _journal.RemoveAll(restored.Contains);
                    SaveJournal();
                }
            }

            SaveJournal();
            SaveApplied();
            return new RevertResult(reverted, skipped);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task ExecuteAsync(TweakAction action, string tweakId, Action<string> log, bool isRevert)
    {
        switch (action.Type.ToLowerInvariant())
        {
            case "registry":
                ApplyRegistry(action, tweakId, isRevert);
                break;

            case "service":
                ApplyService(action, tweakId, isRevert, log);
                break;

            case "command":
                await RunCommandAsync(action.Command ?? "", log);
                break;

            case "powerplan":
                ApplyPowerPlan(action, tweakId, isRevert, log);
                break;

            default:
                throw new InvalidOperationException($"Неизвестный тип действия: {action.Type}");
        }
    }

    private void ApplyRegistry(TweakAction action, string tweakId, bool isRevert)
    {
        if (string.IsNullOrWhiteSpace(action.Path))
            throw new InvalidOperationException("Не указан путь реестра.");

        var (root, subKey) = SplitRegistryPath(action.Path);
        var valueName = action.Name ?? "";

        using var baseKey = RegistryKey.OpenBaseKey(root, RegistryView.Registry64);

        if (action.Delete)
        {
            using var key = OpenKey(baseKey, subKey, action.Path);

            // Удаление тоже меняет систему: без записи в журнал откат
            // не смог бы вернуть удалённое значение.
            if (!isRevert && !HasJournalEntry(tweakId, "registry", action.Path, valueName, null))
            {
                var existed = false;
                object? oldValue = null;
                string? oldKind = null;

                if (key is not null)
                {
                    var names = key.GetValueNames();
                    existed = names.Any(n => string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase));
                    if (existed)
                    {
                        oldValue = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                        oldKind = key.GetValueKind(valueName).ToString();
                    }
                }

                _journal.Add(new JournalEntry
                {
                    TweakId = tweakId,
                    Type = "registry",
                    Path = action.Path,
                    Name = valueName,
                    Existed = existed,
                    Kind = oldKind,
                    OldValue = ToInvariant(oldValue),
                    At = DateTime.Now
                });
                SaveJournal();
            }

            if (key is not null)
            {
                try
                {
                    key.DeleteValue(valueName, throwOnMissingValue: false);
                }
                catch (Exception ex)
                {
                    throw RegistryFailure("удалить значение", action.Path, valueName, ex);
                }
            }
            return;
        }

        using var target = OpenOrCreateKey(baseKey, subKey, action.Path);

        if (!isRevert)
        {
            var names = target.GetValueNames();
            var existed = names.Any(n => string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase));
            object? oldValue = null;
            string? oldKind = null;

            if (existed)
            {
                oldValue = target.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                oldKind = target.GetValueKind(valueName).ToString();
            }

            if (!HasJournalEntry(tweakId, "registry", action.Path, valueName, null))
            {
                _journal.Add(new JournalEntry
                {
                    TweakId = tweakId,
                    Type = "registry",
                    Path = action.Path,
                    Name = valueName,
                    Existed = existed,
                    Kind = oldKind,
                    OldValue = ToInvariant(oldValue),
                    At = DateTime.Now
                });
                SaveJournal();
            }
        }

        var kind = ParseKind(action.Kind);
        var value = ParseValue(action.Kind, action.Value);
        try
        {
            SetRegistryValue(target, valueName, value, kind, action.Path);
        }
        catch (InvalidOperationException ex) when (!string.IsNullOrWhiteSpace(action.Hint))
        {
            throw new InvalidOperationException($"{ex.Message} {action.Hint}", ex);
        }
    }

    private void ApplyService(TweakAction action, string tweakId, bool isRevert, Action<string> log)
    {
        var service = action.Service;
        if (string.IsNullOrWhiteSpace(service))
            throw new InvalidOperationException("Не указано имя службы.");

        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        var keyPath = $@"HKLM\SYSTEM\CurrentControlSet\Services\{service}";
        using var key = OpenKey(baseKey, $@"SYSTEM\CurrentControlSet\Services\{service}", keyPath)
            ?? throw new InvalidOperationException($"Служба «{service}» не найдена.");

        var oldStart = key.GetValue("Start") is int value ? value : (int?)null;

        if (!isRevert)
        {
            if (!HasJournalEntry(tweakId, "service", null, null, service))
            {
                _journal.Add(new JournalEntry
                {
                    TweakId = tweakId,
                    Type = "service",
                    Service = service,
                    OldStart = oldStart,
                    At = DateTime.Now
                });
                SaveJournal();
            }

            RunProcess("sc.exe", $"stop \"{service}\"", log, ignoreErrors: true);
            SetRegistryValue(key, "Start", StartToValue(action.Start), RegistryValueKind.DWord, keyPath);
        }
        else
        {
            var target = oldStart ?? StartToValue(action.Start);
            SetRegistryValue(key, "Start", target, RegistryValueKind.DWord, keyPath);
            if (target <= 3)
                RunProcess("sc.exe", $"start \"{service}\"", log, ignoreErrors: true);
        }
    }

    private void ApplyPowerPlan(TweakAction action, string tweakId, bool isRevert, Action<string> log)
    {
        if (!isRevert && !HasJournalEntry(tweakId, "powerplan", null, null, null))
        {
            _journal.Add(new JournalEntry
            {
                TweakId = tweakId,
                Type = "powerplan",
                OldPlan = GetActivePlanGuid(),
                At = DateTime.Now
            });
            SaveJournal();
        }

        var target = string.Equals(action.Value, "ultimate", StringComparison.OrdinalIgnoreCase)
            ? EnsureUltimatePlan(log)
            : action.Value ?? "";

        if (string.IsNullOrWhiteSpace(target))
            throw new InvalidOperationException("Не удалось определить схему питания.");

        var (code, output) = RunCapture("powercfg.exe", $"/setactive {target}");
        if (code != 0)
            throw new InvalidOperationException($"powercfg не применил схему {target}: {output.Trim()}");

        log($"   схема питания: {target}");
    }

    private static readonly Regex PlanGuidRegex = new(
        "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.Compiled);

    private static string EnsureUltimatePlan(Action<string> log)
    {
        const string ultimate = "e9a42b02-d5df-448d-aa00-03f14749eb61";
        const string high = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

        var (_, list) = RunCapture("powercfg.exe", "/list");

        foreach (var line in list.Split('\n'))
        {
            var match = PlanGuidRegex.Match(line);
            if (!match.Success)
                continue;

            var name = line.ToLowerInvariant();
            if (name.Contains("ultimate performance") ||
                (name.Contains("максимальн") && name.Contains("производительн")))
                return match.Value;
        }

        if (list.Contains(ultimate, StringComparison.OrdinalIgnoreCase))
            return ultimate;

        var (code, output) = RunCapture("powercfg.exe", $"-duplicatescheme {ultimate}");
        if (code == 0)
        {
            var match = PlanGuidRegex.Match(output);
            if (match.Success)
            {
                log("   создана схема «Максимальная производительность»");
                return match.Value;
            }
        }

        log("   схема Ultimate Performance недоступна — включаю «Высокая производительность»");
        return high;
    }

    private static string GetActivePlanGuid()
    {
        var (_, output) = RunCapture("powercfg.exe", "/getactivescheme");
        var match = PlanGuidRegex.Match(output);
        return match.Success ? match.Value : "";
    }

    private static (int Code, string Output) RunCapture(string fileName, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            try
            {
                var oem = System.Text.Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
                psi.StandardOutputEncoding = oem;
                psi.StandardErrorEncoding = oem;
            }
            catch
            {
                // если кодировка недоступна, остаётся кодировка по умолчанию
            }

            using var process = Process.Start(psi);
            if (process is null)
                return (-1, "");

            // Читаем оба потока одновременно, иначе переполненный stderr
            // блокирует дочерний процесс и WaitForExit зависает.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            var exited = process.WaitForExit(15000);
            if (!exited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }

            var output = stdoutTask.GetAwaiter().GetResult() + stderrTask.GetAwaiter().GetResult();
            return (exited ? process.ExitCode : -1, output);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private void RestoreEntry(JournalEntry entry)
    {
        switch (entry.Type)
        {
            case "registry":
            {
                var (root, subKey) = SplitRegistryPath(entry.Path);
                using var baseKey = RegistryKey.OpenBaseKey(root, RegistryView.Registry64);
                using var key = OpenOrCreateKey(baseKey, subKey, entry.Path);

                if (entry.Existed)
                {
                    var kind = ParseKind(entry.Kind);
                    SetRegistryValue(key, entry.Name, ParseValue(entry.Kind, entry.OldValue), kind, entry.Path);
                }
                else
                {
                    try
                    {
                        key.DeleteValue(entry.Name, throwOnMissingValue: false);
                    }
                    catch (Exception ex)
                    {
                        throw RegistryFailure("удалить значение", entry.Path, entry.Name, ex);
                    }
                }
                break;
            }

            case "service":
            {
                if (string.IsNullOrWhiteSpace(entry.Service) || entry.OldStart is null)
                    break;

                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                var keyPath = $@"HKLM\SYSTEM\CurrentControlSet\Services\{entry.Service}";
                using var key = OpenKey(baseKey, $@"SYSTEM\CurrentControlSet\Services\{entry.Service}", keyPath);
                if (key is null) break;

                SetRegistryValue(key, "Start", entry.OldStart.Value, RegistryValueKind.DWord, keyPath);
                if (entry.OldStart.Value <= 3)
                    RunProcess("sc.exe", $"start \"{entry.Service}\"", _ => { }, ignoreErrors: true);
                break;
            }

            case "powerplan":
            {
                if (!string.IsNullOrWhiteSpace(entry.OldPlan))
                    RunCapture("powercfg.exe", $"/setactive {entry.OldPlan}");
                break;
            }
        }
    }

    /// <summary>Открывает существующий ключ для записи; отказ доступа и другие
    /// системные ошибки превращаются в понятный текст, а не всплывают наружу.</summary>
    private static RegistryKey? OpenKey(RegistryKey baseKey, string subKey, string path)
    {
        try
        {
            return baseKey.OpenSubKey(subKey, writable: true);
        }
        catch (Exception ex)
        {
            throw RegistryFailure("открыть ключ", path, null, ex);
        }
    }

    /// <summary>Создаёт ключ (или открывает существующий) с той же обработкой ошибок.</summary>
    private static RegistryKey OpenOrCreateKey(RegistryKey baseKey, string subKey, string path)
    {
        RegistryKey? key;
        try
        {
            key = baseKey.CreateSubKey(subKey, writable: true);
        }
        catch (Exception ex)
        {
            throw RegistryFailure("открыть ключ", path, null, ex);
        }

        return key ?? throw new InvalidOperationException($"Не удалось открыть ключ {path}.");
    }

    private static void SetRegistryValue(
        RegistryKey key, string valueName, object value, RegistryValueKind kind, string path)
    {
        try
        {
            // Windows 11 защищает часть параметров от записи (UCPD), даже
            // если значение уже такое, как нужно. Не трогаем его зря —
            // совпадение считается успехом.
            if (RegistryValueEquals(key, valueName, value, kind))
                return;

            key.SetValue(valueName, value, kind);
        }
        catch (Exception ex)
        {
            throw RegistryFailure("записать значение", path, valueName, ex);
        }
    }

    private static bool RegistryValueEquals(
        RegistryKey key, string valueName, object value, RegistryValueKind kind)
    {
        try
        {
            var names = key.GetValueNames();
            if (!names.Any(n => string.Equals(n, valueName, StringComparison.OrdinalIgnoreCase)))
                return false;

            if (key.GetValueKind(valueName) != kind)
                return false;

            var current = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            return (current, value) switch
            {
                (int left, int right) => left == right,
                (long left, long right) => left == right,
                (string left, string right) => string.Equals(left, right, StringComparison.Ordinal),
                (byte[] left, byte[] right) => left.AsSpan().SequenceEqual(right),
                (string[] left, string[] right) => left.SequenceEqual(right, StringComparer.Ordinal),
                _ => false
            };
        }
        catch
        {
            // не смогли прочитать — пусть запись попробует и объяснит ошибку
            return false;
        }
    }

    /// <summary>Понятная ошибка вместо сырого исключения Windows: что именно
    /// не удалось, где и что с этим делать.</summary>
    internal static InvalidOperationException RegistryFailure(
        string action, string path, string? valueName, Exception ex)
    {
        var target = string.IsNullOrWhiteSpace(valueName)
            ? path
            : $"{path} → «{valueName}»";

        var reason = ex switch
        {
            UnauthorizedAccessException or SecurityException =>
                DescribeAccessDenied(path),
            IOException =>
                "Ключ занят другим процессом — закройте его и повторите.",
            ArgumentException =>
                "Недопустимое имя значения или путь реестра.",
            _ => ex.Message
        };

        return new InvalidOperationException($"Не удалось {action}: {target}. {reason}", ex);
    }

    /// <summary>Отличает запрет на весь ключ (владелец/ACL) от запрета
    /// конкретного значения: UCPD и политики Windows блокируют запись,
    /// хотя сам ключ открывается на запись.</summary>
    private static string DescribeAccessDenied(string path)
    {
        var writable = CanOpenForWrite(path);
        if (writable == true)
        {
            return "Ключ доступен для записи, но Windows запретила изменить именно это значение. " +
                   "Скорее всего, параметр защищён системой (UCPD) или политикой — " +
                   "измените его вручную.";
        }

        if (writable == false)
        {
            var owner = TryGetOwner(path);
            var ownerText = string.IsNullOrWhiteSpace(owner)
                ? ""
                : $" Владелец ключа: {owner}.";
            return "У текущего пользователя нет права записи в этот ключ." + ownerText +
                   " Возможно, нужны права администратора. BarsTune не меняет владельца " +
                   "и права автоматически — восстановите права на ключ вручную.";
        }

        return "Нужны права администратора или ключ защищён системой.";
    }

    /// <summary>true — ключ открывается с правом записи, false — доступ
    /// запрещён, null — проверить не удалось (например, ключа нет).</summary>
    private static bool? CanOpenForWrite(string path)
    {
        try
        {
            var (root, subKey) = SplitRegistryPath(path);
            using var baseKey = RegistryKey.OpenBaseKey(root, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(
                subKey,
                RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.SetValue);
            return key is null ? null : true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (SecurityException)
        {
            return false;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetOwner(string path)
    {
        try
        {
            var (root, subKey) = SplitRegistryPath(path);
            using var baseKey = RegistryKey.OpenBaseKey(root, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(
                subKey,
                RegistryKeyPermissionCheck.ReadSubTree,
                RegistryRights.ReadPermissions);
            if (key is null)
                return null;

            var owner = key.GetAccessControl(AccessControlSections.Owner)
                .GetOwner(typeof(NTAccount));
            return owner?.Value;
        }
        catch
        {
            return null;
        }
    }

    private bool HasJournalEntry(string tweakId, string type, string? path, string? name, string? service)
        => _journal.Any(e =>
            e.TweakId == tweakId &&
            e.Type == type &&
            e.Path == (path ?? "") &&
            e.Name == (name ?? "") &&
            e.Service == (service ?? ""));

    /// <summary>applied.json содержит твики, которые хранят прежние значения
    /// в журнале, но записей для них нет — журнал потерян или восстановлен
    /// из неполной копии, откат недостоверен.</summary>
    private List<string> LostJournalTweaks()
    {
        if (_applied.Count == 0)
            return new List<string>();

        var withEntries = _journal
            .Select(e => e.TweakId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return _applied
            .Where(id => _journalBased.Contains(id) && !withEntries.Contains(id))
            .ToList();
    }

    private string DisplayName(string tweakId) =>
        _catalog.FirstOrDefault(t => string.Equals(t.Id, tweakId, StringComparison.OrdinalIgnoreCase))?.Name
        ?? tweakId;

    private static (RegistryHive Root, string SubKey) SplitRegistryPath(string path)
    {
        var index = path.IndexOf('\\');
        var rootName = index < 0 ? path : path[..index];
        var subKey = index < 0 ? "" : path[(index + 1)..];

        var root = rootName.ToUpperInvariant() switch
        {
            "HKLM" or "HKEY_LOCAL_MACHINE" => RegistryHive.LocalMachine,
            "HKCU" or "HKEY_CURRENT_USER" => RegistryHive.CurrentUser,
            "HKCR" or "HKEY_CLASSES_ROOT" => RegistryHive.ClassesRoot,
            "HKU" or "HKEY_USERS" => RegistryHive.Users,
            _ => throw new InvalidOperationException($"Неизвестная ветка реестра: {rootName}")
        };

        return (root, subKey);
    }

    private static RegistryValueKind ParseKind(string? kind) => kind?.ToLowerInvariant() switch
    {
        "dword" => RegistryValueKind.DWord,
        "qword" => RegistryValueKind.QWord,
        "binary" => RegistryValueKind.Binary,
        "multistring" => RegistryValueKind.MultiString,
        "expandstring" => RegistryValueKind.ExpandString,
        _ => RegistryValueKind.String
    };

    private static object ParseValue(string? kind, string? value)
    {
        switch (kind?.ToLowerInvariant())
        {
            case "dword":
                return unchecked((int)long.Parse(value ?? "0", CultureInfo.InvariantCulture));
            case "qword":
                return long.Parse(value ?? "0", CultureInfo.InvariantCulture);
            case "binary":
                return Convert.FromBase64String(value ?? "");
            case "multistring":
                return (value ?? "").Split('\n');
            default:
                return value ?? "";
        }
    }

    private static string? ToInvariant(object? value) => value switch
    {
        null => null,
        byte[] bytes => Convert.ToBase64String(bytes),
        string[] lines => string.Join("\n", lines),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()
    };

    private static int StartToValue(string? start) => start?.ToLowerInvariant() switch
    {
        "boot" => 0,
        "system" => 1,
        "automatic" or "auto" => 2,
        "disabled" => 4,
        _ => 3
    };

    private static async Task RunCommandAsync(string command, Action<string> log)
    {
        if (string.IsNullOrWhiteSpace(command))
            return;

        var psi = new ProcessStartInfo("cmd.exe", "/c " + command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Не удалось запустить команду.");

        var finished = await Task.Run(() => process.WaitForExit(60000));
        if (!finished)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"Команда не завершилась за 60 секунд: {command}");
        }

        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Команда вернула код {process.ExitCode}: {command}");

        log($"   выполнено: {command}");
    }

    private static void RunProcess(string fileName, string arguments, Action<string> log, bool ignoreErrors)
    {
        try
        {
            var psi = new ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using var process = Process.Start(psi);
            process?.WaitForExit(15000);
            if (!ignoreErrors && process is { ExitCode: not 0 })
                log($"   предупреждение: {fileName} {arguments} → код {process.ExitCode}");
        }
        catch (Exception ex)
        {
            if (!ignoreErrors)
                log($"   предупреждение: {ex.Message}");
        }
    }

    private List<JournalEntry> LoadJournal()
    {
        var journal = TryLoadJournal(_journalPath);
        if (journal is not null)
            return journal;

        // Основной файл повреждён — атомарная запись оставила предыдущую
        // версию в .bak. Без этой попытки откат блокировался бы зря.
        var backupPath = _journalPath + ".bak";
        var backup = TryLoadJournal(backupPath);
        if (backup is null || backup.Count == 0)
            return new List<JournalEntry>();

        _journalRecovered = true;
        try { File.Copy(backupPath, _journalPath, overwrite: true); }
        catch { /* починить файл не удалось — работаем с копией в памяти */ }
        return backup;
    }

    /// <summary>null — файл есть, но прочитать его не удалось (повреждён).</summary>
    private static List<JournalEntry>? TryLoadJournal(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new List<JournalEntry>();

            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            return JsonSerializer.Deserialize<List<JournalEntry>>(json);
        }
        catch
        {
            return null;
        }
    }

    private void SaveJournal()
    {
        var json = JsonSerializer.Serialize(_journal, new JsonSerializerOptions
        {
            WriteIndented = true
        });
        WriteAtomic(_journalPath, json);
    }

    /// <summary>Атомарная запись: сначала .tmp, затем подмена файла с .bak.
    /// Так обрыв питания не оставляет пустой журнал.</summary>
    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        var bak = path + ".bak";
        File.WriteAllText(tmp, content, new UTF8Encoding(false));

        try
        {
            if (File.Exists(path))
                File.Replace(tmp, path, bak, ignoreMetadataErrors: true);
            else
                File.Move(tmp, path);
        }
        catch
        {
            File.Move(tmp, path, overwrite: true);
        }
    }

    /// <summary>Считает уже применёнными твики, для которых есть записи в журнале
    /// (обновление со старой версии, где applied.json ещё не существовал).</summary>
    private void SeedAppliedFromJournal()
    {
        // Только миграция со старой версии, где applied.json ещё не было.
        // Если файл существует, отсутствие в нём твика означает, что твик
        // не применился (например, упал), и сеять его из журнала нельзя.
        if (!_seedAppliedFromJournal || _journal.Count == 0 || _applied.Count > 0)
            return;

        var journalIds = _journal
            .Select(e => e.TweakId)
            .Where(id => !string.IsNullOrEmpty(id) && !_applied.Contains(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (journalIds.Count == 0)
            return;

        foreach (var id in journalIds)
            _applied.Add(id);

        try { SaveApplied(); }
        catch { /* при старте не критично: applied пересоберётся из журнала */ }
    }

    private HashSet<string> LoadApplied()
    {
        var applied = TryLoadApplied(_appliedPath);
        if (applied is not null)
            return applied;

        // Атомарная запись оставила предыдущую версию в .bak. Если основной
        // файл повреждён, берём её, а не пытаемся угадать по журналу.
        var backupPath = _appliedPath + ".bak";
        var backup = TryLoadApplied(backupPath);
        if (backup is not null)
        {
            try { File.Copy(backupPath, _appliedPath, overwrite: true); }
            catch { /* работаем с копией в памяти */ }
            return backup;
        }

        // Файла ещё нет (обновление со старой версии) или он не читается:
        // только здесь можно восстановить отметки по журналу.
        _seedAppliedFromJournal = true;
        return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>null — файла нет или он не читается.</summary>
    private static HashSet<string>? TryLoadApplied(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            var json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            var ids = JsonSerializer.Deserialize<List<string>>(json);
            return new HashSet<string>(ids ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return null;
        }
    }

    private void SaveApplied()
    {
        var json = JsonSerializer.Serialize(_applied, new JsonSerializerOptions
        {
            WriteIndented = true
        });
        WriteAtomic(_appliedPath, json);
    }

    private sealed class Catalog
    {
        public List<Tweak> Tweaks { get; set; } = new();
    }

    private sealed class JournalEntry
    {
        public string TweakId { get; set; } = "";
        public string Type { get; set; } = "";
        public string Path { get; set; } = "";
        public string Name { get; set; } = "";
        public bool Existed { get; set; }
        public string? Kind { get; set; }
        public string? OldValue { get; set; }
        public string? Service { get; set; }
        public int? OldStart { get; set; }
        public string? OldPlan { get; set; }
        public DateTime At { get; set; }
    }
}
