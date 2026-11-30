using System.IO;
using BarsTune.Models;
using BarsTune.Services;

namespace BarsTune.Tests;

/// <summary>Регрессия по требованиям к каталогу и режимам.</summary>
[Collection("Sequential")]
public sealed class CatalogTests
{
    private static IReadOnlyList<Tweak> Load()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bt-catalog-" + Guid.NewGuid().ToString("N"));
        try
        {
            var catalog = new TweakService(dir).LoadCatalog();
            Assert.NotEmpty(catalog);
            return catalog;
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void IdsAreUnique()
    {
        var catalog = Load();
        Assert.Equal(catalog.Count, catalog.Select(t => t.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void EveryTweakHasApplyActions()
    {
        foreach (var tweak in Load())
            Assert.NotEmpty(tweak.Apply);
    }

    [Fact]
    public void ActionsHaveRequiredFields()
    {
        foreach (var tweak in Load())
        {
            foreach (var action in tweak.Apply.Concat(tweak.Revert))
            {
                switch (action.Type.ToLowerInvariant())
                {
                    case "registry":
                        Assert.False(string.IsNullOrWhiteSpace(action.Path), $"{tweak.Id}: registry без Path");
                        Assert.False(string.IsNullOrWhiteSpace(action.Name), $"{tweak.Id}: registry без Name");
                        break;
                    case "service":
                        Assert.False(string.IsNullOrWhiteSpace(action.Service), $"{tweak.Id}: service без имени");
                        break;
                    case "command":
                        Assert.False(string.IsNullOrWhiteSpace(action.Command), $"{tweak.Id}: command пустой");
                        break;
                    case "powerplan":
                        Assert.False(string.IsNullOrWhiteSpace(action.Value), $"{tweak.Id}: powerplan без Value");
                        break;
                    default:
                        Assert.Fail($"{tweak.Id}: неизвестный тип действия {action.Type}");
                        break;
                }
            }
        }
    }

    [Fact]
    public void CortanaRemovalIsIrreversible()
    {
        var tweak = Load().Single(t => t.Id == "cortana-remove");
        Assert.True(tweak.Irreversible);
        Assert.Empty(tweak.Revert);
    }

    [Fact]
    public void UtcTimeIsSeparateAndNotInModes()
    {
        var tweak = Load().Single(t => t.Id == "utc-time");
        Assert.Equal("Двойная загрузка", tweak.Category);

        foreach (var mode in TweakModes.All)
            Assert.DoesNotContain("utc-time", mode.TweakIds);
    }

    [Fact]
    public void ModeCountsAndMembershipAreConsistent()
    {
        var catalogIds = Load().Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.Equal(11, TweakModes.Light.Count);
        Assert.Equal(14, TweakModes.Normal.Count);
        Assert.Equal(19, TweakModes.Max.Count);

        foreach (var mode in TweakModes.All)
        {
            Assert.Equal(mode.Count, mode.TweakIds.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.All(mode.TweakIds, id => Assert.Contains(id, catalogIds));

            // Cortana удаляется во всех трёх режимах.
            Assert.Contains("cortana-remove", mode.TweakIds);
        }
    }

    [Fact]
    public void DescriptionsAreHonest()
    {
        var catalog = Load();

        var telemetry = catalog.Single(t => t.Id == "telemetry").Description;
        Assert.Contains("AllowTelemetry", telemetry);
        Assert.Contains("DiagTrack", telemetry);

        var hibernation = catalog.Single(t => t.Id == "hibernation").Description;
        Assert.Contains("быстрый запуск", hibernation);
    }
}
