using BarsTune.Services;

namespace BarsTune.Tests;

/// <summary>Упавший твик не должен держать режим в состоянии «можно применить»:
/// иначе кнопка вечно предлагает повторить одну и ту же ошибку.</summary>
public sealed class ModeCountsTests
{
    private static HashSet<string> Set(params string[] ids) =>
        new(ids, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void FailedTweakIsNotCountedAsPending()
    {
        var applied = Set(TweakModes.Light.TweakIds
            .Where(id => id != "widgets")
            .ToArray());

        var counts = TweakModes.Count(TweakModes.Light, applied, Set("widgets"));

        Assert.Equal(11, counts.Total);
        Assert.Equal(10, counts.Applied);
        Assert.Equal(1, counts.Failed);
        Assert.Equal(0, counts.Pending);
        Assert.False(counts.CanApply);
        Assert.True(counts.CanRevert);
        Assert.Equal("1 из 11 не применилось", counts.ApplyLabel);
    }

    [Fact]
    public void PartialApplyStillOffersApply()
    {
        var applied = Set(TweakModes.Light.TweakIds
            .Where(id => id != "widgets")
            .ToArray());

        var counts = TweakModes.Count(TweakModes.Light, applied, Set());

        Assert.Equal(1, counts.Pending);
        Assert.True(counts.CanApply);
        Assert.Equal("Применить", counts.ApplyLabel);
    }

    [Fact]
    public void AllAppliedShowsAlreadyApplied()
    {
        var counts = TweakModes.Count(
            TweakModes.Light,
            Set(TweakModes.Light.TweakIds.ToArray()),
            Set());

        Assert.Equal(0, counts.Pending);
        Assert.False(counts.CanApply);
        Assert.Equal("Уже применено", counts.ApplyLabel);
    }

    [Fact]
    public void FailedTweakThatLaterSucceededIsNotCountedAsFailed()
    {
        var counts = TweakModes.Count(
            TweakModes.Light,
            Set(TweakModes.Light.TweakIds.ToArray()),
            Set("widgets"));

        Assert.Equal(0, counts.Failed);
        Assert.Equal("Уже применено", counts.ApplyLabel);
    }

    [Fact]
    public void NothingAppliedOffersApplyAndHidesRevert()
    {
        var counts = TweakModes.Count(TweakModes.Light, Set(), Set());

        Assert.Equal(11, counts.Pending);
        Assert.True(counts.CanApply);
        Assert.False(counts.CanRevert);
        Assert.Equal("Применить", counts.ApplyLabel);
    }
}
