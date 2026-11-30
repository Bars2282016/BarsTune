using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using BarsTune.Models;

namespace BarsTune.Services;

public sealed class DiagnosticsService
{
    private const string NtVersionKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";

    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public string BuildReport()
    {
        var body = new StringBuilder();
        var issues = new List<string>();

        body.AppendLine("Windows:");
        body.AppendLine($"  {GetWindowsName()}");
        body.AppendLine($"  Архитектура: {RuntimeInformation.OSArchitecture}");
        body.AppendLine($"  Прошивка: {GetFirmwareLabel()}");
        body.AppendLine($"  Последняя загрузка: {GetLastBootTime():dd.MM.yyyy HH:mm}");
        body.AppendLine($"  Время работы: {FormatUptime()}");
        body.AppendLine();

        body.AppendLine("Процессор:");
        body.AppendLine($"  {Read(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString")}");
        body.AppendLine($"  Логических потоков: {Environment.ProcessorCount}");
        body.AppendLine();

        body.AppendLine("Видеокарта:");
        var gpus = GetGpus()
            .GroupBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (gpus.Count == 0)
        {
            body.AppendLine("  не найдена");
        }
        else
        {
            foreach (var gpu in gpus)
            {
                var vram = gpu.Memory > 0
                    ? $", {CleanupArea.FormatSize((long)gpu.Memory)}"
                    : "";
                body.AppendLine($"  {gpu.Name} — драйвер {gpu.Driver}{vram}");
            }
        }
        body.AppendLine();

        var memory = GetMemory();
        body.AppendLine("Память:");
        body.AppendLine($"  Всего: {CleanupArea.FormatSize((long)memory.total)}");
        body.AppendLine($"  Свободно: {CleanupArea.FormatSize((long)memory.available)}");
        var used = memory.total > memory.available ? memory.total - memory.available : 0;
        var percent = memory.total > 0 ? used * 100 / memory.total : 0;
        body.AppendLine($"  Занято: {CleanupArea.FormatSize((long)used)} ({percent}%)");
        if (percent >= 90)
            issues.Add($"высокая загрузка памяти ({percent}%)");
        body.AppendLine();

        var systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        var disks = GetPhysicalDisks(out var volumes);

        body.AppendLine("Диски:");
        foreach (var drive in DriveInfo.GetDrives()
                     .Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
        {
            var layout = "";
            if (drive.Name.Length >= 2 &&
                volumes.TryGetValue(char.ToUpperInvariant(drive.Name[0]), out var volume))
                layout = $", диск {volume.Number}, {volume.Style}";

            body.AppendLine($"  {drive.Name}  всего {CleanupArea.FormatSize(drive.TotalSize)}, " +
                            $"свободно {CleanupArea.FormatSize(drive.AvailableFreeSpace)}{layout}");

            if (string.Equals(drive.Name, systemRoot, StringComparison.OrdinalIgnoreCase) &&
                drive.TotalSize > 0)
            {
                var freePercent = drive.AvailableFreeSpace * 100.0 / drive.TotalSize;
                if (freePercent < 10)
                    issues.Add($"мало свободного места на {drive.Name} ({freePercent:0}%)");
            }
        }
        body.AppendLine();

        body.AppendLine("Накопители (SMART):");
        if (disks.Count == 0)
        {
            body.AppendLine("  сведения недоступны");
        }
        else
        {
            foreach (var disk in disks)
            {
                var size = disk.Size > 0 ? $", {CleanupArea.FormatSize(disk.Size)}" : "";
                var flags = new List<string>();
                if (!string.IsNullOrWhiteSpace(disk.PartitionStyle))
                    flags.Add(disk.PartitionStyle);
                if (disk.IsSystem)
                    flags.Add("системный");
                var flagsText = flags.Count > 0 ? ", " + string.Join(", ", flags) : "";

                body.AppendLine($"  {disk.Name} — {disk.Media}{flagsText}, состояние {disk.Health}{size}");

                if (!string.Equals(disk.Health, "Healthy", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(disk.Health, "OK", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(disk.Health))
                    issues.Add($"диск {disk.Name}: состояние {disk.Health}");

                if (disk.IsSystem && string.Equals(disk.PartitionStyle, "MBR", StringComparison.OrdinalIgnoreCase))
                    issues.Add("системный диск размечен как MBR — Windows 11 требует GPT");
            }
        }
        body.AppendLine();

        var battery = GetBattery();
        body.AppendLine("Питание:");
        if (!battery.Present)
        {
            body.AppendLine("  аккумулятор не обнаружен");
        }
        else
        {
            var charge = battery.Percent >= 0 ? $"{battery.Percent}%" : "неизвестен";
            body.AppendLine($"  Заряд: {charge}, {(battery.AcPower ? "от сети" : "от батареи")}");
        }
        body.AppendLine();

        body.AppendLine("Топ-5 процессов по памяти:");
        var top = new List<(string Name, long Memory)>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    top.Add((process.ProcessName, process.WorkingSet64));
                }
                catch
                {
                    // защищённые процессы могут не отдавать имя/память
                }
            }
        }

        foreach (var (name, memoryUsed) in top.OrderByDescending(p => p.Memory).Take(5))
            body.AppendLine($"  {name} — {CleanupArea.FormatSize(memoryUsed)}");

        var report = new StringBuilder();
        report.AppendLine("=== BarsTune — диагностика системы ===");
        report.AppendLine($"Дата: {DateTime.Now:dd.MM.yyyy HH:mm}");
        report.AppendLine($"Права администратора: {(IsAdministrator() ? "да" : "нет")}");
        report.AppendLine();
        report.AppendLine(issues.Count == 0
            ? "Сводка: всё в порядке"
            : $"Сводка: есть замечания ({issues.Count})");
        foreach (var issue in issues)
            report.AppendLine($"  - {issue}");
        report.AppendLine();
        report.Append(body);

        return report.ToString();
    }

    private static string Read(string path, string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(path);
            var value = key?.GetValue(name);
            return value?.ToString() ?? "—";
        }
        catch
        {
            return "—";
        }
    }

    private static DateTime GetLastBootTime() =>
        DateTime.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);

    private sealed record PhysicalDiskInfo(
        string Name, string Media, string Health, long Size,
        string PartitionStyle, int Number, bool IsSystem);

    /// <summary>
    /// Данные о дисках, схеме разделов (GPT/MBR) и привязке букв томов к дискам.
    /// </summary>
    private static List<PhysicalDiskInfo> GetPhysicalDisks(
        out Dictionary<char, (int Number, string Style)> volumes)
    {
        volumes = new Dictionary<char, (int, string)>();
        var result = new List<PhysicalDiskInfo>();

        try
        {
            const string script =
                "$disks = @(Get-Disk | Select-Object Number,FriendlyName,PartitionStyle,HealthStatus,Size,IsSystem,IsBoot); " +
                "$phys = @(Get-PhysicalDisk | Select-Object DeviceId,MediaType); " +
                "$parts = @(Get-Partition | Where-Object { $_.DriveLetter } | Select-Object DriveLetter,DiskNumber); " +
                "[pscustomobject]@{ disks = $disks; phys = $phys; parts = $parts } | " +
                "ConvertTo-Json -Compress -Depth 5";
            var (code, output) = RunCapture(
                "powershell.exe",
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{script}\"",
                30000);

            if (code != 0 || string.IsNullOrWhiteSpace(output))
                return result;

            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;

            var media = new Dictionary<int, string>();
            foreach (var item in EnumerateArray(root, "phys"))
            {
                if (!int.TryParse(GetJsonString(item, "DeviceId"), out var id))
                    continue;
                var type = GetJsonString(item, "MediaType");
                if (!string.IsNullOrWhiteSpace(type))
                    media[id] = type;
            }

            var diskNumbers = new Dictionary<int, string>();
            foreach (var item in EnumerateArray(root, "disks"))
            {
                var number = GetJsonInt(item, "Number");
                var style = GetJsonString(item, "PartitionStyle");
                diskNumbers[number] = style;

                var name = GetJsonString(item, "FriendlyName");
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var health = GetJsonString(item, "HealthStatus");
                media.TryGetValue(number, out var mediaType);
                var size = GetJsonLong(item, "Size");

                result.Add(new PhysicalDiskInfo(
                    name,
                    string.IsNullOrWhiteSpace(mediaType) ? "тип неизвестен" : mediaType,
                    string.IsNullOrWhiteSpace(health) ? "неизвестно" : health,
                    size,
                    string.IsNullOrWhiteSpace(style) ? "" : style,
                    number,
                    GetJsonBool(item, "IsSystem") || GetJsonBool(item, "IsBoot")));
            }

            var systemDrive = char.ToUpperInvariant(
                (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\")[0]);
            foreach (var item in EnumerateArray(root, "parts"))
            {
                var letter = GetJsonString(item, "DriveLetter");
                if (letter.Length == 0)
                    continue;

                var number = GetJsonInt(item, "DiskNumber");
                var style = diskNumbers.TryGetValue(number, out var value) ? value : "";
                volumes[char.ToUpperInvariant(letter[0])] = (number, style);
            }

            if (volumes.TryGetValue(systemDrive, out var systemVolume))
            {
                var index = result.FindIndex(d => d.Number == systemVolume.Number);
                if (index >= 0)
                    result[index] = result[index] with { IsSystem = true };
            }
        }
        catch
        {
            // WMI хранилища может быть недоступен
        }

        return result;
    }

    private static IEnumerable<JsonElement> EnumerateArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
            return Array.Empty<JsonElement>();

        return value.ValueKind switch
        {
            JsonValueKind.Array => value.EnumerateArray().ToList(),
            JsonValueKind.Object => new List<JsonElement> { value },
            _ => Array.Empty<JsonElement>()
        };
    }

    private static string GetFirmwareLabel()
    {
        try
        {
            GetFirmwareType(out var type);
            if (type == 2)
            {
                var secure = GetSecureBootState();
                return string.IsNullOrEmpty(secure) ? "UEFI" : $"UEFI, Secure Boot {secure}";
            }

            return type == 1 ? "BIOS (legacy)" : "неизвестно";
        }
        catch
        {
            return "неизвестно";
        }
    }

    private static string GetSecureBootState()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\SecureBoot\State");
            var value = key?.GetValue("UEFISecureBootEnabled");
            if (value is null)
                return "";

            return Convert.ToInt32(value) == 1 ? "включён" : "выключен";
        }
        catch
        {
            return "";
        }
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFirmwareType(out uint firmwareType);

    private static string GetJsonString(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    private static long GetJsonLong(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
            return 0;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), out var parsed) => parsed,
            _ => 0
        };
    }

    private static int GetJsonInt(JsonElement element, string property) => (int)GetJsonLong(element, property);

    private static bool GetJsonBool(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
            return false;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => false
        };
    }

    private static (bool Present, int Percent, bool AcPower) GetBattery()
    {
        try
        {
            if (!GetSystemPowerStatus(out var status))
                return (false, 0, true);

            // BatteryFlag 128 — в системе нет аккумулятора
            if ((status.BatteryFlag & 128) != 0)
                return (false, 0, status.ACLineStatus == 1);

            var percent = status.BatteryLifePercent == 255 ? -1 : status.BatteryLifePercent;
            return (true, percent, status.ACLineStatus == 1);
        }
        catch
        {
            return (false, 0, true);
        }
    }

    private static (int Code, string Output) RunCapture(string fileName, string arguments, int timeoutMs)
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
                var encoding = Encoding.GetEncoding(
                    System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
                psi.StandardOutputEncoding = encoding;
                psi.StandardErrorEncoding = encoding;
            }
            catch
            {
                // кодировка по умолчанию
            }

            using var process = Process.Start(psi);
            if (process is null)
                return (-1, "");

            // Параллельное чтение stdout/stderr исключает взаимную блокировку.
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                var partial = stdoutTask.GetAwaiter().GetResult() + stderrTask.GetAwaiter().GetResult();
                return (-1, partial);
            }

            var output = stdoutTask.GetAwaiter().GetResult() + stderrTask.GetAwaiter().GetResult();
            return (process.ExitCode, output);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    /// <summary>Короткое описание Windows для отчётов и обращений.</summary>
    public static string WindowsName => GetWindowsName();

    /// <summary>Есть ли в системе аккумулятор (ноутбук).</summary>
    public static bool HasBattery() => GetBattery().Present;

    /// <summary>
    /// ProductName в реестре на Windows 11 до сих пор «Windows 10», поэтому версию
    /// определяем по номеру сборки (22000+ — Windows 11).
    /// </summary>
    private static string GetWindowsName()
    {
        var product = Read(NtVersionKey, "ProductName");
        var buildText = Read(NtVersionKey, "CurrentBuild");
        if (buildText is "—" or "")
            buildText = Read(NtVersionKey, "CurrentBuildNumber");

        var version = Read(NtVersionKey, "DisplayVersion");
        var edition = Read(NtVersionKey, "EditionID");

        if (!int.TryParse(buildText, out var build))
            build = Environment.OSVersion.Version.Build;

        if (product is "—" or "")
            product = $"Windows {(build >= 22000 ? "11" : "10")} {edition}";

        if (build >= 22000 && product.StartsWith("Windows 10", StringComparison.OrdinalIgnoreCase))
            product = "Windows 11" + product["Windows 10".Length..];

        var ubr = Read(NtVersionKey, "UBR");
        var buildLabel = ubr is "—" or "" ? build.ToString() : $"{build}.{ubr}";

        return $"{product} {version} (сборка {buildLabel})".Replace("  ", " ").Trim();
    }

    private static IEnumerable<(string Name, string Driver, ulong Memory)> GetGpus()
    {
        const string displayClass =
            @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

        RegistryKey? baseKey;
        try
        {
            baseKey = Registry.LocalMachine.OpenSubKey(displayClass);
        }
        catch
        {
            yield break;
        }

        if (baseKey is null)
            yield break;

        using (baseKey)
        {
            string[] subKeys;
            try { subKeys = baseKey.GetSubKeyNames(); }
            catch { yield break; }

            foreach (var subKey in subKeys)
            {
                if (subKey.Length != 4 || !subKey.All(char.IsDigit))
                    continue;

                RegistryKey? key;
                try { key = baseKey.OpenSubKey(subKey); }
                catch { continue; }

                if (key is null)
                    continue;

                using (key)
                {
                    var name = key.GetValue("DriverDesc") as string;
                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    var driver = key.GetValue("DriverVersion") as string ?? "—";
                    yield return (name.Trim(), driver, ReadVideoMemory(key));
                }
            }
        }
    }

    private static ulong ReadVideoMemory(RegistryKey key)
    {
        try
        {
            return key.GetValue("HardwareInformation.qwMemorySize") switch
            {
                long value when value > 0 => (ulong)value,
                int value when value > 0 => (uint)value,
                byte[] bytes when bytes.Length >= 8 => BitConverter.ToUInt64(bytes, 0),
                _ => 0
            };
        }
        catch
        {
            return 0;
        }
    }

    private static string FormatUptime()
    {
        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        return $"{uptime.Days} д {uptime.Hours} ч {uptime.Minutes} мин";
    }

    private static (ulong total, ulong available) GetMemory()
    {
        var status = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status))
            return (0, 0);
        return (status.ullTotalPhys, status.ullAvailPhys);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);
}
