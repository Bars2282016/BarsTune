using BarsTune.Models;
using BarsTune.Services;
using Microsoft.Win32;

namespace BarsTune.Tests;

/// <summary>Фабрика тестовых твиков: настоящий каталог в тестах не применяется.</summary>
internal static class TestCatalog
{
    public const string RootKey = @"Software\BarsTuneTests";

    public static string NewRegistryPath() => $@"HKCU\{RootKey}\{Guid.NewGuid():N}";

    /// <summary>Обратимый твик: пишет DWord, прежнее значение уходит в журнал.</summary>
    public static Tweak RegistryTweak(string path, string id = "test-reg", string name = "Тестовый реестр") => new()
    {
        Id = id,
        Name = name,
        Category = "Тест",
        Risk = "low",
        Apply =
        {
            new TweakAction
            {
                Type = "registry",
                Path = path,
                Name = "Value",
                Kind = "DWord",
                Value = "1"
            }
        },
        Revert =
        {
            new TweakAction
            {
                Type = "registry",
                Path = path,
                Name = "Value",
                Kind = "DWord",
                Value = "0"
            }
        }
    };

    /// <summary>Удаляет значение реестра. Откат должен вернуть его из журнала.</summary>
    public static Tweak DeleteRegistryTweak(string path, string id = "test-del", string name = "Тестовое удаление") => new()
    {
        Id = id,
        Name = name,
        Category = "Тест",
        Risk = "low",
        Apply =
        {
            new TweakAction
            {
                Type = "registry",
                Path = path,
                Name = "Value",
                Delete = true
            }
        }
    };

    /// <summary>Только команда, как у гибернации: журнала не пишет, но откат возможен.</summary>
    public static Tweak Command(string id = "test-cmd", string name = "Тестовая команда") => new()
    {
        Id = id,
        Name = name,
        Category = "Тест",
        Risk = "low",
        Apply = { new TweakAction { Type = "command", Command = "cmd /c exit 0" } },
        Revert = { new TweakAction { Type = "command", Command = "cmd /c exit 0" } }
    };

    /// <summary>Необратимый твик, как удаление Cortana: возвращать нечего.</summary>
    public static Tweak Irreversible(string id = "test-irr", string name = "Необратимый тест") => new()
    {
        Id = id,
        Name = name,
        Category = "Тест",
        Risk = "low",
        Irreversible = true,
        Apply = { new TweakAction { Type = "command", Command = "cmd /c exit 0" } },
        Revert = { }
    };

    public static void CleanupRegistry()
    {
        try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(RootKey, throwOnMissingSubKey: false); }
        catch { }
    }
}
