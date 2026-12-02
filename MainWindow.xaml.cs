using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using BarsTune.Models;
using BarsTune.Services;

namespace BarsTune;

public partial class MainWindow : Window
{
    private readonly TweakService _tweakService = new();
    private readonly CleanupService _cleanupService = new();
    private readonly ProgramService _programService = new();
    private readonly DiagnosticsService _diagnosticsService = new();
    private readonly RepairService _repairService = new();
    private readonly BackupService _backupService = new();
    private readonly SystemProtectionService _protectionService = new();
    private readonly UpdateService _updateService = new();

    private readonly HashSet<string> _failedTweaks = new(StringComparer.OrdinalIgnoreCase);
    private string _modeId = "light";
    private bool _tweaksBusy;
    private bool _repairBusy;
    private bool _cleanupBusy;
    private bool _programsBusy;
    private bool _programsCheckBusy;

    private bool IsBusy =>
        _tweaksBusy || _repairBusy || _cleanupBusy || _programsBusy || _protectionBusy;

    /// <summary>Не даёт запустить вторую операцию поверх текущей: иначе
    /// очистка, восстановление и твики могут одновременно менять систему.</summary>
    private bool RejectIfBusy()
    {
        if (!IsBusy)
            return false;

        SetStatus("Дождитесь завершения текущей операции");
        return true;
    }

    private readonly ObservableCollection<TweakItem> _tweaks = new();
    private readonly ObservableCollection<AppItem> _programs = new();
    private readonly ObservableCollection<CleanupArea> _cleanupAreas = new();
    private readonly ObservableCollection<BackupInfo> _backups = new();
    private readonly HashSet<int> _shownPages = new();
    private CancellationTokenSource? _repairCts;
    private DateTime _lastCleanupAnalysis = DateTime.MinValue;
    private SystemProtectionStatus? _protectionStatus;
    private bool _protectionBannerHidden;
    private bool _protectionBusy;
    private string? _updateUrl;

    public MainWindow()
    {
        InitializeComponent();

        AdminBadge.Text = DiagnosticsService.IsAdministrator()
            ? "Администратор: да"
            : "Администратор: нет";

        LoadTweaks();
        LoadPrograms();
        LoadCleanupAreas();

        BackupsList.ItemsSource = _backups;
        RefreshBackups();
        UpdateGlobalProgress();
        RefreshModeButtons();

        ModeMaxWarningText.Text = DiagnosticsService.HasBattery()
            ? "Максимальный режим отключает энергосбережение. На ноутбуке это повышает нагрев корпуса и заметно сокращает время работы от батареи."
            : "Максимальный режим отключает энергосбережение и может повысить нагрев. На ноутбуке время работы от батареи заметно сократится.";

        SetStatus($"Готово · твиков: {_tweaks.Count} · программ: {_programs.Count}");
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _ = CheckProtectionAsync();
        _ = CheckUpdatesAsync();
        await RefreshInstalledProgramsAsync();
    }

    // ---------- Проверка обновлений ----------

    private async Task CheckUpdatesAsync()
    {
        var update = await _updateService.GetLatestAsync(AppVersion);
        if (update is null)
            return;

        _updateUrl = update.Url;
        UpdateTitle.Text = $"Доступна BarsTune {update.Version}";
        UpdateText.Text =
            $"У вас установлена {AppVersion}. Новая версия лежит на GitHub — скачайте её вручную, " +
            "автоматической загрузки нет.";
        UpdateBanner.Visibility = Visibility.Visible;
    }

    private void OpenUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_updateUrl))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(_updateUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "BarsTune", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void HideUpdateBanner_Click(object sender, RoutedEventArgs e)
        => UpdateBanner.Visibility = Visibility.Collapsed;

    // ---------- Защита системы ----------

    private async Task CheckProtectionAsync()
    {
        try
        {
            _protectionStatus = await Task.Run(_protectionService.GetStatus);
        }
        catch
        {
            _protectionStatus = SystemProtectionStatus.Unknown;
        }

        UpdateProtectionBanner();
        UpdateHelpProtection();
    }

    private void UpdateProtectionBanner()
    {
        if (ProtectionBanner is null)
            return;

        var status = _protectionStatus;
        if (_protectionBannerHidden || status is null || !status.Known)
        {
            ProtectionBanner.Visibility = Visibility.Collapsed;
            return;
        }

        if (status.Enabled && status.RestorePoints > 0)
        {
            ProtectionBanner.Visibility = Visibility.Collapsed;
            return;
        }

        ProtectionBanner.Visibility = Visibility.Visible;

        if (!status.Enabled)
        {
            ProtectionTitle.Text = "Защита системы выключена";
            ProtectionText.Text =
                "Точки восстановления Windows не создаются. BarsTune может включить защиту и создать точку — " +
                "это займёт до минуты. Без неё откат возможен только из резервной копии в Документах.";
            ProtectionActionButton.Content = "Включить защиту";
            ProtectionActionButton.Tag = "enable";
        }
        else
        {
            ProtectionTitle.Text = "Точек восстановления пока нет";
            ProtectionText.Text =
                "Защита системы включена, но точек ещё нет. Создайте точку до применения твиков — " +
                "иначе откат возможен только из резервной копии в Документах.";
            ProtectionActionButton.Content = "Создать точку";
            ProtectionActionButton.Tag = "create";
        }
    }

    private void UpdateHelpProtection()
    {
        if (HelpProtectionText is null)
            return;

        HelpProtectionText.Text = _protectionStatus switch
        {
            null => "Состояние защиты системы пока не проверено.",
            { Known: false } => "Не удалось проверить защиту системы — нужны права администратора.",
            { Enabled: false } => "Защита системы выключена: точки восстановления не создаются. " +
                                 "Включите её кнопкой «Создать точку» — BarsTune включит защиту и создаст точку.",
            { RestorePoints: 0 } => "Защита системы включена, но точек восстановления ещё нет.",
            _ => $"Защита системы включена, точек восстановления: {_protectionStatus!.RestorePoints}."
        };
    }

    private void ShowRestorePointFailure()
    {
        _protectionBannerHidden = false;
        ProtectionBanner.Visibility = Visibility.Visible;
        ProtectionTitle.Text = "Точка восстановления не создана";
        ProtectionText.Text =
            "Твики применены, но точку восстановления Windows создать не удалось. " +
            "Откат возможен из резервной копии в Документах; проверьте защиту системы.";
        ProtectionActionButton.Content = "Проверить защиту";
        ProtectionActionButton.Tag = "check";
    }

    private void HideProtectionBanner_Click(object sender, RoutedEventArgs e)
    {
        _protectionBannerHidden = true;
        ProtectionBanner.Visibility = Visibility.Collapsed;
    }

    private async void ProtectionAction_Click(object sender, RoutedEventArgs e)
    {
        if (RejectIfBusy())
            return;

        var action = (sender as FrameworkElement)?.Tag as string ?? "check";
        var button = sender as Button;

        _protectionBusy = true;
        if (button is not null)
            button.IsEnabled = false;

        ShowProgress();

        try
        {
            if (action == "check")
            {
                // повторная проверка выполнится в finally
                return;
            }

            SetStatus(action == "enable"
                ? "Включаю защиту системы..."
                : "Создаю точку восстановления...");

            if (action == "enable")
            {
                var enabled = await Task.Run(() => _protectionService.EnableAsync(_ => { }));
                if (!enabled)
                {
                    MessageBox.Show(this,
                        "Не удалось включить защиту системы автоматически.\n\n" +
                        "Включите вручную: Панель управления → Система → Защита системы → " +
                        "выберите диск C: → «Настроить» → «Включить защиту системы».",
                        "BarsTune", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }

            var result = await _repairService.CreateRestorePointAsync(
                $"BarsTune — точка перед изменениями — {DateTime.Now:yyyy-MM-dd HH:mm}",
                _ => { });

            var text = result.Created
                ? "Защита системы включена, точка восстановления создана."
                : "Защита системы включена, но точку восстановления создать не удалось.\n\n" +
                  "Проверьте защиту системы вручную: Панель управления → Система → Защита системы.";

            if (!result.Created && action != "enable")
                text = "Точку восстановления создать не удалось.\n\n" +
                       "Проверьте, включена ли защита системы: Панель управления → Система → Защита системы.";

            MessageBox.Show(this, text, "BarsTune", MessageBoxButton.OK,
                result.Created ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "BarsTune", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _protectionBusy = false;
            if (button is not null)
                button.IsEnabled = true;

            HideProgress();
            SetStatus("Готово");
            await CheckProtectionAsync();
        }
    }

    private async void CheckProtection_Click(object sender, RoutedEventArgs e)
        => await CheckProtectionAsync();

    private void ShowProgress() => GlobalProgress.Visibility = Visibility.Visible;

    private void HideProgress()
    {
        GlobalProgress.Visibility = Visibility.Collapsed;
        UpdateGlobalProgress();
    }

    private void UpdateGlobalProgress()
    {
        if (GlobalProgress is not null)
            GlobalProgress.Visibility = IsBusy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadTweaks()
    {
        foreach (var tweak in _tweakService.LoadCatalog())
        {
            var item = new TweakItem(tweak);
            if (_tweakService.IsApplied(tweak.Id))
                item.Status = AppliedStatus(tweak);
            _tweaks.Add(item);
        }

        var view = CollectionViewSource.GetDefaultView(_tweaks);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(TweakItem.Category)));
        TweaksList.ItemsSource = view;

        ModeLightCount.Text = $"{CountMode(TweakModes.Light)} твиков";
        ModeNormalCount.Text = $"{CountMode(TweakModes.Normal)} твиков";
        ModeMaxCount.Text = $"{CountMode(TweakModes.Max)} твиков";
    }

    private int CountMode(TweakMode mode) =>
        _tweaks.Count(t => mode.TweakIds.Contains(t.Tweak.Id));

    private static string AppliedStatus(Tweak tweak) =>
        tweak.Irreversible ? "применено — необратимо" : "применено";

    private void LoadPrograms()
    {
        foreach (var def in ProgramService.Catalog)
            _programs.Add(new AppItem(def));

        ProgramList.ItemsSource = _programs;
    }

    private void LoadCleanupAreas()
    {
        foreach (var area in CleanupService.CreateAreas())
            _cleanupAreas.Add(area);

        CleanupList.ItemsSource = _cleanupAreas;
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private void SetTweakButtonsEnabled(bool enabled)
    {
        ApplyModeButton.IsEnabled = enabled;
        ModeRevertButton.IsEnabled = enabled;
        ApplyTweaksButton.IsEnabled = enabled;
        RevertTweaksButton.IsEnabled = enabled;
        RevertAllButton.IsEnabled = enabled;
    }

    /// <summary>«Применить» активна, только если у выбранного режима есть
    /// неприменённые твики. После применения кнопка гаснет и подписывается
    /// «Уже применено», поэтому один и тот же режим нельзя включить дважды.</summary>
    private void RefreshModeButtons()
    {
        if (ApplyModeButton is null || ModeRevertButton is null || RevertAllButton is null)
            return;

        var mode = TweakModes.Get(_modeId);
        var applied = mode.TweakIds
            .Where(_tweakService.IsApplied)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var counts = TweakModes.Count(mode, applied, _failedTweaks);

        if (IsBusy)
        {
            ApplyModeButton.IsEnabled = false;
            ModeRevertButton.IsEnabled = false;
            RevertAllButton.IsEnabled = false;
            return;
        }

        ApplyModeButton.IsEnabled = counts.CanApply;
        ApplyModeButton.Content = counts.ApplyLabel;
        ModeRevertButton.IsEnabled = counts.CanRevert;
        RevertAllButton.IsEnabled = _tweaks.Any(t => _tweakService.HasRevertData(t.Tweak.Id));
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!IsBusy)
            return;

        var answer = MessageBox.Show(this,
            "Операция ещё выполняется. Если закрыть приложение сейчас, часть изменений может не попасть в журнал отката.\n\nЗакрыть?",
            "BarsTune", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes)
            e.Cancel = true;
    }

    // ---------- Навигация ----------

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string tag } || !int.TryParse(tag, out var index))
            return;

        if (PageDiag is null || PageRepair is null || PageTweaks is null ||
            PagePrograms is null || PageHelp is null)
            return;

        FrameworkElement[] pages = { PageDiag, PageRepair, PageTweaks, PagePrograms, PageHelp };
        for (var i = 0; i < pages.Length; i++)
            pages[i].Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;

        // при первом показе страницы возвращаем прокрутку наверх,
        // иначе WPF может подтянуть в вид случайный элемент
        if (pages[index] is ScrollViewer viewer && _shownPages.Add(index))
            Dispatcher.BeginInvoke(new Action(viewer.ScrollToTop),
                System.Windows.Threading.DispatcherPriority.Loaded);

        if (index == 3 && IsLoaded)
            _ = RefreshInstalledProgramsAsync();

        if (index == 1 && IsLoaded)
        {
            RefreshBackups();
            _ = AutoAnalyzeCleanupAsync();
        }
    }

    // ---------- Режимы ----------

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { Tag: string id })
        {
            _modeId = id;
            if (ModeStatus is not null)
                ModeStatus.Text = "";
            if (ModeMaxWarning is not null)
                ModeMaxWarning.Visibility = id == "max" ? Visibility.Visible : Visibility.Collapsed;
            RefreshModeButtons();
        }
    }

    private List<TweakItem> SelectModeTweaks(TweakMode mode) =>
        _tweaks.Where(t => mode.TweakIds.Contains(t.Tweak.Id)).ToList();

    private async void ApplyMode_Click(object sender, RoutedEventArgs e)
    {
        if (RejectIfBusy())
            return;

        var mode = TweakModes.Get(_modeId);
        var selected = SelectModeTweaks(mode);

        if (selected.Count == 0)
        {
            MessageBox.Show(this, "Для этого режима не найдено ни одного твика.", "BarsTune",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var appliedBefore = selected.Count(t => _tweakService.IsApplied(t.Tweak.Id));
        var pending = selected
            .Where(t => !_tweakService.IsApplied(t.Tweak.Id) && !_failedTweaks.Contains(t.Tweak.Id))
            .ToList();
        var failedBefore = selected.Count - appliedBefore - pending.Count;

        if (pending.Count == 0)
        {
            if (failedBefore > 0)
            {
                ModeStatus.Text =
                    $"Режим «{mode.Name}»: {failedBefore} из {selected.Count} не применилось";
                MessageBox.Show(this,
                    $"Режим «{mode.Name}»: {failedBefore} из {selected.Count} твиков не применилось.\n\n" +
                    "Повторное применение режима их не исправит. Отметьте нужный твик в списке " +
                    "и нажмите «Применить выбранные», чтобы попробовать ещё раз.",
                    "BarsTune", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            ModeStatus.Text = $"Режим «{mode.Name}» уже применён — повторять нечего";
            MessageBox.Show(this,
                $"Все твики режима «{mode.Name}» уже применены ({appliedBefore}) — повторять нечего.\n\n" +
                "Чтобы применить заново, сначала нажмите «Откатить».",
                "BarsTune", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var alreadyLine = appliedBefore > 0
            ? $"\nУже применено ранее: {appliedBefore} — их пропущу."
            : "";
        var failedLine = failedBefore > 0
            ? $"\nНе применилось ранее: {failedBefore} — их пропущу, повторите вручную."
            : "";

        var irreversible = pending
            .Where(t => t.Tweak.Irreversible)
            .Select(t => t.Tweak.Name)
            .ToList();
        var irreversibleLine = irreversible.Count > 0
            ? $"\n\nНеобратимо: {string.Join(", ", irreversible)} — вернуть не получится."
            : "";

        var heatLine = mode.Id == "max"
            ? "\n\nВнимание: максимальный режим отключает энергосбережение. На ноутбуке это заметно повышает нагрев и расход батареи."
            : "";
        var protectionLine = _protectionStatus is { Known: true, Enabled: false }
            ? "\n\nЗащита системы выключена — точка восстановления может не создаться. Останется резервная копия в Документах."
            : "\n\nСначала будет создана быстрая резервная копия в Документах и точка восстановления Windows.";

        var answer = MessageBox.Show(this,
            $"Применить режим «{mode.Name}»?\n\n" +
            $"{mode.Description}\n\n" +
            $"Будет применено: {pending.Count} из {selected.Count}.{alreadyLine}{failedLine}{irreversibleLine}" +
            heatLine + protectionLine,
            "BarsTune", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
            return;

        ApplyModeButton.IsEnabled = false;
        _tweaksBusy = true;
        SetTweakButtonsEnabled(false);
        ShowProgress();
        TweakLog.Clear();
        TweakLogPanel.Visibility = Visibility.Visible;
        ModeStatus.Text = "Создаю резервную копию...";
        var applyStarted = false;

        try
        {
            var tweaks = pending.Select(t => t.Tweak).ToList();

            var backupDir = await Task.Run(() => _backupService.CreateBackup(tweaks, mode.Name));
            AppendLog(TweakLog, $"Резервная копия: {backupDir}");
            RefreshBackups();

            AppendLog(TweakLog, "Создаю точку восстановления Windows (до минуты)...");
            ModeStatus.Text = "Создаю точку восстановления Windows...";

            var restore = await _repairService.CreateRestorePointAsync(
                $"BarsTune — {mode.Name} — {DateTime.Now:yyyy-MM-dd HH:mm}",
                message => AppendLog(TweakLog, message));

            AppendLog(TweakLog, restore.Created
                ? "Продолжаю с точкой восстановления и резервной копией."
                : "Продолжаю только с резервной копией — точка восстановления не создана.");

            if (!restore.Created)
                ShowRestorePointFailure();

            ModeStatus.Text = "Применяю твики...";
            applyStarted = true;
            var result = await Task.Run(() => _tweakService.ApplyAsync(
                tweaks,
                message => AppendLog(TweakLog, message)));

            _backupService.CopyJournalTo(backupDir);

            foreach (var item in selected)
            {
                var done = _tweakService.IsApplied(item.Tweak.Id);
                item.IsSelected = false;
                item.Status = done
                    ? (item.Tweak.Irreversible ? "применено — необратимо" : "применено")
                    : "не применено";

                if (!pending.Contains(item))
                    continue;

                if (done)
                    _failedTweaks.Remove(item.Tweak.Id);
                else
                    _failedTweaks.Add(item.Tweak.Id);
            }

            var failedTotal = failedBefore + pending.Count - result.Applied;
            var skippedText = appliedBefore > 0 ? $", уже было: {appliedBefore}" : "";
            var failedText = failedTotal > 0 ? $", не применилось: {failedTotal}" : "";
            var verb = failedTotal > 0 ? "применён частично" : "применён";
            var restoreSuffix = restore.Created ? "" : " · точка восстановления не создана";
            ModeStatus.Text =
                $"Режим «{mode.Name}»: {result.Applied} из {pending.Count}{skippedText}{failedText} · копия в Документах\\BarsTune{restoreSuffix}";
            SetStatus($"Режим «{mode.Name}» {verb}: {result.Applied} из {pending.Count}{skippedText}{failedText}{restoreSuffix}");
        }
        catch (Exception ex)
        {
            AppendLog(TweakLog, ex.ToString());
            ModeStatus.Text = "Ошибка применения";
        }
        finally
        {
            // Даже если исключение случилось вне цикла применения (копия,
            // журнал, точка восстановления), не оставляем пункты «в очереди».
            foreach (var item in selected)
            {
                if (_tweakService.IsApplied(item.Tweak.Id))
                {
                    item.Status = AppliedStatus(item.Tweak);
                    _failedTweaks.Remove(item.Tweak.Id);
                }
                else if (pending.Contains(item))
                {
                    item.Status = "не применено";
                    if (applyStarted)
                        _failedTweaks.Add(item.Tweak.Id);
                }
                else if (_failedTweaks.Contains(item.Tweak.Id))
                {
                    item.Status = "не применено";
                }

                item.IsSelected = false;
            }

            _tweaksBusy = false;
            SetTweakButtonsEnabled(true);
            RefreshModeButtons();
            HideProgress();
        }
    }

    private async void ModeRevert_Click(object sender, RoutedEventArgs e)
    {
        if (RejectIfBusy())
            return;

        var mode = TweakModes.Get(_modeId);
        var selected = SelectModeTweaks(mode);

        if (selected.Count == 0)
            return;

        // Частично применённый твик тоже можно откатить: для него есть
        // записи журнала, даже если в applied.json он не попал.
        var revertible = selected
            .Where(t => _tweakService.HasRevertData(t.Tweak.Id))
            .ToList();
        if (revertible.Count == 0)
        {
            ModeStatus.Text = $"Режим «{mode.Name}» не применялся — откатывать нечего";
            MessageBox.Show(this,
                $"Режим «{mode.Name}» не применялся — откатывать нечего.",
                "BarsTune", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var notAppliedCount = selected.Count - revertible.Count;
        var skipLine = notAppliedCount > 0
            ? $"\nНе применялось и будет пропущено: {notAppliedCount}."
            : "";

        var answer = MessageBox.Show(this,
            $"Откатить режим «{mode.Name}» ({revertible.Count} из {selected.Count} твиков)?{skipLine}\n\n" +
            "Значения реестра и служб будут возвращены по журналу.",
            "BarsTune", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
            return;

        TweakLog.Clear();
        TweakLogPanel.Visibility = Visibility.Visible;
        ModeStatus.Text = "Откат...";
        _tweaksBusy = true;
        SetTweakButtonsEnabled(false);
        ShowProgress();
        var wasRevertible = revertible
            .Select(t => t.Tweak.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var irreversibleCount = revertible.Count(t => t.Tweak.Irreversible);

        try
        {
            var result = await Task.Run(() => _tweakService.RevertAsync(
                selected.Select(t => t.Tweak),
                message => AppendLog(TweakLog, message)));

            var parts = new List<string>();
            if (notAppliedCount > 0) parts.Add($"не применялось: {notAppliedCount}");
            if (irreversibleCount > 0) parts.Add($"необратимо: {irreversibleCount}");
            var skippedText = parts.Count > 0 ? ", " + string.Join(", ", parts) : "";
            ModeStatus.Text = $"Откат режима «{mode.Name}»: {result.Reverted} из {selected.Count}{skippedText}";
            SetStatus($"Откат режима «{mode.Name}»: {result.Reverted} из {selected.Count}{skippedText}");
        }
        catch (Exception ex)
        {
            AppendLog(TweakLog, ex.ToString());
            ModeStatus.Text = "Ошибка отката";
            MessageBox.Show(this, ex.Message, "BarsTune", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            foreach (var item in selected)
            {
                item.Status = !wasRevertible.Contains(item.Tweak.Id)
                    ? "не применялось"
                    : item.Tweak.Irreversible
                        ? "необратимо"
                        : _tweakService.HasRevertData(item.Tweak.Id) ? "не откатилось" : "откат выполнен";
            }

            _failedTweaks.RemoveWhere(id =>
                wasRevertible.Contains(id) && !_tweakService.HasRevertData(id));
            _tweaksBusy = false;
            SetTweakButtonsEnabled(true);
            RefreshModeButtons();
            HideProgress();
        }
    }

    private static void AppendLog(TextBox box, string text)
    {
        var dispatcher = box.Dispatcher;
        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return;

        try
        {
            dispatcher.Invoke(() =>
            {
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return;

                box.AppendText(text + Environment.NewLine);
                box.ScrollToEnd();
            });
        }
        catch (TaskCanceledException)
        {
            // окно закрыли, пока дочерний процесс дописывал вывод
        }
        catch (InvalidOperationException)
        {
            // диспетчер уже завершился
        }
    }

    // ---------- Диагностика ----------

    private async void Diagnose_Click(object sender, RoutedEventArgs e)
    {
        DiagnoseButton.IsEnabled = false;
        DiagnoseLog.Clear();
        DiagnoseLog.Text = "Проверка системы..." + Environment.NewLine;
        DiagnoseLogPanel.Visibility = Visibility.Visible;
        DiagnoseHint.Visibility = Visibility.Collapsed;
        SetStatus("Диагностика выполняется...");

        try
        {
            var report = await Task.Run(_diagnosticsService.BuildReport);
            DiagnoseLog.Text = report;
            SetStatus("Диагностика завершена");
        }
        catch (Exception ex)
        {
            DiagnoseLog.Text = ex.ToString();
            SetStatus("Ошибка диагностики");
        }
        finally
        {
            DiagnoseButton.IsEnabled = true;
            SaveReportButton.IsEnabled = !string.IsNullOrWhiteSpace(DiagnoseLog.Text);
        }
    }

    private void SaveReport_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(DiagnoseLog.Text))
        {
            MessageBox.Show(this, "Сначала выполните диагностику.", "BarsTune",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = "Текстовый файл (*.txt)|*.txt",
            FileName = $"BarsTune-{DateTime.Now:yyyy-MM-dd-HHmm}.txt"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            File.WriteAllText(dialog.FileName, DiagnoseLog.Text);
            SetStatus("Отчёт сохранён: " + dialog.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "BarsTune", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ---------- Облегчение ----------

    private void SelectAllTweaks_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _tweaks)
            item.IsSelected = true;
    }

    private void ClearTweaks_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _tweaks)
            item.IsSelected = false;
    }

    private async void ApplyTweaks_Click(object sender, RoutedEventArgs e)
    {
        if (RejectIfBusy())
            return;

        var checkedItems = _tweaks.Where(t => t.IsSelected).ToList();
        if (checkedItems.Count == 0)
        {
            MessageBox.Show(this, "Отметьте хотя бы один твик.", "BarsTune",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var selected = checkedItems.Where(t => !_tweakService.IsApplied(t.Tweak.Id)).ToList();
        var alreadyApplied = checkedItems.Count - selected.Count;

        if (selected.Count == 0)
        {
            foreach (var item in checkedItems)
                item.Status = "уже применено";

            TweakStatus.Text = $"Все выбранные твики уже применены ({alreadyApplied})";
            MessageBox.Show(this,
                (alreadyApplied == 1
                    ? "Выбранный твик уже применён — повторять нечего."
                    : $"Все выбранные твики ({alreadyApplied}) уже применены — повторять нечего.") +
                "\n\nЧтобы применить заново, сначала откатите их.",
                "BarsTune", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var alreadyLine = alreadyApplied > 0
            ? $"\nУже применено: {alreadyApplied} — их пропущу."
            : "";

        var irreversible = selected
            .Where(t => t.Tweak.Irreversible)
            .Select(t => t.Tweak.Name)
            .ToList();
        var irreversibleLine = irreversible.Count > 0
            ? $"\n\nНеобратимо: {string.Join(", ", irreversible)} — вернуть не получится."
            : "";

        var answer = MessageBox.Show(this,
            $"Применить выбранные твики ({selected.Count})?{alreadyLine}{irreversibleLine}\n\n" +
            "Перед изменениями будет создана быстрая резервная копия в Документах.\n" +
            "Точка восстановления Windows создаётся при применении режима, а не отдельных твиков.",
            "BarsTune", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
            return;

        ApplyTweaksButton.IsEnabled = false;
        _tweaksBusy = true;
        SetTweakButtonsEnabled(false);
        ShowProgress();
        TweakLog.Clear();
        TweakLogPanel.Visibility = Visibility.Visible;
        TweakStatus.Text = "Резервная копия...";
        foreach (var item in selected)
            item.Status = "в очереди";
        foreach (var item in checkedItems.Except(selected))
            item.Status = "уже применено";

        var attempted = selected
            .Select(t => t.Tweak.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var applyStarted = false;

        try
        {
            var tweaks = selected.Select(t => t.Tweak).ToList();
            var backupDir = await Task.Run(() => _backupService.CreateBackup(tweaks, "Выбранные твики"));
            AppendLog(TweakLog, $"Резервная копия: {backupDir}");
            RefreshBackups();

            TweakStatus.Text = "Выполняется...";
            applyStarted = true;
            var result = await Task.Run(() => _tweakService.ApplyAsync(
                tweaks,
                message => AppendLog(TweakLog, message)));

            _backupService.CopyJournalTo(backupDir);

            foreach (var item in checkedItems)
            {
                var done = _tweakService.IsApplied(item.Tweak.Id);
                item.Status = done
                    ? (item.Tweak.Irreversible ? "применено — необратимо" : "применено")
                    : "не применено";

                if (done)
                {
                    _failedTweaks.Remove(item.Tweak.Id);
                    item.IsSelected = false;
                }
                else if (attempted.Contains(item.Tweak.Id))
                {
                    _failedTweaks.Add(item.Tweak.Id);
                }
            }

            var failedCount = selected.Count - result.Applied;
            var skippedText = alreadyApplied > 0 ? $", уже было: {alreadyApplied}" : "";
            var failedText = failedCount > 0 ? $", не применилось: {failedCount}" : "";
            TweakStatus.Text = $"Применено: {result.Applied} из {selected.Count}{skippedText}{failedText}";
            SetStatus($"Твики применены: {result.Applied} из {selected.Count}{skippedText}{failedText}");
        }
        catch (Exception ex)
        {
            AppendLog(TweakLog, ex.ToString());
            TweakStatus.Text = "Ошибка";
        }
        finally
        {
            // Внешняя ошибка (резервная копия, запись журнала) не должна
            // оставлять выбранные пункты в состоянии «в очереди».
            foreach (var item in checkedItems)
            {
                if (_tweakService.IsApplied(item.Tweak.Id))
                {
                    item.Status = AppliedStatus(item.Tweak);
                    _failedTweaks.Remove(item.Tweak.Id);
                    item.IsSelected = false;
                }
                else if (attempted.Contains(item.Tweak.Id))
                {
                    item.Status = "не применено";
                    if (applyStarted)
                        _failedTweaks.Add(item.Tweak.Id);
                }
            }

            _tweaksBusy = false;
            SetTweakButtonsEnabled(true);
            RefreshModeButtons();
            HideProgress();
        }
    }

    private async void RevertTweaks_Click(object sender, RoutedEventArgs e)
    {
        if (RejectIfBusy())
            return;

        var checkedItems = _tweaks.Where(t => t.IsSelected).ToList();
        if (checkedItems.Count == 0)
        {
            MessageBox.Show(this, "Отметьте твики, которые нужно откатить.", "BarsTune",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Частично применённый твик (записи журнала есть, в applied.json нет)
        // тоже должен попадать в откат.
        var selected = checkedItems
            .Where(t => _tweakService.HasRevertData(t.Tweak.Id))
            .ToList();
        var neverApplied = checkedItems.Count - selected.Count;

        if (selected.Count == 0)
        {
            foreach (var item in checkedItems)
                item.Status = "не применялось";

            TweakStatus.Text = "Нечего откатывать";
            MessageBox.Show(this,
                "Выбранные твики не применялись — откатывать нечего.",
                "BarsTune", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var skipLine = neverApplied > 0
            ? $"\nНе применялось и будет пропущено: {neverApplied}."
            : "";
        var irreversible = selected
            .Where(t => t.Tweak.Irreversible)
            .Select(t => t.Tweak.Name)
            .ToList();
        var irreversibleLine = irreversible.Count > 0
            ? $"\nНеобратимо и останется как есть: {string.Join(", ", irreversible)}."
            : "";

        var answer = MessageBox.Show(this,
            $"Откатить выбранные твики ({selected.Count} из {checkedItems.Count})?{skipLine}{irreversibleLine}",
            "BarsTune", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
            return;

        TweakLog.Clear();
        TweakLogPanel.Visibility = Visibility.Visible;
        TweakStatus.Text = "Откат...";
        _tweaksBusy = true;
        SetTweakButtonsEnabled(false);
        ShowProgress();
        var wasRevertible = selected
            .Select(t => t.Tweak.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var irreversibleCount = selected.Count(t => t.Tweak.Irreversible);

        try
        {
            var result = await Task.Run(() => _tweakService.RevertAsync(
                selected.Select(t => t.Tweak),
                message => AppendLog(TweakLog, message)));

            var parts = new List<string>();
            if (neverApplied > 0) parts.Add($"не применялось: {neverApplied}");
            if (irreversibleCount > 0) parts.Add($"необратимо: {irreversibleCount}");
            var skippedText = parts.Count > 0 ? ", " + string.Join(", ", parts) : "";
            TweakStatus.Text = $"Откачено: {result.Reverted} из {selected.Count}{skippedText}";
            SetStatus($"Откат выполнен: {result.Reverted} из {selected.Count}{skippedText}");
        }
        catch (Exception ex)
        {
            AppendLog(TweakLog, ex.ToString());
            TweakStatus.Text = "Ошибка отката";
            MessageBox.Show(this, ex.Message, "BarsTune", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            foreach (var item in checkedItems)
            {
                item.Status = !wasRevertible.Contains(item.Tweak.Id)
                    ? "не применялось"
                    : item.Tweak.Irreversible
                        ? "необратимо"
                        : _tweakService.HasRevertData(item.Tweak.Id) ? "не откатилось" : "откат выполнен";
            }

            _failedTweaks.RemoveWhere(id =>
                wasRevertible.Contains(id) && !_tweakService.HasRevertData(id));
            _tweaksBusy = false;
            SetTweakButtonsEnabled(true);
            RefreshModeButtons();
            HideProgress();
        }
    }

    private async void RevertAllTweaks_Click(object sender, RoutedEventArgs e)
    {
        if (RejectIfBusy())
            return;

        var applied = _tweaks.Where(t => _tweakService.HasRevertData(t.Tweak.Id)).ToList();
        if (applied.Count == 0)
        {
            TweakStatus.Text = "Применённых твиков нет";
            MessageBox.Show(this, "Применённых твиков нет — откатывать нечего.", "BarsTune",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var irreversible = applied
            .Where(t => t.Tweak.Irreversible)
            .Select(t => t.Tweak.Name)
            .ToList();
        var irreversibleLine = irreversible.Count > 0
            ? $"\n\nНеобратимо и останется как есть: {string.Join(", ", irreversible)}."
            : "";

        var answer = MessageBox.Show(this,
            $"Откатить все применённые твики ({applied.Count})?\n\n" +
            $"Значения реестра и служб будут возвращены по журналу.{irreversibleLine}",
            "BarsTune", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
            return;

        TweakLog.Clear();
        TweakLogPanel.Visibility = Visibility.Visible;
        TweakStatus.Text = "Откат всех твиков...";
        _tweaksBusy = true;
        SetTweakButtonsEnabled(false);
        ShowProgress();

        try
        {
            var result = await Task.Run(() => _tweakService.RevertAsync(
                applied.Select(t => t.Tweak),
                message => AppendLog(TweakLog, message)));

            var irreversibleCount = applied.Count(t => t.Tweak.Irreversible);
            var skippedText = irreversibleCount > 0 ? $", необратимо: {irreversibleCount}" : "";
            TweakStatus.Text = $"Откачено: {result.Reverted} из {applied.Count}{skippedText}";
            SetStatus($"Откат всех твиков: {result.Reverted} из {applied.Count}{skippedText}");
        }
        catch (Exception ex)
        {
            AppendLog(TweakLog, ex.ToString());
            TweakStatus.Text = "Ошибка отката";
            SetStatus("Ошибка отката");
            MessageBox.Show(this, ex.Message, "BarsTune", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            foreach (var item in applied)
            {
                item.Status = item.Tweak.Irreversible
                    ? "необратимо"
                    : _tweakService.HasRevertData(item.Tweak.Id) ? "не откатилось" : "откат выполнен";
                item.IsSelected = false;
            }

            var revertedIds = applied
                .Where(t => !_tweakService.HasRevertData(t.Tweak.Id))
                .Select(t => t.Tweak.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _failedTweaks.RemoveWhere(revertedIds.Contains);

            _tweaksBusy = false;
            SetTweakButtonsEnabled(true);
            RefreshModeButtons();
            HideProgress();
        }
    }

    // ---------- Резервные копии ----------

    private void RefreshBackups_Click(object sender, RoutedEventArgs e) => RefreshBackups();

    private void RefreshBackups()
    {
        var selectedDirectory = (BackupsList.SelectedItem as BackupInfo)?.Directory;

        _backups.Clear();
        foreach (var backup in _backupService.ListBackups())
            _backups.Add(backup);

        var empty = _backups.Count == 0;
        BackupEmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        BackupsList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;

        if (selectedDirectory is not null)
            BackupsList.SelectedItem = _backups.FirstOrDefault(b => b.Directory == selectedDirectory);

        UpdateBackupButtons();
    }

    private void BackupsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdateBackupButtons();

    private void UpdateBackupButtons()
    {
        var hasSelection = BackupsList.SelectedItem is BackupInfo;
        OpenBackupButton.IsEnabled = hasSelection;
        RestoreBackupButton.IsEnabled = hasSelection;
    }

    private void OpenBackup_Click(object sender, RoutedEventArgs e)
    {
        if (BackupsList.SelectedItem is not BackupInfo backup)
            return;

        Process.Start(new ProcessStartInfo("explorer.exe", backup.Directory) { UseShellExecute = true });
    }

    private async void RestoreBackup_Click(object sender, RoutedEventArgs e)
    {
        if (BackupsList.SelectedItem is not BackupInfo backup)
            return;

        await RunRepairAsync(
            $"Восстановить реестр из копии от {backup.Created:dd.MM.yyyy HH:mm}?\n\n" +
            $"Файлов .reg: {backup.RegistryFiles}. Текущие значения затронутых ключей будут заменены прежними.",
            async (log, ct) =>
            {
                var (ok, failed) = await _backupService.RestoreRegistryAsync(backup.Directory, log, ct);
                return failed == 0 && ok > 0;
            });
    }

    // ---------- Очистка ----------

    private async void AnalyzeCleanup_Click(object sender, RoutedEventArgs e)
        => await AnalyzeCleanupAsync(quiet: false);

    private async Task AutoAnalyzeCleanupAsync()
    {
        if (DateTime.Now - _lastCleanupAnalysis < TimeSpan.FromSeconds(60))
            return;

        await AnalyzeCleanupAsync(quiet: true);
    }

    private async Task AnalyzeCleanupAsync(bool quiet)
    {
        if (IsBusy)
            return;

        _cleanupBusy = true;
        AnalyzeButton.IsEnabled = false;
        CleanButton.IsEnabled = false;
        ShowProgress();
        if (!quiet)
            RepairLog.Clear();
        SetStatus("Анализ занятого места...");

        try
        {
            foreach (var area in _cleanupAreas)
            {
                area.Status = "анализ...";
                area.Size = await Task.Run(() => _cleanupService.Measure(area.Id));
                area.Status = "";
            }

            var total = _cleanupAreas.Sum(a => a.Size);
            if (!quiet)
                AppendLog(RepairLog, $"Найдено: {CleanupArea.FormatSize(total)}");
            SetStatus(quiet ? "Готово" : "Анализ завершён");
        }
        catch (Exception ex)
        {
            if (!quiet)
                AppendLog(RepairLog, ex.Message);
            SetStatus("Ошибка анализа");
        }
        finally
        {
            _cleanupBusy = false;
            AnalyzeButton.IsEnabled = true;
            CleanButton.IsEnabled = true;
            _lastCleanupAnalysis = DateTime.Now;
            HideProgress();
        }
    }

    private async void Clean_Click(object sender, RoutedEventArgs e)
    {
        if (RejectIfBusy())
            return;

        var selected = _cleanupAreas.Where(a => a.IsSelected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "Отметьте области для очистки.", "BarsTune",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = MessageBox.Show(this,
            $"Очистить выбранные области ({selected.Count})?\n\n" +
            "Файлы удаляются безвозвратно.",
            "BarsTune", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (answer != MessageBoxResult.Yes)
            return;

        _cleanupBusy = true;
        AnalyzeButton.IsEnabled = false;
        CleanButton.IsEnabled = false;
        ShowProgress();
        long total = 0;
        SetStatus("Очистка...");

        try
        {
            foreach (var area in selected)
            {
                area.Status = "очистка...";
                var result = await Task.Run(() => _cleanupService.Clean(
                    area.Id,
                    message => AppendLog(RepairLog, message)));

                total += result.Bytes;
                area.Size = 0;
                area.Status = result.Errors.Count > 0
                    ? "частично, часть файлов занята"
                    : result.Message ?? $"освобождено {CleanupArea.FormatSize(result.Bytes)}";

                foreach (var error in result.Errors)
                    AppendLog(RepairLog, "  " + error);
            }

            SetStatus($"Очистка завершена: {CleanupArea.FormatSize(total)}");
        }
        catch (Exception ex)
        {
            AppendLog(RepairLog, ex.Message);
            SetStatus("Ошибка очистки");
        }
        finally
        {
            _cleanupBusy = false;
            AnalyzeButton.IsEnabled = true;
            CleanButton.IsEnabled = true;
            HideProgress();
        }
    }

    // ---------- Программы ----------

    private async void RefreshPrograms_Click(object sender, RoutedEventArgs e)
        => await RefreshInstalledProgramsAsync();

    /// <summary>Проверяет через winget, какие программы уже установлены,
    /// чтобы их нельзя было поставить повторно.</summary>
    private async Task RefreshInstalledProgramsAsync()
    {
        if (_programsCheckBusy || _programsBusy)
            return;

        _programsCheckBusy = true;
        try
        {
            if (!await _programService.IsWingetAvailableAsync())
                return;

            if (ProgramStatus is not null)
                ProgramStatus.Text = "Проверяю установленные программы...";

            var installed = await _programService.GetInstalledIdsAsync();

            // Пока шла проверка, могла начаться установка — не перетираем её состояние.
            if (_programsBusy)
                return;

            foreach (var item in _programs)
            {
                var isInstalled = installed.Contains(item.WingetId);
                item.IsInstalled = isInstalled;

                if (isInstalled)
                {
                    item.IsSelected = false;
                    item.Status = "уже установлено";
                }
                else if (item.Status == "уже установлено")
                {
                    item.Status = "";
                }
            }
        }
        finally
        {
            _programsCheckBusy = false;
            if (ProgramStatus is not null && !_programsBusy)
                ProgramStatus.Text = "";
        }
    }

    private void SelectAllPrograms_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _programs.Where(p => p.CanSelect))
            item.IsSelected = true;
    }

    private void ClearPrograms_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _programs)
            item.IsSelected = false;
    }

    private async void InstallPrograms_Click(object sender, RoutedEventArgs e)
    {
        if (_programsCheckBusy)
        {
            MessageBox.Show(this, "Сначала дождитесь окончания проверки установленных программ.", "BarsTune",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (RejectIfBusy())
            return;

        var selected = _programs.Where(p => p.IsSelected && p.CanSelect).ToList();
        if (selected.Count == 0)
        {
            var allInstalled = _programs.Any(p => p.IsSelected && p.IsInstalled);
            MessageBox.Show(this,
                allInstalled
                    ? "Выбранные программы уже установлены."
                    : "Отметьте программы для установки.",
                "BarsTune", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var answer = MessageBox.Show(this,
            $"Установить выбранные программы ({selected.Count})?",
            "BarsTune", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
            return;

        InstallProgramsButton.IsEnabled = false;
        _programsBusy = true;
        ProgramLog.Clear();
        ProgramLogPanel.Visibility = Visibility.Visible;
        ShowProgress();

        try
        {
            if (!await _programService.IsWingetAvailableAsync())
            {
                AppendLog(ProgramLog, "winget не найден. Установите «App Installer» из Microsoft Store.");
                ProgramStatus.Text = "winget не найден";
                return;
            }

            foreach (var item in selected)
            {
                item.Status = "установка...";
                ProgramStatus.Text = item.Name;
                AppendLog(ProgramLog, $"=== {item.Name} ({item.WingetId}) ===");

                var ok = await _programService.InstallAsync(
                    item.WingetId,
                    message => AppendLog(ProgramLog, message));

                item.IsInstalled = ok;
                item.IsSelected = false;
                item.Status = ok ? "установлено" : "не удалось";
            }

            ProgramStatus.Text = "Готово";
            SetStatus("Установка программ завершена");
        }
        catch (Exception ex)
        {
            AppendLog(ProgramLog, ex.ToString());
            ProgramStatus.Text = "Ошибка";
        }
        finally
        {
            _programsBusy = false;
            InstallProgramsButton.IsEnabled = true;
            HideProgress();
        }
    }

    // ---------- Восстановление ----------

    private async Task RunRepairAsync(string question, Func<Action<string>, CancellationToken, Task<bool>> action)
    {
        if (_repairBusy)
        {
            SetStatus("Другая операция восстановления уже выполняется");
            return;
        }

        if (RejectIfBusy())
            return;

        var answer = MessageBox.Show(this, question, "BarsTune",
            MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
            return;

        _repairBusy = true;
        _repairCts = new CancellationTokenSource();
        RepairLog.Clear();
        RepairProgress.Visibility = Visibility.Visible;
        StopRepairButton.Visibility = Visibility.Visible;
        StopRepairButton.IsEnabled = true;
        ShowProgress();
        SetStatus("Выполняется...");

        try
        {
            var ok = await action(message => AppendLog(RepairLog, message), _repairCts.Token);
            SetStatus(_repairCts.IsCancellationRequested
                ? "Отменено"
                : ok ? "Готово" : "Завершено с ошибкой");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Отменено");
        }
        catch (Exception ex)
        {
            AppendLog(RepairLog, ex.ToString());
            SetStatus("Ошибка");
        }
        finally
        {
            _repairBusy = false;
            RepairProgress.Visibility = Visibility.Collapsed;
            StopRepairButton.Visibility = Visibility.Collapsed;
            _repairCts.Dispose();
            _repairCts = null;
            HideProgress();
        }
    }

    private void StopRepair_Click(object sender, RoutedEventArgs e)
    {
        if (_repairCts is null)
            return;

        StopRepairButton.IsEnabled = false;
        SetStatus("Останавливаю...");
        _repairCts.Cancel();
    }

    private async void FlushDns_Click(object sender, RoutedEventArgs e)
        => await RunRepairAsync("Сбросить кэш DNS?",
            (log, ct) => _repairService.FlushDnsAsync(log, ct));

    private async void ResetWinsock_Click(object sender, RoutedEventArgs e)
        => await RunRepairAsync("Сбросить каталог Winsock?\n\nПосле этого потребуется перезагрузка.",
            (log, ct) => _repairService.ResetWinsockAsync(log, ct));

    private async void ResetTcpIp_Click(object sender, RoutedEventArgs e)
        => await RunRepairAsync("Сбросить стек TCP/IP?\n\nПосле этого потребуется перезагрузка.",
            (log, ct) => _repairService.ResetTcpIpAsync(log, ct));

    private async void ResetProxy_Click(object sender, RoutedEventArgs e)
        => await RunRepairAsync("Сбросить системный прокси?",
            (log, ct) => _repairService.ResetProxyAsync(log, ct));

    private async void Sfc_Click(object sender, RoutedEventArgs e)
        => await RunRepairAsync("Запустить проверку системных файлов (SFC)?\n\nЭто может занять 10–30 минут.",
            (log, ct) => _repairService.SfcAsync(log, ct));

    private async void Dism_Click(object sender, RoutedEventArgs e)
        => await RunRepairAsync("Запустить восстановление образа Windows (DISM)?\n\nЭто может занять 15–40 минут.",
            (log, ct) => _repairService.DismAsync(log, ct));

    private async void RestorePoint_Click(object sender, RoutedEventArgs e)
        => await RunRepairAsync("Создать точку восстановления?\n\nЗащита системы должна быть включена.",
            (log, ct) => _repairService.RestorePointAsync(log, ct));

    // ---------- Помощь ----------

    private static string AppVersion =>
        typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "0.2.4";

    private void ReportProblem_Click(object sender, RoutedEventArgs e)
    {
        var body = BuildSupportBody();

        var copied = true;
        try
        {
            Clipboard.SetText(body);
        }
        catch
        {
            copied = false;
        }

        var url = "https://github.com/Bars2282016/BarsTune/issues/new?labels=bug" +
                  "&title=" + Uri.EscapeDataString($"BarsTune {AppVersion}: ") +
                  "&body=" + Uri.EscapeDataString(body);

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            SetStatus(copied
                ? "Открываю GitHub — текст уже в буфере, вставьте куда удобно"
                : "Открываю GitHub");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "Не удалось открыть браузер. Сведения о системе " +
                (copied ? "скопированы в буфер обмена — вставьте их в письмо или мессенджер." : "скопировать не удалось.") +
                "\n\n" + ex.Message,
                "BarsTune", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CopySupportInfo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(BuildSupportBody());
            MessageBox.Show(this,
                "Сведения скопированы. Вставьте их в письмо, мессенджер или обращение на GitHub.",
                "BarsTune", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                "Не удалось скопировать сведения: " + ex.Message,
                "BarsTune", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private string BuildSupportBody() =>
        SupportReport.Build(
            AppVersion,
            DiagnosticsService.WindowsName,
            RuntimeInformation.OSArchitecture.ToString(),
            RuntimeInformation.FrameworkDescription,
            DiagnosticsService.IsAdministrator(),
            DiagnosticsService.HasBattery(),
            _tweakService.AppliedTweaks(),
            File.Exists(_tweakService.JournalPath));

    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BarsTune");
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
    }

    private void OpenWinUtil_Click(object sender, RoutedEventArgs e)
        => Process.Start(new ProcessStartInfo("https://github.com/ChrisTitusTech/winutil")
        {
            UseShellExecute = true
        });

    private void OpenAppFolder_Click(object sender, RoutedEventArgs e)
        => Process.Start(new ProcessStartInfo("explorer.exe", AppContext.BaseDirectory)
        {
            UseShellExecute = true
        });
}
