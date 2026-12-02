using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class PeakPrepTests
{
    // Wednesday 2 December 2026.
    private static DateTime At(int hour, int minute = 0, int day = 2, int month = 12) => new(2026, month, day, hour, minute, 0, DateTimeKind.Local);
    private static readonly PeakPrep.Settings On = new(true, 16, 20, true, 11, 3, true, 0.05, 0.01);

    private static List<PricePoint> Prices(Func<int, double> byHour, int day = 2)
    {
        var list = new List<PricePoint>();
        for (var t = At(0, 0, day); t < At(0, 0, day).AddDays(1); t = t.AddMinutes(30))
            list.Add(new PricePoint(new DateTimeOffset(t), byHour(t.Hour)));
        return list;
    }

    [Fact]
    public void ActiveOnlyOnWeekdaysInTheSeason()
    {
        Assert.True(PeakPrep.IsActiveDay(At(12), On));
        Assert.False(PeakPrep.IsActiveDay(At(12, 0, 5), On));
        Assert.False(PeakPrep.IsActiveDay(At(12, 0, 2, 6), On));
        Assert.True(PeakPrep.IsActiveDay(At(12, 0, 2, 2), On));
    }

    [Fact]
    public void FindsTheBestWindowPriceOnlyBeforeTheWindow()
    {
        var feedIn = Prices(h => h is >= 16 and < 20 ? 0.24 : 0.08);
        var peak = PeakPrep.Find(At(10), On, feedIn);
        Assert.NotNull(peak);
        Assert.Equal(0.24, peak!.Price, 3);
        Assert.Null(PeakPrep.Find(At(16, 5), On, feedIn));
        Assert.Null(PeakPrep.Find(At(10), On with { Enabled = false }, feedIn));
    }

    [Fact]
    public void HoldsForThePeakUnlessSpiking()
    {
        var peak = new PeakPrep.Peak(At(16), At(20), At(17), 0.24);
        Assert.True(PeakPrep.ShouldHold(peak, 0.10, 0.10));
        Assert.False(PeakPrep.ShouldHold(peak, 0.23, 0.23));
        Assert.False(PeakPrep.ShouldHold(peak, 0.60, 0.60));
        Assert.False(PeakPrep.ShouldHold(null, 0.10, 0.10));
    }

    private static PeakPrep.ResellInput Input(double soc, double? buyNow, IReadOnlyList<PricePoint> buy, double solarKw = 0) =>
        new(At(10), soc, 40, 100, 0.25,
            Enumerable.Range(0, 12).Select(i => new SocPlanner.SolarSlot(At(10).AddMinutes(30 * i), solarKw)).ToList(),
            0.6, 1.0, buy, buyNow, 5, 0.01);

    [Fact]
    public void BuysTheShortfallInTheCheapestSlotsWhenThePeakPays()
    {
        var peak = new PeakPrep.Peak(At(16), At(20), At(17), 0.245);
        var buy = Prices(h => h is >= 11 and < 13 ? 0.08 : 0.20);

        var wait = PeakPrep.PlanResell(On, peak, Input(60, 0.20, buy));
        Assert.False(wait.Plan.Buy);
        Assert.Equal(At(11), wait.NextWindowStart);

        var now = PeakPrep.PlanResell(On, peak, new PeakPrep.ResellInput(At(11, 5), 60, 40, 100, 0.25, Input(60, 0.08, buy).SolarSlots, 0.6, 1.0, buy, 0.08, 5, 0.01));
        Assert.True(now.Plan.Buy, now.Plan.Reason);
        Assert.True(now.Plan.TargetSocPercent > 60);
    }

    [Fact]
    public void DoesNotBuyWhenThePeakDoesNotBeatTheBuyPriceAfterCosts()
    {
        var peak = new PeakPrep.Peak(At(16), At(20), At(17), 0.245);
        var plan = PeakPrep.PlanResell(On, peak, Input(60, 0.19, Prices(_ => 0.19)));
        Assert.False(plan.Plan.Buy);
        Assert.Contains("cheapest slot", plan.Plan.Reason);
    }

    [Fact]
    public void DoesNotBuyWhenSolarWillFillTheBattery()
    {
        var peak = new PeakPrep.Peak(At(16), At(20), At(17), 0.245);
        var plan = PeakPrep.PlanResell(On, peak, Input(60, 0.05, Prices(_ => 0.05), solarKw: 12));
        Assert.False(plan.Plan.Buy);
        Assert.Contains("solar", plan.Plan.Reason);
    }

    [Fact]
    public void ResellOffNeverBuys()
    {
        var peak = new PeakPrep.Peak(At(16), At(20), At(17), 0.245);
        Assert.False(PeakPrep.PlanResell(On with { ResellEnabled = false }, peak, Input(60, 0.05, Prices(_ => 0.05))).Plan.Buy);
    }
}
