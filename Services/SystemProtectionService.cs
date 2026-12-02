using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace BarsTune.Services;

/// <summary>Состояние защиты системы: включена ли она и сколько есть точек.</summary>
public sealed record SystemProtectionStatus(
    bool Known,
    bool Enabled,
    int RestorePoints,
    string Detail)
{
    public static SystemProtectionStatus Unknown { get; } =
        new(false, false, 0, "не удалось проверить");
}

/// <summary>
/// Проверяет защиту системы через vssadmin и считает точки восстановления.
/// Без прав администратора достоверно проверить нельзя — возвращаем Unknown,
/// чтобы не пугать пользователя ложным «выключено».
/// </summary>
public sealed class SystemProtectionService
{
    private readonly RepairService _repair = new();

    public SystemProtectionStatus GetStatus()
    {
        if (!DiagnosticsService.IsAdministrator())
            return SystemProtectionStatus.Unknown;

        var drive = (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\").TrimEnd('\\');

        var (storageCode, storageOutput) = RunCapture("vssadmin.exe", $"list shadowstorage /for={drive}");
        if (storageCode < 0)
            return SystemProtectionStatus.Unknown;

        var points = CountRestorePoints();

        // Если защита явно выключена настройкой, старое теневое хранилище
        // (например, от программы резервного копирования) не должно выглядеть
        // как включённая защита системы.
        var disabledBySettings = IsDisabledBySettings();

        // vssadmin возвращает 0, когда для тома настроено теневое хранилище.
        // Но в некоторых сборках он так же отвечает «No items found» —
        // пустой вывод или эту фразу нельзя считать включённой защитой.
        var noStorage = storageCode != 0 || LooksLikeNoShadowStorage(storageOutput);
        var enabled = !disabledBySettings && !noStorage;

        // Наличие точек — достаточное доказательство, что защита работала.
        if (!disabledBySettings && points > 0)
            enabled = true;

        return new SystemProtectionStatus(
            Known: true,
            Enabled: enabled,
            RestorePoints: points,
            Detail: enabled ? "защита включена" : "защита выключена");
    }

    /// <summary>vssadmin сообщает об отсутствии теневого хранилища по-разному
    /// в зависимости от языка и сборки Windows.</summary>
    internal static bool LooksLikeNoShadowStorage(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return true;

        var text = output.ToLowerInvariant();
        return text.Contains("no items found")
               || text.Contains("no items")
               || text.Contains("no shadow copies")
               || text.Contains("not found")
               || text.Contains("не найдено")
               || text.Contains("не обнаружено")
               || text.Contains("нет элементов");
    }

    /// <summary>Включает защиту системы на системном томе и проверяет результат.</summary>
    public async Task<bool> EnableAsync(Action<string> log, CancellationToken ct = default)
    {
        var drive = (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\").TrimEnd('\\') + "\\";
        var script = $"Enable-ComputerRestore -Drive '{drive}' -ErrorAction Stop";

        var ok = await _repair.RunAsync(
            $"powershell -NoProfile -ExecutionPolicy Bypass -Command \"{script}\"",
            log,
            ct);

        if (!ok)
            return false;

        // Защита включается не мгновенно: даём vssadmin пару секунд,
        // чтобы не показать ложное «не удалось».
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var status = GetStatus();
            if (status.Known && status.Enabled)
                return true;

            if (attempt < 2)
                await Task.Delay(1000, ct);
        }

        return false;
    }

    private static int CountRestorePoints()
    {
        var script =
            "try { (Get-ComputerRestorePoint -ErrorAction Stop | Measure-Object).Count } catch { 0 }";

        var (code, output) = RunCapture(
            "powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"");

        return code == 0 && int.TryParse(output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var count)
            ? count
            : 0;
    }

    /// <summary>DisableSR=1 или RPSessionInterval=0 — защита выключена настройкой.</summary>
    private static bool IsDisabledBySettings()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore");
            if (key is null)
                return false;

            if (key.GetValue("DisableSR") is int disabled && disabled != 0)
                return true;

            if (key.GetValue("RPSessionInterval") is int interval && interval == 0)
                return true;
        }
        catch
        {
            // не смогли прочитать — не считаем выключенной
        }

        return false;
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
                var oem = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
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

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            var exited = process.WaitForExit(30000);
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
}
