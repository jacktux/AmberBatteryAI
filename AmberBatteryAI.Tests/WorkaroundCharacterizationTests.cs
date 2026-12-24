using System.Text.Json;
using AmberBatteryAI.Models;
using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

// Characterization tests for docs/REFACTOR_PLAN.md section 1. They pin what the code does today so the 2.0.0 refactor
// cannot change it silently. A failing test here means behaviour changed; decide deliberately before editing the expectation.
// Behaviour that is private to BatteryOptimizerWorker (spike override, 9.99 fallback, hot water Full/Minimal forcing,
// clamps, PriceGuard margins, grid-buy precedence) can only be pinned once Phase 0.1 adds the whole-cycle golden tests.
public class WorkaroundCharacterizationTests
{
    private static readonly DateTimeOffset Noon = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private static List<ExportPricePlanner.Slot> Slots(DateTimeOffset start, double minutesStep, params double[] values) =>
        values.Select((v, i) => new ExportPricePlanner.Slot(start.AddMinutes(i * minutesStep), v)).ToList();

    // ---- F1/F4/F5: floor and low-solar days -------------------------------------------------------------------------

    [Fact]
    public void FloorSwitchesFormulaExactlyAt06And18()
    {
        Assert.Equal(24, SocPlanner.FloorKwh(40, 1, 0, 0, 18), 2);      // overnight: 30% of 40 + 12 h x 1 kW
        Assert.Equal(24, SocPlanner.FloorKwh(40, 1, 0, 0, 17.99), 2);   // daytime: required at 18:00 with no solar
        Assert.Equal(12.01, SocPlanner.FloorKwh(40, 1, 0, 0, 5.99), 2); // 0.01 h before the morning target
        Assert.Equal(24, SocPlanner.FloorKwh(40, 1, 0, 0, 6), 2);       // from 06:00 the daytime formula applies again
    }

    [Fact]
    public void NegativeNetSolarCountsAsZeroAndHeatingReserveIsPaidFromSolarFirst()
    {
        Assert.Equal(SocPlanner.FloorKwh(40, 1, 0, 0, 10), SocPlanner.FloorKwh(40, 1, -25, 0, 10));
        Assert.Equal(24, SocPlanner.FloorKwh(40, 1, 5, 8, 10), 2);      // 5 kWh of solar < 8 kWh heating: no relief
        Assert.Equal(21, SocPlanner.FloorKwh(40, 1, 11, 8, 10), 2);     // 3 kWh left over lowers the floor
    }

    [Fact]
    public void FloorIsCappedAtCapacityAndNeverBelowTheConserveTarget()
    {
        Assert.Equal(40, SocPlanner.FloorKwh(40, 5, 0, 0, 20), 2);
        Assert.Equal(2, SocPlanner.FloorKwh(40, 0, 1000, 0, 10, 5), 2);   // conserve 5% is honoured: 5% of 40
        Assert.Equal(12, SocPlanner.FloorKwh(40, -2, 0, 0, 20), 2);       // negative load is ignored
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(5, 5)]
    [InlineData(10, 10)]
    [InlineData(35, 35)]
    [InlineData(150, 100)]
    [InlineData(double.NaN, 30)]
    [InlineData(double.PositiveInfinity, 30)]
    public void EffectiveHardFloorFollowsTheConserveTarget(double conserve, double expected) =>
        Assert.Equal(expected, SocPlanner.EffectiveHardFloorPercent(conserve));

    [Fact]
    public void RequiredKwhAt18IsCappedAtCapacityAndIgnoresNegativeLoad()
    {
        Assert.Equal(40, SocPlanner.RequiredKwhAt18(40, 5, 30), 2);
        Assert.Equal(12, SocPlanner.RequiredKwhAt18(40, -1, 30), 2);
    }

    [Fact]
    public void HourlyFloorNeedsASolarForecast()
    {
        Assert.Null(SocPlanner.HourlyFloorKwh(40, new DateTime(2025, 1, 15, 12, 0, 0), new List<SocPlanner.SolarSlot>(), 0.9, 1.0, 0, 0.6));
    }

    [Fact]
    public void LowSolarDayGivesAHigherFloorThanAGoodSolarDay()
    {
        var now = new DateTime(2025, 1, 15, 9, 0, 0);
        List<SocPlanner.SolarSlot> Day(double kw)
        {
            var slots = new List<SocPlanner.SolarSlot>();
            for (var t = now.Date.AddHours(6); t < now.Date.AddDays(2); t = t.AddMinutes(30))
                slots.Add(new SocPlanner.SolarSlot(t, t.Hour is >= 7 and < 17 ? kw : 0));
            return slots;
        }

        double good = SocPlanner.HourlyFloorKwh(40, now, Day(6), 0.9, 1.0, 0, 0.6)!.Value;
        double poor = SocPlanner.HourlyFloorKwh(40, now, Day(0.2), 0.9, 1.0, 0, 0.6)!.Value;
        Assert.True(poor > good, $"poor {poor} should exceed good {good}");
        Assert.True(poor >= 8, "never below the 20% hard floor");
        Assert.True(poor <= 40);
    }

    [Fact]
    public void MorningTakeoverFallsBackWhenTheForecastHasNoMorning()
    {
        var six = new DateTime(2025, 1, 16, 6, 0, 0);
        Assert.Equal(six.Date.AddHours(7.5), SocPlanner.MorningSolarTakeover(six, new List<SocPlanner.SolarSlot>(), 0.9, 1.0, 0.6));
        Assert.Equal(six.Date.AddHours(10), SocPlanner.MorningSolarTakeover(six, new List<SocPlanner.SolarSlot>(), 0.9, 1.0, 0.6, 99));
        Assert.Equal(six.Date.AddHours(6), SocPlanner.MorningSolarTakeover(six, new List<SocPlanner.SolarSlot>(), 0.9, 1.0, 0.6, 1));
    }

    [Fact]
    public void MorningTakeoverOnADayWhereSolarNeverCoversTheLoadIsTheEndOfTheSearch()
    {
        var six = new DateTime(2025, 1, 16, 6, 0, 0);
        var slots = Enumerable.Range(0, 12).Select(i => new SocPlanner.SolarSlot(six.AddMinutes(30 * i), 0.1)).ToList();
        Assert.Equal(six.AddHours(SocPlanner.MaxMorningSolarSearchHours), SocPlanner.MorningSolarTakeover(six, slots, 0.9, 1.0, 0.6));
    }

    // ---- F8/F9: stop SOC boundaries ------------------------------------------------------------------------------------

    [Theory]
    [InlineData(95, 2, 97)]
    [InlineData(99, 2, 100)]
    [InlineData(100, 2, 100)]
    [InlineData(50, -3, 50)]
    public void ExportStartSocIsStopPlusHysteresisCappedAt100(double stop, double hysteresis, double expected) =>
        Assert.Equal(expected, SocPlanner.ExportStartSoc(stop, hysteresis));

    [Theory]
    [InlineData(30, 2, 28)]
    [InlineData(1, 5, 0)]
    [InlineData(40, -2, 40)]
    public void ImportStartSocIsStopMinusHysteresisFlooredAtZero(double stop, double hysteresis, double expected) =>
        Assert.Equal(expected, SocPlanner.ImportStartSoc(stop, hysteresis));

    [Theory]
    [InlineData(50, 2, 53)]
    [InlineData(50.2, 2, 54)]
    [InlineData(97, 2, 100)]
    [InlineData(100, 2, 100)]
    [InlineData(50, 0, 51)]
    public void ImportMinStopSocIsTheLowestTargetThatStillStartsCharging(double soc, double hysteresis, double expected) =>
        Assert.Equal(expected, SocPlanner.ImportMinStopSoc(soc, hysteresis));

    [Fact]
    public void SellableEnergyIsMeasuredFromTheStopLevelNotTheFloor()
    {
        Assert.Equal(11.2, SocPlanner.SellableKwh(20, 8, 40, 2), 2);
        Assert.Equal(0, SocPlanner.SellableKwh(40, 39.9, 40), 2);   // stop level is capped at capacity
        Assert.Equal(0, SocPlanner.SellableKwh(5, 8, 40), 2);
        Assert.Equal(12, SocPlanner.SellableKwh(20, 8, 40, -5), 2); // negative margin counts as 0
    }

    // ---- E6/E7: spikes and negative prices -----------------------------------------------------------------------------

    [Fact]
    public void TheExtremeSpikeThresholdIsDefinedTwiceWithTheSameValue()
    {
        Assert.Equal(PriceWatchRules.SpikeDollars, ExportPricePlanner.ExtremeSpikeDollars);
        Assert.Equal(1.00, ExportPricePlanner.ExtremeSpikeDollars);
    }

    [Fact]
    public void LiveSpikeSellsNowWhateverTheLaterWindowOffers()
    {
        var later = Slots(Noon.AddHours(2), 30, 3.0, 3.0, 3.0);
        var look = ExportPricePlanner.CompareWithLater(later, Noon, 5, livePrice: 1.2);
        Assert.False(look.Hold);
        Assert.Equal("live price is a spike", look.Reason);
    }

    [Fact]
    public void NegativeLivePriceHoldsForAnyPositiveLaterWindow()
    {
        var later = Slots(Noon.AddHours(1), 30, 0.30, 0.30, 0.30, 0.30);
        var look = ExportPricePlanner.CompareWithLater(later, Noon, 5, livePrice: -0.05);
        Assert.True(look.Hold);
        Assert.Equal(0.3, look.LaterPrice, 3);
        Assert.Equal("the later window pays more", look.Reason);
    }

    [Fact]
    public void HoldPriceForANegativeLivePriceStaysAboveLivePlusHysteresisAndMargin()
    {
        var look = new ExportPricePlanner.LookAhead(true, Noon.AddHours(2), 0.20, 0.19, -0.05, 2.5, 1, "the later window pays more");
        Assert.Equal(0.2, ExportPricePlanner.ApplyLookAhead(0.10, look, -0.05, 0.25, 0.02), 3);
        // A forecast maximum below the floor cannot pull the price under live + hysteresis + margin.
        var weak = look with { LaterPrice = -0.5 };
        Assert.Equal(-0.025, ExportPricePlanner.ApplyLookAhead(-0.20, weak, -0.05, -0.30, 0.02), 3);
    }

    [Fact]
    public void SellNowThresholdFollowsALiveMatchOfTheLaterWindow()
    {
        var look = new ExportPricePlanner.LookAhead(false, Noon.AddHours(2), 0.12, 0.11, 0.09, 2.5, 1, ExportPricePlanner.LiveMatchesLaterReason);
        Assert.Equal(0.10, ExportPricePlanner.ApplyLookAhead(0.12, look, 0.10, 0.2), 3);
        Assert.Equal(0.12, ExportPricePlanner.ApplyLookAhead(0.12, look with { Reason = "other" }, 0.10, 0.2), 3);
    }

    [Fact]
    public void ExtremeSpikeGivesFullPowerOnlyAboveOneDollar()
    {
        var later = Slots(Noon.AddHours(1), 30, 0.2, 0.2);
        var spike = ExportPricePlanner.SuggestExportRamp(later, Noon, 1.5, 5, 0.1, 15000, 800);
        Assert.Equal(15000, spike.LimitWatts);
        Assert.Contains("extreme spike", spike.Text);

        var atOne = ExportPricePlanner.SuggestExportRamp(later, Noon, 1.0, 0, 0.1, 15000, 800);
        Assert.Equal(1000, atOne.LimitWatts);
        Assert.Equal("nothing to sell", atOne.Text);
    }

    [Fact]
    public void ThresholdForNegativePricesIsStillMarginBelowTheBestSlot()
    {
        Assert.Equal(-0.11, ExportPricePlanner.SuggestThreshold(Slots(Noon, 30, -0.10), Noon, 0, 5)!.Value, 3);
        Assert.Null(ExportPricePlanner.SuggestThreshold(new List<ExportPricePlanner.Slot>(), Noon, 5, 5));
    }

    [Fact]
    public void DuplicateTimestampSlotsAreSkippedInTheThreshold()
    {
        var slots = new List<ExportPricePlanner.Slot>
        {
            new(Noon, 0.50), new(Noon, 0.10), new(Noon.AddMinutes(30), 0.20)
        };
        // The 0.50 slot has zero length (same time as the next), so it cannot set the price.
        Assert.Equal(0.19, ExportPricePlanner.SuggestThreshold(slots, Noon, 0, 5)!.Value, 3);
    }

    [Fact]
    public void ABriefFiveMinuteBlipIsAveragedAwayBySmoothing()
    {
        var slots = Slots(Noon, 5, 0.10, 1.00, 0.10, 0.10, 0.10, 0.10);
        Assert.Equal(0.25, ExportPricePlanner.Smooth(slots)[0].Value, 3);
    }

    [Theory]
    [InlineData(0, 1.0)]
    [InlineData(4, 1.0)]
    [InlineData(7, 0.9)]
    [InlineData(10, 0.8)]
    [InlineData(24, 0.8)]
    public void HaircutRampsFromFourToTenHours(double hours, double expected) =>
        Assert.Equal(expected, ExportPricePlanner.Haircut(hours), 6);

    [Theory]
    [InlineData(1, 1.0)]
    [InlineData(2, 1.0)]
    [InlineData(3, 0.95)]
    [InlineData(4, 0.9)]
    [InlineData(10, 0.8)]
    public void HorizonFactorRampsFromTwoToFourHoursThenFollowsTheHaircut(double hours, double expected) =>
        Assert.Equal(expected, ExportPricePlanner.HorizonFactor(hours), 6);

    // ---- E2: midday export penalty ----------------------------------------------------------------------------------

    private static DateTimeOffset Local(int hour) =>
        new(2025, 1, 15, hour, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2025, 1, 15, hour, 0, 0)));

    [Fact]
    public void MiddayPenaltyIsTakenOffOnlyInsideTheWindowAndOnlyWhenActive()
    {
        var s = new MiddayExport.Settings(0.05, 2, 10, 14);
        var slots = new List<ExportPricePlanner.Slot> { new(Local(12), 0.20), new(Local(20), 0.20) };

        var active = MiddayExport.Adjust(slots, s, true);
        Assert.Equal(0.15, active[0].Value, 6);
        Assert.Equal(0.20, active[1].Value, 6);

        var inactive = MiddayExport.Adjust(slots, s, false);
        Assert.Equal(0.20, inactive[0].Value, 6);
    }

    [Fact]
    public void MiddayAllowanceBecomesActiveWithinOneKwhOfTheMonthlyPool()
    {
        var s = new MiddayExport.Settings(0.05, 2, 10, 14);
        var asOf = new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(62, MiddayExport.MonthAllowanceKwh(asOf, s));    // 2 kWh/day x 31 days

        Assert.False(MiddayExport.Assess(50, s, asOf).PenaltyActive);
        Assert.True(MiddayExport.Assess(61.5, s, asOf).PenaltyActive);
        Assert.True(MiddayExport.Assess(100, s, asOf).PenaltyActive);

        var off = MiddayExport.Assess(0, new MiddayExport.Settings(0, 2, 10, 14), asOf);
        Assert.False(off.Enabled);
        Assert.Equal("off", off.Text);
    }

    // ---- E3: refill horizon and no-loss sell --------------------------------------------------------------------------

    [Theory]
    [InlineData(10, 4, 6)]
    [InlineData(10, 15, 0)]
    [InlineData(10, -3, 10)]
    public void RefillKeepIsWhatTomorrowsSolarCannotReplace(double room, double net, double expected) =>
        Assert.Equal(expected, RefillHorizon.KeepKwh(room, net));

    [Fact]
    public void RefillTrimKeepsAllSlotsWhenTheCutoffWouldRemoveEverythingOrNothing()
    {
        var slots = Slots(Noon, 30, 0.1, 0.2, 0.3, 0.4);

        Assert.False(RefillHorizon.Trim(slots, null).Trimmed);
        Assert.False(RefillHorizon.Trim(slots, Noon.AddHours(-1)).Trimmed);
        Assert.Equal(4, RefillHorizon.Trim(slots, Noon.AddHours(-1)).Slots.Count);
        Assert.False(RefillHorizon.Trim(slots, Noon.AddHours(5)).Trimmed);

        var (kept, trimmed) = RefillHorizon.Trim(slots, Noon.AddMinutes(45));
        Assert.True(trimmed);
        Assert.Equal(2, kept.Count);
    }

    [Fact]
    public void RefillCutoffIsNullWithoutATomorrowForecast() =>
        Assert.Null(RefillHorizon.Cutoff(new DateTime(2025, 1, 15, 20, 0, 0), false, new List<SocPlanner.SolarSlot>(), 0.9, 1.0, 0.6, 7.5, 1.5));

    [Fact]
    public void BoughtEnergyIsKeptOnlyBelowBreakEvenAndNeverDuringASpike()
    {
        var bought = new BoughtEnergy.Result(5, 0.18);   // break-even feed-in 0.18 / 0.90 = 0.20
        Assert.Equal(5, BoughtEnergy.KeepKwh(bought, 0.10, 1.0));
        Assert.Equal(0, BoughtEnergy.KeepKwh(bought, 0.25, 1.0));
        Assert.Equal(0, BoughtEnergy.KeepKwh(bought, 1.5, 1.0));
        Assert.Equal(0, BoughtEnergy.KeepKwh(bought, null, 1.0));
        Assert.Equal(0, BoughtEnergy.KeepKwh(new BoughtEnergy.Result(0, 0), 0.01, 1.0));
        Assert.Equal(5, BoughtEnergy.KeepKwh(bought, -0.05, 1.0));   // negative feed-in is below any break-even
    }

    [Fact]
    public void NoSamplesMeansNoBoughtEnergy() =>
        Assert.Equal(new BoughtEnergy.Result(0, 0), BoughtEnergy.Compute(Array.Empty<TelemetrySample>(), Noon, 8));

    // ---- G1/G2/G4/G5: grid buy -----------------------------------------------------------------------------------------

    private static GridBuyInput Buy(double? buyNow, double soc, double floor, double cheap, double stretch, double netSolar = 0,
        double? car = null, EvPriority priority = EvPriority.MustCharge, double max = 0.25) =>
        new(buyNow, soc, 40, floor, netSolar, 30, cheap, stretch, max, 100, car, priority);

    [Fact]
    public void ForceChargeReasonsAreStableBecauseTheWorkerMatchesOnAlreadyAt()
    {
        var done = GridBuyPlanner.Force(90, 90, 100, 0.10, 0.25);
        Assert.False(done.Buy);
        Assert.Contains("already at", done.Reason);

        Assert.Contains("already at", GridBuyPlanner.Force(89.5, 90, 100, 0.10, 0.25).Reason);
        Assert.DoesNotContain("already at", GridBuyPlanner.Force(50, 90, 100, null, 0.25).Reason);
        Assert.DoesNotContain("already at", GridBuyPlanner.Force(50, 90, 100, 0.30, 0.25).Reason);
    }

    [Fact]
    public void ForceChargeBuysUpToTheMaximumImportPriceAndCapsTheTarget()
    {
        var plan = GridBuyPlanner.Force(50, 95, 80, 0.10, 0.25);
        Assert.True(plan.Buy);
        Assert.Equal(0.25, plan.Price);
        Assert.Equal(80, plan.TargetSocPercent);
    }

    [Fact]
    public void ForceChargeOnANegativeBuyPriceStillBuys() =>
        Assert.True(GridBuyPlanner.Force(50, 90, 100, -0.20, 0.25).Buy);

    [Fact]
    public void GridBuyingIsOffWithoutPricesAndWithoutABuyPrice()
    {
        Assert.Contains("off", GridBuyPlanner.Plan(Buy(0.1, 50, 8, 0, 0)).Reason);
        Assert.Equal("no buy price", GridBuyPlanner.Plan(Buy(null, 50, 8, 0.05, 0)).Reason);
    }

    [Fact]
    public void CheapPriceBuysAtANegativeBuyPriceUsingTheCheapPriceAsTheLimit()
    {
        var plan = GridBuyPlanner.Plan(Buy(-0.10, 50, 8, 0.05, 0));
        Assert.True(plan.Buy);
        Assert.Equal(0.05, plan.Price);
        Assert.Equal(100, plan.TargetSocPercent);
    }

    [Fact]
    public void CheapPriceLeavesRoomForTheSolarStillToCome()
    {
        // 20 kWh of net solar on a 40 kWh battery = 50 points, so the target is 50 (not 100).
        var plan = GridBuyPlanner.Plan(Buy(0.03, 50, 8, 0.05, 0, netSolar: 20));
        Assert.False(plan.Buy);
        Assert.Contains("no room", plan.Reason);
    }

    [Fact]
    public void StretchPriceBuysOnlyWhileTheBatteryIsUnderTheFloor()
    {
        var short1 = GridBuyPlanner.Plan(Buy(0.15, 10, 10, 0, 0.20));
        Assert.True(short1.Buy);
        Assert.Equal(0.20, short1.Price);
        Assert.Equal(27, short1.TargetSocPercent);
        Assert.Equal(6, short1.ShortfallKwh, 6);

        var above = GridBuyPlanner.Plan(Buy(0.21, 10, 10, 0, 0.20));
        Assert.False(above.Buy);
        Assert.Contains("above the stretch price", above.Reason);

        Assert.Equal("no shortfall", GridBuyPlanner.Plan(Buy(0.10, 80, 8, 0, 0.20)).Reason);
    }

    [Fact]
    public void ACarOnChargeWhenYouCanNeverCountsAsAShortfall()
    {
        Assert.Equal(0, GridBuyPlanner.CarShortfallKwh(20, EvPriority.WhenYouCan, 0, 0, 8));
        Assert.Equal(0, GridBuyPlanner.CarShortfallKwh(10, EvPriority.MustCharge, 2, 20, 8));
        Assert.Equal(6, GridBuyPlanner.CarShortfallKwh(20, EvPriority.MustCharge, 2, 20, 8));
        Assert.Equal(0, GridBuyPlanner.CarShortfallKwh(null, EvPriority.MustCharge, 0, 0, 8));
        Assert.Equal(0, GridBuyPlanner.CarShortfallKwh(-5, EvPriority.MustCharge, 0, 0, 8));

        Assert.Equal("no shortfall", GridBuyPlanner.Plan(Buy(0.10, 80, 8, 0, 0.20, car: 20, priority: EvPriority.WhenYouCan)).Reason);
    }

    [Fact]
    public void BuyPricesAboveTheMaximumAreCappedBeforeComparing()
    {
        var plan = GridBuyPlanner.Plan(Buy(0.15, 10, 10, 0, 0.40, max: 0.25));
        Assert.True(plan.Buy);
        Assert.Equal(0.25, plan.Price);
    }

    // ---- H: hot water --------------------------------------------------------------------------------------------------

    private static HotWaterPlanner.FullAssessment Full(double? tank, double? soc = 80, double net = 10, double target = 24, double hour = 12,
        double? import = 0.10, double minSoc = 35, double margin = 0, bool already = false, HotWaterPlanner.CarDraw? car = null) =>
        HotWaterPlanner.AssessFull(tank, soc, 40, net, target, 0.12, hour, import, car, minSoc, margin, already);

    [Fact]
    public void UnknownTankTemperatureMeansNoFullAndNoReserve()
    {
        var r = Full(null);
        Assert.False(r.Ok);
        Assert.Equal(0, r.ReserveKwh);
        Assert.Equal("NO - tank temperature unavailable", r.Text);
    }

    [Fact]
    public void TankAtEightyIsNotFullAgainAndOnlyReservesMinimalHeatingBeforeFourThirty()
    {
        var r = Full(80);
        Assert.False(r.Ok);
        Assert.Contains("already at 80 C", r.Detail);
        Assert.Equal(0, r.ReserveKwh);

        Assert.Equal(1.2, Full(50, hour: 16.0, import: null, soc: 10).ReserveKwh, 6);   // (60 - 50) x 0.12
        Assert.Equal(0, Full(50, hour: 16.5, import: null, soc: 10).ReserveKwh);         // heating to 60 C ends at 16:30
    }

    [Fact]
    public void NegativeImportPriceAllowsFullAtAnyTimeAndSocWithNoBatteryReserve()
    {
        var r = Full(50, soc: 1, hour: 3, import: -0.01);
        Assert.True(r.Ok);
        Assert.Equal(0, r.ReserveKwh);
        Assert.Contains("negative", r.Detail);

        Assert.False(Full(50, soc: 1, hour: 3, import: 0).Ok);   // zero is not negative
    }

    [Theory]
    [InlineData(10.99, false)]
    [InlineData(11.0, true)]
    [InlineData(15.99, true)]
    [InlineData(16.0, false)]
    public void FullIsOnlyAllowedInTheSolarWindow(double hour, bool ok) =>
        Assert.Equal(ok, Full(50, hour: hour).Ok);

    [Fact]
    public void FullNeedsSocAndAnAlreadyFullTankKeepsHeatingFivePointsLower()
    {
        Assert.Contains("below 35%", Full(50, soc: 31).Detail);
        Assert.False(Full(50, soc: 31).Ok);
        Assert.True(Full(50, soc: 31, net: 30, already: true).Ok);          // 35 - 5 = 30
        Assert.False(Full(50, soc: 29, net: 30, already: true).Ok);
        Assert.True(Full(50, soc: 26, net: 30, minSoc: 25, already: true).Ok);   // never below the 25% base even when already Full
        Assert.False(Full(50, soc: 24, net: 30, minSoc: 25, already: true).Ok);
        Assert.Equal("NO - battery SOC unavailable", Full(50, soc: null).Text);
    }

    [Fact]
    public void FullReservesTheEnergyToReachEightyWhenAllowed()
    {
        var r = Full(50);
        Assert.True(r.Ok);
        Assert.Equal(3.6, r.ReserveKwh, 6);    // 30 C x 0.12
        Assert.StartsWith("YES - ", r.Text);
    }

    [Fact]
    public void TheMorningTargetMarginTurnsAMarginalFullIntoNo()
    {
        // stored 32 + net 0 - heating 3.6 = 28.4 kWh projected against a 24 kWh target
        Assert.True(Full(50, net: 0, margin: 3).Ok);
        var no = Full(50, net: 0, margin: 5);
        Assert.False(no.Ok);
        Assert.Contains("06:00 target at risk", no.Detail);
        Assert.Equal(1.2, no.ReserveKwh, 6);   // falls back to the energy to reach 60 C (before 16:30)
    }

    [Fact]
    public void ACarDrawIsSubtractedFromTheProjectedBatteryAt18()
    {
        var car = new HotWaterPlanner.CarDraw(7, null, true, EvPriority.MustCharge);
        Assert.False(Full(50, net: 0, margin: 0, hour: 12, car: car).Ok);   // 7 kW x 6 h = 42 kWh
        Assert.Contains("charging at 7 kW", Full(50, net: 0, hour: 12, car: car).Detail);
    }

    [Fact]
    public void CarKwhUntil18FollowsPlugPriorityAndPower()
    {
        Assert.Equal(0, HotWaterPlanner.CarKwhUntil18(null, 12));
        Assert.Equal(0, HotWaterPlanner.CarKwhUntil18(new HotWaterPlanner.CarDraw(7, 20, false, EvPriority.MustCharge), 12));
        Assert.Equal(10, HotWaterPlanner.CarKwhUntil18(new HotWaterPlanner.CarDraw(0, 10, true, EvPriority.MustCharge), 12));   // 3.7 x 6 = 22.2, capped at need
        Assert.Equal(0, HotWaterPlanner.CarKwhUntil18(new HotWaterPlanner.CarDraw(0, 10, true, EvPriority.WhenYouCan), 12));
        Assert.Equal(7, HotWaterPlanner.CarKwhUntil18(new HotWaterPlanner.CarDraw(7, null, true, EvPriority.WhenYouCan), 17));
        Assert.Equal(0, HotWaterPlanner.CarKwhUntil18(new HotWaterPlanner.CarDraw(7, 0, true, EvPriority.MustCharge), 12));
        Assert.Equal(0, HotWaterPlanner.CarKwhUntil18(new HotWaterPlanner.CarDraw(7, null, true, EvPriority.MustCharge), 19));
    }

    // ---- A3/A4: AI levers: parsing, clamping, price offset -------------------------------------------------------------

    private static LeverEnvelope Env(double offset = 0) =>
        new(0.101, 0.108, 0.126, true, 0.12, 0.115, 0.13, 0.02, 4500, 8000, offset);

    [Theory]
    [InlineData("hold", "HOLD")]
    [InlineData(" Sell Now ", "SELL_NOW")]
    [InlineData("sell-now", "SELL_NOW")]
    [InlineData("SELLNOW", "SELL_NOW")]
    [InlineData("SELL", "SELL_NOW")]
    [InlineData("discharge", null)]
    [InlineData(null, null)]
    public void StrategyNamesAreNormalised(string? input, string? expected) =>
        Assert.Equal(expected, LeverPlanner.Normalize(input));

    [Theory]
    [InlineData(null, AiAuthority.Shadow)]
    [InlineData("", AiAuthority.Shadow)]
    [InlineData("OFF", AiAuthority.Off)]
    [InlineData(" on ", AiAuthority.On)]
    [InlineData("shadow", AiAuthority.Shadow)]
    [InlineData("bogus", AiAuthority.Shadow)]
    public void AuthorityDefaultsToShadowSoNothingChangesByAccident(string? text, AiAuthority expected) =>
        Assert.Equal(expected, AiAuthorityExtensions.Parse(text));

    [Fact]
    public void LeverParsingNeverThrowsOnOddInput()
    {
        Assert.Null(AiLevers.TryParse(null));
        using (var arr = JsonDocument.Parse("[1,2]")) Assert.Null(AiLevers.TryParse(arr.RootElement));
        using (var str = JsonDocument.Parse("\"hold\"")) Assert.Null(AiLevers.TryParse(str.RootElement));

        using var doc = JsonDocument.Parse("""{"strategy":5,"forecast_trust":"0.8","reserve_extra_points":"abc","export_price":null,"reason":"ok"}""");
        var l = AiLevers.TryParse(doc.RootElement)!;
        Assert.Null(l.Strategy);
        Assert.Equal(0.8, l.ForecastTrust);
        Assert.Null(l.ReserveExtraPoints);
        Assert.Null(l.ExportPrice);
        Assert.Equal("ok", l.Reason);
    }

    [Fact]
    public void TrustIsClampedToZeroPointSevenAndReserveToTenPoints()
    {
        var r = LeverPlanner.Evaluate(Env(), new AiLevers { ForecastTrust = 0.3, ReserveExtraPoints = 25 }, canSell: true);
        Assert.Equal(10, r.ReservePoints);
        Assert.Contains("forecast_trust 0.3 limited to 0.7", r.Notes);
        Assert.Contains("reserve_extra_points 25 limited to 10", r.Notes);

        var neg = LeverPlanner.Evaluate(Env(), new AiLevers { ReserveExtraPoints = -5 }, canSell: true);
        Assert.Equal(0, neg.ReservePoints);
        Assert.Contains("reserve_extra_points -5 limited to 0", neg.Notes);

        var high = LeverPlanner.Evaluate(Env(), new AiLevers { ForecastTrust = 1.5 }, canSell: true);
        Assert.Contains("forecast_trust 1.5 limited to 1", high.Notes);
    }

    [Fact]
    public void AnUnknownStrategyIsNotedAndTheLookAheadResultIsUsed()
    {
        var r = LeverPlanner.Evaluate(Env(), new AiLevers { Strategy = "BUY" }, canSell: true);
        Assert.True(r.Hold);
        Assert.Contains(r.Notes, n => n.Contains("not recognised"));
    }

    [Fact]
    public void AHoldExportPriceIsNeverAboveTheForecastMaximumOrBelowTheBand()
    {
        var high = LeverPlanner.Evaluate(Env(), new AiLevers { Strategy = "HOLD", ExportPrice = 9 }, canSell: true);
        Assert.Equal(0.13, high.ExportPrice, 3);
        Assert.Contains("export_price 9 limited to 0.13", high.Notes);

        var low = LeverPlanner.Evaluate(Env(), new AiLevers { Strategy = "HOLD", ExportPrice = -1 }, canSell: true);
        Assert.Equal(0.126, low.ExportPrice, 3);   // raised to live + hysteresis + margin
    }

    [Fact]
    public void ASellNowExportPriceStaysBetweenBreakEvenMinusSlackAndTheSellNowPrice()
    {
        var env = new LeverEnvelope(0.105, 0.108, 0.126, true, 0.12, 0.115, 0.13, 0.02, 4500, 8000);
        var high = LeverPlanner.Evaluate(env, new AiLevers { Strategy = "SELL_NOW", ExportPrice = 5 }, canSell: true);
        Assert.Equal(0.105, high.ExportPrice, 3);
        var low = LeverPlanner.Evaluate(env, new AiLevers { Strategy = "SELL_NOW", ExportPrice = -1 }, canSell: true);
        Assert.Equal(0.088, low.ExportPrice, 3);   // clamped up to break-even minus the 0.02 slack
    }

    [Fact]
    public void SellNowPriceIsTheLowerOfBreakEvenAndLive()
    {
        Assert.Equal(0.101, LeverPlanner.SellNowPrice(0.108, 0.101));
        Assert.Equal(0.108, LeverPlanner.SellNowPrice(0.108, 0.20));
        Assert.Equal(0.108, LeverPlanner.SellNowPrice(0.108, null));
        Assert.Equal(-0.05, LeverPlanner.SellNowPrice(0.108, -0.05));
    }

    [Fact]
    public void ThePenaltyOffsetIsAddedBackToTheResultPrice()
    {
        var kept = LeverPlanner.Evaluate(Env(0.05), null, canSell: true);
        Assert.Equal(0.176, kept.ExportPrice, 3);
        Assert.Contains("no levers returned: look-ahead values kept", kept.Notes);

        var cannot = LeverPlanner.Evaluate(Env(0.05), new AiLevers { Strategy = "SELL_NOW" }, canSell: false);
        Assert.Equal(0.176, cannot.ExportPrice, 3);
        Assert.True(cannot.Hold);
    }

    [Fact]
    public void ASellNowFarBelowBreakEvenIsRefusedEvenWithANegativeLivePrice()
    {
        var env = new LeverEnvelope(-0.05, 0.108, 0.126, true, 0.12, 0.115, 0.13, 0.02, 4500, 8000);
        var r = LeverPlanner.Evaluate(env, new AiLevers { Strategy = "SELL_NOW" }, canSell: true);
        Assert.True(r.Hold);
        Assert.Contains(r.Notes, n => n.Contains("refused"));
        Assert.Equal(0.126, r.ExportPrice, 3);
    }
}
