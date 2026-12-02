using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace BarsTune.Services;

/// <summary>Итог создания точки восстановления. Created — проверено по факту,
/// а не по коду возврата PowerShell.</summary>
public sealed record RestorePointResult(bool Created, string Message);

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

    public async Task<bool> RestorePointAsync(Action<string> log, CancellationToken ct = default)
        => (await CreateRestorePointAsync("BarsTune", log, ct)).Created;

    /// <summary>
    /// Создаёт точку восстановления Windows, снимая ограничение «не чаще раза в сутки».
    /// Успех проверяется по появлению новой точки: Checkpoint-Computer умеет
    /// завершаться с кодом 0, ничего не создав (защита выключена, сработал лимит).
    /// </summary>
    public async Task<RestorePointResult> CreateRestorePointAsync(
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

        var beforeSequence = LastRestorePointSequence();
        var safe = description.Replace("'", "''");
        var script =
            "$ErrorActionPreference = 'Continue'; " +
            "try { Enable-ComputerRestore -Drive ($env:SystemDrive + '\\') -ErrorAction Stop } catch { }; " +
            $"try {{ Checkpoint-Computer -Description '{safe}' -RestorePointType 'MODIFY_SETTINGS' -ErrorAction Stop; exit 0 }} " +
            "catch { Write-Output $_.Exception.Message; exit 1 }";

        try
        {
            var ok = await RunAsync(
                $"powershell -NoProfile -ExecutionPolicy Bypass -Command \"{script}\"",
                log,
                ct);

            // Checkpoint-Computer иногда возвращается раньше, чем WMI успевает
            // показать новую точку. Ищем именно свою точку по описанию: чужая
            // точка, созданная в этот же момент, не должна давать ложный успех.
            var created = false;
            for (var attempt = 0; attempt < 4; attempt++)
            {
                created = RestorePointExistsAfter(beforeSequence, description);
                if (created)
                    break;

                if (attempt < 3)
                    await Task.Delay(1000, ct);
            }

            var message = created
                ? "Точка восстановления создана."
                : "Точка восстановления не создана — защита системы выключена или Windows отклонил создание точки.";

            if (created && !ok)
                message = "Точка восстановления создана, но команда завершилась с предупреждением.";

            log(message);
            return new RestorePointResult(created, message);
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

    /// <summary>Номер последней точки до операции (0 — точек нет или нет прав).</summary>
    private static int LastRestorePointSequence()
    {
        var script =
            "try { $p = Get-ComputerRestorePoint -ErrorAction Stop | Sort-Object SequenceNumber | Select-Object -Last 1; " +
            "if ($p) { $p.SequenceNumber } } catch { }";

        var (code, output) = RunCapture(
            "powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"");

        return code == 0 && int.TryParse(output.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sequence)
            ? sequence
            : 0;
    }

    /// <summary>
    /// Появилась ли наша точка: номер больше прежнего и описание совпадает.
    /// Проверка только по «стало больше» дала бы ложный успех, если точку
    /// в этот момент создала Windows или программа резервного копирования.
    /// </summary>
    private static bool RestorePointExistsAfter(int beforeSequence, string description)
    {
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(description));
        var script =
            "try { " +
            $"$name = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{encoded}')); " +
            $"$p = Get-ComputerRestorePoint -ErrorAction Stop | Where-Object {{ $_.SequenceNumber -gt {beforeSequence} -and $_.Description -eq $name }} | " +
            "Sort-Object SequenceNumber | Select-Object -Last 1; " +
            "if ($p) { 'yes' } else { 'no' } " +
            "} catch { 'no' }";

        var (code, output) = RunCapture(
            "powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -Command \"{script}\"");

        return code == 0 && string.Equals(output.Trim(), "yes", StringComparison.OrdinalIgnoreCase);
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
