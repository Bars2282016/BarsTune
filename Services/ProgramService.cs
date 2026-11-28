using System.Diagnostics;
using System.Text;
using BarsTune.Models;

namespace BarsTune.Services;

public sealed class ProgramService
{
    public static IReadOnlyList<ProgramDef> Catalog { get; } = new List<ProgramDef>
    {
        new("Google Chrome", "Google.Chrome", "Браузер", "chrome"),
        new("Steam", "Valve.Steam", "Игровая платформа", "steam"),
        new("7-Zip", "7zip.7zip", "Архиватор", "7zip"),
        new("qBittorrent", "qBittorrent.qBittorrent", "Торрент-клиент", "qbittorrent"),
        new("Discord", "Discord.Discord", "Мессенджер", "discord"),
        new("Telegram", "Telegram.TelegramDesktop", "Мессенджер", "telegram"),
        new("VLC", "VideoLAN.VLC", "Медиаплеер", "vlc"),
        new("OBS Studio", "OBSProject.OBSStudio", "Запись и стримы", "obs"),
        new("Notepad++", "Notepad++.Notepad++", "Текстовый редактор", "notepadpp"),
        new("WinRAR", "RARLab.WinRAR", "Архиватор", "winrar")
    };

    public async Task<bool> IsWingetAvailableAsync()
    {
        try
        {
            var psi = new ProcessStartInfo("winget", "--version")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using var process = Process.Start(psi);
            if (process is null) return false;
            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Возвращает winget-id программ из каталога, которые уже установлены.</summary>
    public async Task<HashSet<string>> GetInstalledIdsAsync(CancellationToken cancellationToken = default)
    {
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(90));

        try
        {
            var psi = new ProcessStartInfo(
                "winget",
                "list --accept-source-agreements --disable-interactivity")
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
                return installed;

            var stdoutTask = process.StandardOutput.ReadToEndAsync(cts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(cts.Token);
            await process.WaitForExitAsync(cts.Token);
            var output = (await stdoutTask) + (await stderrTask);

            var known = new HashSet<string>(
                Catalog.Select(c => c.WingetId),
                StringComparer.OrdinalIgnoreCase);

            // Строки winget list разбиты пробелами: id — отдельный токен.
            // Сравниваем точно, чтобы не спутать Telegram с Telegram.Beta.
            foreach (var line in output.Split('\n'))
            {
                foreach (var token in line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (known.Contains(token))
                        installed.Add(token);
                }
            }
        }
        catch
        {
            // winget недоступен — сведения об установленных программах неизвестны
        }

        return installed;
    }

    public async Task<bool> InstallAsync(string wingetId, Action<string> log, CancellationToken cancellationToken = default)
    {
        var psi = new ProcessStartInfo(
            "winget",
            $"install --id {wingetId} -e --silent --accept-package-agreements --accept-source-agreements --disable-interactivity")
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
            log("Не удалось запустить winget.");
            return false;
        }

        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                log(e.Data.Trim());
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                log(e.Data.Trim());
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
            log("Установка отменена.");
            return false;
        }

        // даём асинхронным обработчикам вывода дописать последние строки
        process.WaitForExit();
        return process.ExitCode == 0;
    }
}
