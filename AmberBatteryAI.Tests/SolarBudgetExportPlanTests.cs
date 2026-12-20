using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class SolarBudgetTests
{
    [Fact]
    public void NetIsHaircutSolarTimesConfidenceMinusTheLoadUntil18()
    {
        var b = SolarBudget.At(remainingKwh: 20, avgLoadKw: 0.9, daytimeLoadKw: 1.0, hourOfDay: 12, confidence: 0.6);
        Assert.Equal(20 * 0.9 * 0.6 - 1.0 * 6, b.NetKwh, 9);
    }

    [Fact]
    public void TheHigherOfAverageAndDaytimeLoadIsUsed()
    {
        Assert.Equal(0 - 2.5 * 4, SolarBudget.At(0, 2.5, 1.0, 14, 0.6).NetKwh, 9);
        Assert.Equal(0 - 1.0 * 4, SolarBudget.At(0, 0.4, 1.0, 14, 0.6).NetKwh, 9);
    }

    [Theory]
    [InlineData(18)]
    [InlineData(19.5)]
    [InlineData(23.99)]
    public void AtOrAfter18TheLoadTermIsZero(double hour)
    {
        var b = SolarBudget.At(10, 1, 1, hour, 0.5);
        Assert.Equal(0, b.HoursTo18);
        Assert.Equal(10 * 0.9 * 0.5, b.NetKwh, 9);
    }

    [Fact]
    public void BeforeMidnightHoursStillCountDownFromTheCurrentHour()
    {
        Assert.Equal(18, SolarBudget.At(0, 1, 1, 0, 0.6).HoursTo18);
        Assert.Equal(12, SolarBudget.At(0, 1, 1, 6, 0.6).HoursTo18);
    }

    [Fact]
    public void NegativeNetIsKeptByNetKwhAndFlooredByTheOtherAccessor()
    {
        var b = SolarBudget.At(0, 1, 1, 10, 0.6);
        Assert.True(b.NetKwh < 0);
        Assert.Equal(0, b.NetKwhNotBelowZero);
        Assert.Equal(b.NetKwh, SolarBudget.At(0, 1, 1, 10, 0.6).NetKwh);
    }

    [Fact]
    public void PositiveNetPassesThroughTheFlooredAccessor()
    {
        var b = SolarBudget.At(50, 1, 1, 12, 1.0);
        Assert.Equal(b.NetKwh, b.NetKwhNotBelowZero);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(0.5, 10)]
    [InlineData(1, 20)]
    [InlineData(2, 20)]
    public void ScalingClampsTheArrivedShareToZeroToOne(double ratio, double expectedRemaining)
    {
        Assert.Equal(expectedRemaining, SolarBudget.At(20, 1, 1, 12, 0.6).Scaled(ratio).RemainingKwh, 9);
    }

    [Fact]
    public void ScalingNeverChangesTheLoadOrHoursOrConfidence()
    {
        var a = SolarBudget.At(20, 1.2, 1, 9, 0.7);
        var b = a.Scaled(0.5);
        Assert.Equal((a.AvgLoadKw, a.DaytimeLoadKw, a.HoursTo18, a.Confidence), (b.AvgLoadKw, b.DaytimeLoadKw, b.HoursTo18, b.Confidence));
    }

    [Fact]
    public void ZeroConfidenceLeavesOnlyTheLoad()
    {
        Assert.Equal(-1.0 * 8, SolarBudget.At(100, 0.5, 1.0, 10, 0).NetKwh, 9);
    }

    [Fact]
    public void ItMatchesTheLegacyFormulaForAGridOfInputs()
    {
        foreach (double rem in new[] { 0.0, 3.5, 25 })
        foreach (double load in new[] { 0.3, 0.9, 3 })
        foreach (double hour in new[] { 0.0, 7.25, 17.99, 18, 22 })
        foreach (double conf in new[] { 0.1, 0.6, 1.0 })
        {
            double legacy = rem * 0.9 * conf - Math.Max(load, 1.0) * Math.Max(0, 18 - hour);
            Assert.Equal(legacy, SolarBudget.At(rem, load, 1.0, hour, conf).NetKwh, 9);
        }
    }
}

public class ExportPlanTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 19, 0, 0, TimeSpan.FromHours(10));
    private static readonly MiddayExport.Settings NoMidday = new(0, 8, 10, 14);

    private static ExportPlanInput Input(IReadOnlyList<ExportPricePlanner.Slot>? slots = null, double? live = 0.30, double sellable = 10, double surplus = 8,
        MiddayExport.Settings? midday = null, bool penalty = false, PeakPrep.Peak? peak = null, DateTimeOffset? cutoff = null, DateTimeOffset? now = null) =>
        new(slots ?? Slots(0.30, 0.25, 0.20, 0.15), now ?? Now, now ?? Now, live, sellable, surplus, 5, 0.02, 800, 10000, 0.5, midday ?? NoMidday, penalty, peak, cutoff, null);

    private static List<ExportPricePlanner.Slot> Slots(params double[] prices) =>
        prices.Select((p, i) => new ExportPricePlanner.Slot(Now.AddMinutes(30 * i), p)).ToList();

    // ---- E2 midday transform ----------------------------------------------------------------------------------------

    [Fact]
    public void NetThenRestoreIsARoundTripInsideAndOutsideTheWindow()
    {
        var s = new MiddayExport.Settings(0.10, 8, 10, 14);
        var noon = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 17, 12, 0, 0)));
        var slots = new List<ExportPricePlanner.Slot> { new(noon, 0.30), new(noon.AddHours(5), 0.40) };
        var t = new MiddayPriceTransform(s, true, noon);

        var net = t.Net(slots);
        Assert.Equal(0.20, net[0].Value, 9);
        Assert.Equal(0.40, net[1].Value, 9);
        Assert.Equal(slots.Select(x => x.Value), t.Restore(net).Select(x => Math.Round(x.Value, 9)));
    }

    [Fact]
    public void AnInactivePenaltyChangesNothing()
    {
        var t = new MiddayPriceTransform(new(0.10, 8, 10, 14), false, Now);
        var slots = Slots(0.3, 0.2);
        Assert.Equal(slots, t.Net(slots));
        Assert.Equal(0, t.PenaltyNow);
        Assert.Equal(0.25, t.Gross(0.25));
        Assert.Equal(0.30, t.NetLive(0.30));
    }

    [Fact]
    public void LivePriceTransformsInsideTheWindowAndGrossIsItsInverse()
    {
        var noon = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 17, 12, 0, 0)));
        var t = new MiddayPriceTransform(new(0.10, 8, 10, 14), true, noon);

        Assert.Equal(0.10, t.PenaltyNow);
        Assert.Equal(0.20, t.NetLive(0.30)!.Value, 9);
        Assert.Equal(0.30, t.Gross(t.NetLive(0.30)!.Value), 9);
        Assert.Null(t.NetLive(null));
    }

    [Fact]
    public void AMissingLivePriceStaysMissing()
    {
        Assert.Null(new MiddayPriceTransform(NoMidday, false, Now).NetLive(null));
    }

    // ---- E4 hold chain ----------------------------------------------------------------------------------------------

    private static ExportPricePlanner.LookAhead Look(bool hold, double nowPrice = 0.10) => new(hold, null, 0, 0, nowPrice, 0, 0, "x");

    [Fact]
    public void ALookAheadHoldIsLeftAlone()
    {
        var look = Look(true);
        var peak = new PeakPrep.Peak(Now.DateTime, Now.AddHours(2).DateTime, Now.AddHours(1).DateTime, 2.0);
        Assert.Same(look, ExportHoldPolicy.Resolve(look, peak, 0.1, 0));
    }

    [Fact]
    public void NoPeakOrNoLivePriceLeavesTheLookAheadUnchanged()
    {
        var look = Look(false);
        Assert.Same(look, ExportHoldPolicy.Resolve(look, null, 0.1, 0));
        var peak = new PeakPrep.Peak(Now.DateTime, Now.AddHours(2).DateTime, Now.AddHours(1).DateTime, 2.0);
        Assert.Same(look, ExportHoldPolicy.Resolve(look, peak, null, 0));
    }

    [Fact]
    public void APeakWellAboveNowTurnsASellIntoAHold()
    {
        var best = Now.AddHours(1).DateTime;
        var peak = new PeakPrep.Peak(Now.DateTime, Now.AddHours(2).DateTime, best, 2.0);
        var r = ExportHoldPolicy.Resolve(Look(false, 0.10), peak, 0.10, 0);

        Assert.True(r.Hold);
        Assert.Equal(2.0, r.LaterPrice);
        Assert.Equal(Math.Round(2.0 * PeakPrep.PeakTrust, 3), r.LaterDiscountedPrice);
        Assert.Equal("holding for the premium sell window", r.Reason);
        Assert.Equal(new DateTimeOffset(best), r.LaterTime);
    }

    [Fact]
    public void ASpikeLivePriceBeatsThePeakHold()
    {
        var peak = new PeakPrep.Peak(Now.DateTime, Now.AddHours(2).DateTime, Now.AddHours(1).DateTime, 9.0);
        Assert.False(ExportHoldPolicy.Resolve(Look(false, 0.10), peak, ExportPricePlanner.SpikeDollars + 0.1, 0).Hold);
    }

    [Fact]
    public void ThePenaltyIsAddedBackBeforeThePeakCheck()
    {
        var peak = new PeakPrep.Peak(Now.DateTime, Now.AddHours(2).DateTime, Now.AddHours(1).DateTime, 9.0);
        double spike = ExportPricePlanner.SpikeDollars;
        Assert.True(ExportHoldPolicy.Resolve(Look(false, 0.10), peak, spike - 0.05, 0).Hold);
        Assert.False(ExportHoldPolicy.Resolve(Look(false, 0.10), peak, spike - 0.05, 0.10).Hold);
    }

    // ---- F8 export stop ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(40, 2, 20, 95, 42, 42)]
    [InlineData(10, 2, 20, 95, 12, 20)]
    [InlineData(94.4, 2, 20, 95, 96.4, 95)]
    [InlineData(99, 2, 20, 95, 100, 95)]
    [InlineData(40.4, 2, 20, 95, 42.4, 42)]
    [InlineData(40.6, 2, 20, 95, 42.6, 43)]
    [InlineData(40, 0, 20, 95, 40, 40)]
    public void ExportStopIsComputedOnceWithBothValues(double floor, double margin, double min, double max, double expectedRaw, double expectedPlanned)
    {
        var s = ExportStop.From(floor, margin, min, max);
        Assert.Equal(expectedRaw, s.Unclamped, 9);
        Assert.Equal(expectedPlanned, s.Planned);
    }

    [Fact]
    public void TheUnclampedStopNeverExceedsOneHundred()
    {
        Assert.Equal(100, ExportStop.From(150, 10, 20, 95).Unclamped);
    }

    // ---- E3 slot pipeline -------------------------------------------------------------------------------------------

    [Fact]
    public void PrepareSlotsNetsThePenaltyThenTrimsAtTheCutoff()
    {
        var slots = Slots(0.3, 0.3, 0.3, 0.3);
        var transform = new MiddayPriceTransform(NoMidday, false, Now);
        var (kept, trimmed) = ExportPlanner.PrepareSlots(slots, transform, Now.AddMinutes(45), null, Now);

        Assert.True(trimmed);
        Assert.Equal(2, kept.Count);
    }

    [Fact]
    public void PrepareSlotsKeepsEverythingWithoutACutoff()
    {
        var (kept, trimmed) = ExportPlanner.PrepareSlots(Slots(0.3, 0.2), new MiddayPriceTransform(NoMidday, false, Now), null, null, Now);
        Assert.False(trimmed);
        Assert.Equal(2, kept.Count);
    }

    // ---- the plan ---------------------------------------------------------------------------------------------------

    [Fact]
    public void NoSlotsGivesNoSlotsStatus()
    {
        var p = ExportPlanner.Plan(Input(slots: []));
        Assert.Equal(ExportPlanStatus.NoSlots, p.Status);
        Assert.Null(p.Envelope);
    }

    [Fact]
    public void AReadyPlanCarriesAWindowAPriceALimitAndAnEnvelope()
    {
        var p = ExportPlanner.Plan(Input());

        Assert.Equal(ExportPlanStatus.Ready, p.Status);
        Assert.Contains("look-ahead:", p.Window);
        Assert.Contains("export ramp:", p.Window);
        Assert.True(p.PowerLimitWatts > 0);
        Assert.NotNull(p.Envelope);
        Assert.Equal(p.Hold, p.Envelope!.CodeHold);
        Assert.Equal(p.Threshold, p.Envelope.CodeThreshold, 9);
        Assert.Equal(p.HoldLimitWatts, p.Envelope.HoldLimitWatts);
        Assert.Equal(p.SellNowLimitWatts, p.Envelope.SellNowLimitWatts);
    }

    [Fact]
    public void ThePlannedPriceIsGrossAndRoundedToThreePlaces()
    {
        var p = ExportPlanner.Plan(Input());
        Assert.Equal(Math.Round(p.Threshold, 3), p.Price);
    }

    [Fact]
    public void TheMiddayPenaltyIsShownInTheWindowTextAndAddedBackToThePrice()
    {
        var noon = new DateTimeOffset(2026, 11, 17, 12, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 17, 12, 0, 0)));
        var slots = Enumerable.Range(0, 4).Select(i => new ExportPricePlanner.Slot(noon.AddMinutes(30 * i), 0.30)).ToList();
        var settings = new MiddayExport.Settings(0.10, 8, 10, 14);

        var p = ExportPlanner.Plan(Input(slots: slots, live: 0.30, midday: settings, penalty: true, now: noon));

        Assert.Contains("net of the", p.Window);
        Assert.Equal(Math.Round(p.Threshold + 0.10, 3), p.Price);
        Assert.Equal(0.10, p.Envelope!.PriceOffset, 9);
    }

    [Fact]
    public void ACutoffAddsTheIgnoredPricesNoteWhenSlotsAreTrimmed()
    {
        var p = ExportPlanner.Plan(Input(slots: Slots(0.3, 0.3, 0.3, 0.3), cutoff: Now.AddMinutes(45)));
        Assert.Contains("are ignored because tomorrow's solar refills the battery", p.Window);
    }

    [Fact]
    public void APeakAheadTurnsTheLookAheadIntoAHold()
    {
        var peak = new PeakPrep.Peak(Now.AddHours(1).DateTime, Now.AddHours(3).DateTime, Now.AddHours(2).DateTime, 3.0);
        var p = ExportPlanner.Plan(Input(slots: Slots(0.10, 0.10, 0.10, 0.10), live: 0.10, peak: peak));

        Assert.True(p.Hold);
        Assert.Contains("holding for the premium sell window", p.Window);
    }

    [Fact]
    public void TheHoldAndSellNowLimitsAreBothExposedForTheLevers()
    {
        var p = ExportPlanner.Plan(Input());
        Assert.InRange(p.HoldLimitWatts, 0, 10000);
        Assert.InRange(p.SellNowLimitWatts, 0, 10000);
    }

    [Fact]
    public void ThePlanIsDeterministic()
    {
        Assert.Equal(ExportPlanner.Plan(Input()).Window, ExportPlanner.Plan(Input()).Window);
        Assert.Equal(ExportPlanner.Plan(Input()).Price, ExportPlanner.Plan(Input()).Price);
    }
}
