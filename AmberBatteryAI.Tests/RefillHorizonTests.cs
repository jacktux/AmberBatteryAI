using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class RefillHorizonTests
{
    private static DateTime At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, DateTimeKind.Local);

    private static List<SocPlanner.SolarSlot> Solar() =>
        Enumerable.Range(0, 48).Select(i => new SocPlanner.SolarSlot(At(2, 0).AddMinutes(30 * i), 0)).ToList()
            .Concat(Enumerable.Range(0, 24).Select(i => new SocPlanner.SolarSlot(At(3, 6).AddMinutes(30 * i), 6.0)))
            .ToList();

    [Fact]
    public void NoCutoffWithoutATomorrowForecast()
    {
        Assert.Null(RefillHorizon.Cutoff(At(2, 20, 20), false, Solar(), 0.9, 1.0, 0.6, 7.5, 1.5));
    }

    [Fact]
    public void CutoffIsTomorrowsTakeoverWhenTonightsSurplusIsReplaced()
    {
        var cut = RefillHorizon.Cutoff(At(2, 20, 20), true, Solar(), 0.9, 1.0, 0.6, 7.5, 1.5);
        Assert.NotNull(cut);
        var local = cut!.Value.LocalDateTime;
        Assert.Equal(3, local.Day);
        Assert.InRange(local.Hour, 6, 10);
    }

    [Fact]
    public void NoCutoffBeforeTodaysTakeover()
    {
        Assert.Null(RefillHorizon.Cutoff(At(3, 5, 0), true, Solar(), 0.9, 1.0, 0.6, 7.5, 1.5));
    }

    [Fact]
    public void OnlyWhatTomorrowsSolarCannotReplaceIsKept()
    {
        Assert.Equal(1.7, RefillHorizon.KeepKwh(34, 32.3), 2);
        Assert.Equal(0, RefillHorizon.KeepKwh(30, 32.3));
        Assert.Equal(34, RefillHorizon.KeepKwh(34, -1));
    }

    [Fact]
    public void TrimDropsLaterPricesButNeverEverything()
    {
        var slots = new List<ExportPricePlanner.Slot> { new(new DateTimeOffset(At(2, 21)), 0.15), new(new DateTimeOffset(At(3, 19, 30)), 0.597) };
        var (kept, trimmed) = RefillHorizon.Trim(slots, new DateTimeOffset(At(3, 8)));
        Assert.True(trimmed);
        Assert.Single(kept);

        var (all, trimmedAll) = RefillHorizon.Trim(slots, new DateTimeOffset(At(2, 10)));
        Assert.False(trimmedAll);
        Assert.Equal(2, all.Count);
        Assert.False(RefillHorizon.Trim(slots, null).Trimmed);
    }
}
