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
    public void HotWaterHeatingBeforeTheWindowIsBoughtToo()
    {
        var peak = new PeakPrep.Peak(At(16), At(20), At(17), 0.245);
        var buy = Prices(_ => 0.09);
        var without = PeakPrep.PlanResell(On, peak, Input(90, 0.09, buy));
        var with = PeakPrep.PlanResell(On, peak, Input(90, 0.09, buy) with { HotWaterKwh = 6.9 });
        Assert.True(with.Plan.Buy, with.Plan.Reason);
        Assert.Equal(without.Plan.ShortfallKwh + 6.9, with.Plan.ShortfallKwh, 2);
        Assert.Contains("hot water heating 6.9 kWh", with.Plan.Reason);
    }

    [Fact]
    public void HotWaterIsNettedAgainstSolarAndDoesNotRaiseThePriceCeiling()
    {
        var peak = new PeakPrep.Peak(At(16), At(20), At(17), 0.245);
        var plenty = PeakPrep.PlanResell(On, peak, Input(60, 0.09, Prices(_ => 0.09), solarKw: 12) with { HotWaterKwh = 6.9 });
        Assert.False(plenty.Plan.Buy);
        var dear = PeakPrep.PlanResell(On, peak, Input(60, 0.16, Prices(_ => 0.16)) with { HotWaterKwh = 6.9 });
        Assert.False(dear.Plan.Buy);
    }

    [Fact]
    public void ExpectedHeatingCountsFullOnSolarDaysAndOnlyMinimalOnGridDays()
    {
        Assert.Equal(6.86, HotWaterPlanner.ExpectedHeatingKwhBefore(22.8, 10.25, 16, 0.12, false, true), 2);
        Assert.Equal(4.46, HotWaterPlanner.ExpectedHeatingKwhBefore(22.8, 10.25, 16, 0.12, false, false), 2);
        Assert.Equal(0, HotWaterPlanner.ExpectedHeatingKwhBefore(80, 10.25, 16, 0.12, true, true));
        Assert.Equal(0, HotWaterPlanner.ExpectedHeatingKwhBefore(61, 10.25, 16, 0.12, false, false));
        Assert.Equal(0, HotWaterPlanner.ExpectedHeatingKwhBefore(null, 10.25, 16, 0.12, false, true));
        Assert.Equal(4.46, HotWaterPlanner.ExpectedHeatingKwhBefore(22.8, 12, 16, 0.12, false, true), 2);
        Assert.Equal(6.86, HotWaterPlanner.ExpectedHeatingKwhBefore(22.8, 12, 16, 0.12, true, true), 2);
        Assert.Equal(4.46, HotWaterPlanner.ExpectedHeatingKwhBefore(22.8, 10, 11, 0.12, true, true), 2);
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

    private static readonly PeakPrep.Settings Pace = new(true, 16, 20, true, 11, 3, false, 0.05, 0.01, true, 10);

    [Fact]
    public void PacesTheSurplusToLastUntilJustBeforeTheWindowEnds()
    {
        // 16:00 with 24 kWh surplus: 24 x 0.95 / 3.833 h = 5.95 kW export, plus 0.5 kW house load.
        var p = PeakPrep.PaceLimit(At(16), Pace, 24, 500, 1000);
        Assert.NotNull(p);
        Assert.InRange(p!.LimitWatts, 6400, 6600);
        Assert.Contains("19:50", p.Text);

        // Later in the window the same surplus is spread over less time, so the limit rises.
        Assert.True(PeakPrep.PaceLimit(At(18), Pace, 24, 500, 1000)!.LimitWatts > p.LimitWatts);
    }

    [Fact]
    public void DoesNotPaceOutsideTheWindowOnWeekendsOrInTheLastMinutes()
    {
        Assert.Null(PeakPrep.PaceLimit(At(15, 30), Pace, 24, 500, 1000));
        Assert.Null(PeakPrep.PaceLimit(At(20, 5), Pace, 24, 500, 1000));
        Assert.Null(PeakPrep.PaceLimit(At(19, 45), Pace, 24, 500, 1000));
        Assert.Null(PeakPrep.PaceLimit(At(16, 0, 5), Pace, 24, 500, 1000));
        Assert.Null(PeakPrep.PaceLimit(At(17), Pace with { PaceEnabled = false }, 24, 500, 1000));
        Assert.Null(PeakPrep.PaceLimit(At(17), Pace, 0.1, 500, 1000));
    }

    [Fact]
    public void PaceNeverGoesBelowTheMinimumLimit()
    {
        Assert.Equal(1000, PeakPrep.PaceLimit(At(16), Pace, 0.5, 0, 1000)!.LimitWatts);
    }

    [Fact]
    public void BiasDiscountLowersThePeakButNeverRaisesIt()
    {
        var feedIn = Prices(h => h is >= 16 and < 20 ? 0.50 : 0.08);
        var biasLow = new ForecastBiasReport
        {
            Buckets = new List<BucketBias> { new() { Bucket = "4-8h", Count = 50, MeanError = -0.20, MeanAbsError = 0.2 }, new() { Bucket = "8h+", Count = 50, MeanError = -0.20, MeanAbsError = 0.2 } }
        };
        var biasHigh = new ForecastBiasReport
        {
            Buckets = new List<BucketBias> { new() { Bucket = "4-8h", Count = 50, MeanError = 0.20, MeanAbsError = 0.2 }, new() { Bucket = "8h+", Count = 50, MeanError = 0.20, MeanAbsError = 0.2 } }
        };

        var raw = PeakPrep.Find(At(10), On, feedIn)!;
        var discounted = PeakPrep.Find(At(10), On, feedIn, biasLow)!;
        Assert.Equal(0.50, raw.Price, 3);
        Assert.Equal(0.30, discounted.Price, 3);
        Assert.Equal(0.50, discounted.RawPrice, 3);
        Assert.Contains("discounted", PeakPrep.StatusText(On, discounted, At(10)));
        Assert.Equal(0.50, PeakPrep.Find(At(10), On, feedIn, biasHigh)!.Price, 3);
    }
}
