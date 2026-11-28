using System.Diagnostics;
using System.Text;

namespace BarsTune.Services;

public sealed class RepairService
{
    public async Task<bool> RunAsync(string commandLine, Action<string> log, CancellationToken cancellationToken = default)
    {
        log($"> {commandLine}");

        var psi = new ProcessStartInfo("cmd.exe", "/c chcp 65001>nul & " + commandLine)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var process = Process.Start(psi);
        if (process is null)
        {
            log("Не удалось запустить команду.");
            return false;
        }

        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                log(e.Data.TrimEnd());
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                log(e.Data.TrimEnd());
        };

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            log("Операция отменена.");
            return false;
        }

        log(process.ExitCode == 0
            ? "Готово."
            : $"Завершено с кодом {process.ExitCode}.");

        return process.ExitCode == 0;
    }

    public Task<bool> FlushDnsAsync(Action<string> log, CancellationToken ct = default)
        => RunAsync("ipconfig /flushdns", log, ct);

    public Task<bool> ResetWinsockAsync(Action<string> log, CancellationToken ct = default)
        => RunAsync("netsh winsock reset", log, ct);

    public Task<bool> ResetTcpIpAsync(Action<string> log, CancellationToken ct = default)
        => RunAsync("netsh int ip reset", log, ct);

    public Task<bool> ResetProxyAsync(Action<string> log, CancellationToken ct = default)
        => RunAsync("netsh winhttp reset proxy", log, ct);

    public Task<bool> SfcAsync(Action<string> log, CancellationToken ct = default)
        => RunAsync("sfc /scannow", log, ct);

    public Task<bool> DismAsync(Action<string> log, CancellationToken ct = default)
        => RunAsync("DISM /Online /Cleanup-Image /RestoreHealth", log, ct);

    public Task<bool> RestorePointAsync(Action<string> log, CancellationToken ct = default)
        => CreateRestorePointAsync("BarsTune", log, ct);

    /// <summary>
    /// Создаёт точку восстановления Windows, снимая ограничение «не чаще раза в сутки».
    /// </summary>
    public async Task<bool> CreateRestorePointAsync(
        string description,
        Action<string> log,
        CancellationToken ct = default)
    {
        const string systemRestoreKey =
            @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore";
        const string frequencyValue = "SystemRestorePointCreationFrequency";

        var hadFrequency = false;
        var oldFrequency = 0;
        try
        {
            using var read = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(systemRestoreKey);
            if (read?.GetValue(frequencyValue) is int value)
            {
                hadFrequency = true;
                oldFrequency = value;
            }

            using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(systemRestoreKey);
            key?.SetValue(frequencyValue, 0, Microsoft.Win32.RegistryValueKind.DWord);
        }
        catch
        {
            // без прав администратора ограничение снять нельзя — пробуем как есть
        }

        var safe = description.Replace("'", "''");
        var script =
            "try { Enable-ComputerRestore -Drive $env:SystemDrive -ErrorAction Stop } catch { }; " +
            $"Checkpoint-Computer -Description '{safe}' -RestorePointType 'MODIFY_SETTINGS'";

        try
        {
            return await RunAsync(
                $"powershell -NoProfile -ExecutionPolicy Bypass -Command \"{script}\"",
                log,
                ct);
        }
        finally
        {
            // возвращаем пользовательскую настройку, а не оставляем 0 навсегда
            try
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(systemRestoreKey);
                if (key is not null)
                {
                    if (hadFrequency)
                        key.SetValue(frequencyValue, oldFrequency, Microsoft.Win32.RegistryValueKind.DWord);
                    else
                        key.DeleteValue(frequencyValue, throwOnMissingValue: false);
                }
            }
            catch
            {
                // не критично, если настройку вернуть не удалось
            }
        }
    }
}
