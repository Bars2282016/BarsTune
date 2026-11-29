using System.IO;
using System.Runtime.InteropServices;
using BarsTune.Models;

namespace BarsTune.Services;

public sealed class CleanupResult
{
    public long Bytes { get; set; }
    public int Files { get; set; }
    public string? Message { get; set; }
    public List<string> Errors { get; } = new();
}

public sealed class CleanupService
{
    private const uint SherbNoConfirmation = 0x00000001;
    private const uint SherbNoProgressUi = 0x00000002;
    private const uint SherbNoSound = 0x00000004;

    public static IReadOnlyList<CleanupArea> CreateAreas() => new List<CleanupArea>
    {
        new("temp", "Временные файлы", "Пользовательская папка %TEMP%"),
        new("windows-temp", "Temp Windows", "C:\\Windows\\Temp"),
        new("update-cache", "Кэш обновлений", "Скачанные файлы Центра обновления"),
        new("thumbnails", "Кэш миниатюр", "Эскизы и иконки Проводника"),
        new("browser", "Кэш браузеров", "Chrome и Edge (только кэш)"),
        new("store-cache", "Кэш Store", "Кэш Microsoft Store"),
        new("wer", "Отчёты об ошибках", "Архивы Windows Error Reporting"),
        new("winsxs", "Старые компоненты Windows", "Очистка WinSxS через DISM, может занять несколько минут"),
        new("recycle", "Корзина", "Файлы, удалённые в корзину")
    };

    public long Measure(string id)
    {
        // Размер WinSxS нельзя получить простым обходом — им управляет DISM.
        if (id == "winsxs")
            return 0;

        if (id == "recycle")
        {
            var info = QueryRecycleBin();
            return info.Size;
        }

        long total = 0;
        foreach (var file in EnumerateFiles(id))
        {
            try { total += new FileInfo(file).Length; }
            catch { }
        }
        return total;
    }

    public CleanupResult Clean(string id, Action<string> log)
    {
        var result = new CleanupResult();

        if (id == "winsxs")
            return CleanComponentStore(log);

        if (id == "recycle")
        {
            var before = QueryRecycleBin();
            var flags = SherbNoConfirmation | SherbNoProgressUi | SherbNoSound;
            var code = SHEmptyRecycleBin(IntPtr.Zero, null, flags);
            if (code != 0)
            {
                result.Errors.Add($"Корзина не очищена (код {code}).");
                log("Корзина не очищена.");
                return result;
            }

            result.Bytes = before.Size;
            result.Files = (int)Math.Min(before.Items, int.MaxValue);
            log($"Корзина очищена: {result.Files} объектов, {CleanupArea.FormatSize(result.Bytes)}.");
            return result;
        }

        foreach (var file in EnumerateFiles(id))
        {
            try
            {
                var size = new FileInfo(file).Length;
                File.Delete(file);
                result.Bytes += size;
                result.Files++;
            }
            catch (Exception ex)
            {
                if (result.Errors.Count < 8)
                    result.Errors.Add($"{Path.GetFileName(file)}: {ex.Message}");
            }
        }

        foreach (var root in GetRoots(id))
            DeleteEmptyDirectories(root);

        log($"Удалено файлов: {result.Files}, освобождено {CleanupArea.FormatSize(result.Bytes)}.");
        return result;
    }

    private static IEnumerable<string> GetRoots(string id)
    {
        switch (id)
        {
            case "temp":
                yield return Path.GetTempPath();
                break;
            case "windows-temp":
                yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
                break;
            case "update-cache":
                yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "SoftwareDistribution", "Download");
                break;
            case "thumbnails":
                yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Explorer");
                break;
            case "store-cache":
                yield return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Packages", "Microsoft.WindowsStore_8wekyb3d8bbwe", "LocalCache");
                break;
            case "wer":
                var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                yield return Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportArchive");
                yield return Path.Combine(localAppData, "Microsoft", "Windows", "WER", "ReportQueue");
                yield return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "Microsoft", "Windows", "WER", "ReportArchive");
                break;
            case "browser":
                var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                foreach (var root in new[]
                         {
                             Path.Combine(local, "Google", "Chrome", "User Data"),
                             Path.Combine(local, "Microsoft", "Edge", "User Data")
                         })
                {
                    if (!Directory.Exists(root))
                        continue;

                    foreach (var profile in SafeDirectories(root))
                    {
                        var name = Path.GetFileName(profile);
                        if (!name.Equals("Default", StringComparison.OrdinalIgnoreCase) &&
                            !name.StartsWith("Profile", StringComparison.OrdinalIgnoreCase))
                            continue;

                        foreach (var sub in new[] { "Cache", "Code Cache", "GPUCache" })
                        {
                            var path = Path.Combine(profile, sub);
                            if (Directory.Exists(path))
                                yield return path;
                        }
                    }
                }
                break;
        }
    }

    private static IEnumerable<string> EnumerateFiles(string id)
    {
        foreach (var root in GetRoots(id))
        {
            if (!Directory.Exists(root))
                continue;

            foreach (var file in EnumerateFilesSafe(root))
            {
                if (id == "thumbnails")
                {
                    var name = Path.GetFileName(file);
                    if (!name.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase) &&
                        !name.StartsWith("iconcache_", StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                yield return file;
            }
        }
    }

    /// <summary>
    /// Обход с перехватом ошибок на каждой папке: обычный EnumerateFiles с
    /// AllDirectories падает на первой же папке без доступа и обрывает всю очистку.
    /// </summary>
    private static IEnumerable<string> EnumerateFilesSafe(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();

            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch { files = Array.Empty<string>(); }

            foreach (var file in files)
                yield return file;

            string[] subDirs;
            try { subDirs = Directory.GetDirectories(dir); }
            catch { subDirs = Array.Empty<string>(); }

            foreach (var subDir in subDirs)
            {
                // не заходим в junction/symlink, чтобы не зациклиться
                try
                {
                    if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0)
                        continue;
                }
                catch { continue; }

                stack.Push(subDir);
            }
        }
    }

    private static IEnumerable<string> SafeDirectories(string root)
    {
        try { return Directory.GetDirectories(root); }
        catch { return Array.Empty<string>(); }
    }

    private static void DeleteEmptyDirectories(string root)
    {
        if (!Directory.Exists(root))
            return;

        var all = new List<string>();
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            all.Add(dir);

            try
            {
                foreach (var subDir in Directory.GetDirectories(dir))
                {
                    try
                    {
                        if ((File.GetAttributes(subDir) & FileAttributes.ReparsePoint) != 0)
                            continue;
                    }
                    catch { continue; }

                    stack.Push(subDir);
                }
            }
            catch { }
        }

        foreach (var dir in all.OrderByDescending(d => d.Length))
        {
            if (string.Equals(dir, root, StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }
            catch { }
        }
    }

    private static CleanupResult CleanComponentStore(Action<string> log)
    {
        var result = new CleanupResult();

        log("Очистка компонентов Windows (DISM) — это может занять несколько минут.");
        var (code, output) = RunCapture("dism.exe", "/Online /Cleanup-Image /StartComponentCleanup");

        var lines = output.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0)
            .TakeLast(6);
        foreach (var line in lines)
            log("  " + line);

        if (code is 0 or 3010)
        {
            result.Message = code == 3010
                ? "очистка выполнена, нужна перезагрузка"
                : "очистка компонентов выполнена";
            log(result.Message);
        }
        else
        {
            result.Errors.Add($"DISM вернул код {code}.");
            log($"DISM завершился с кодом {code}.");
        }

        return result;
    }

    private static (int Code, string Output) RunCapture(string fileName, string arguments)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(fileName, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            try
            {
                var oem = System.Text.Encoding.GetEncoding(
                    System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
                psi.StandardOutputEncoding = oem;
                psi.StandardErrorEncoding = oem;
            }
            catch
            {
                // остаётся кодировка по умолчанию
            }

            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null)
                return (-1, "");

            // Оба потока читаем параллельно, чтобы не поймать дедлок на stderr.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            var output = stdoutTask.GetAwaiter().GetResult() + stderrTask.GetAwaiter().GetResult();
            return (process.ExitCode, output);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private static (long Size, long Items) QueryRecycleBin()
    {
        try
        {
            var info = new ShQueryRbInfo { cbSize = Marshal.SizeOf<ShQueryRbInfo>() };
            return SHQueryRecycleBin(null, ref info) == 0
                ? (info.i64Size, info.i64NumItems)
                : (0, 0);
        }
        catch
        {
            return (0, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShQueryRbInfo
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref ShQueryRbInfo pSHQueryRBInfo);
}
