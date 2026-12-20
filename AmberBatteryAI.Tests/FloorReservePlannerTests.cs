using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class FloorPlannerTests
{
    private static readonly DateTime Night = new(2026, 11, 17, 20, 0, 0, DateTimeKind.Local);
    private static readonly DateTime Morning = new(2026, 11, 17, 10, 0, 0, DateTimeKind.Local);

    private static FloorInput Input(double? soc = 80, DateTime? now = null, double netSolar = 0, double heating = 0, double reserve = 0,
        double capacity = 40, double conserve = 30, IReadOnlyList<SocPlanner.SolarSlot>? slots = null) =>
        new(soc, capacity, netSolar, 1.0, 1.0, heating, now ?? Night, conserve, 0.6, slots ?? [], 8, 1.5, reserve);

    private static List<SocPlanner.SolarSlot> Sun(DateTime day) =>
        Enumerable.Range(0, 96).Select(i => new SocPlanner.SolarSlot(day.Date.AddMinutes(i * 30), i is >= 14 and <= 34 ? 5.0 : 0.0)).ToList();

    [Fact]
    public void WithoutSolarSlotsTheLumpSumFloorIsUsedAtNight()
    {
        var r = FloorPlanner.Compute(Input(soc: 80));

        Assert.Equal(FloorSource.LumpSum, r.Source);
        Assert.Equal(SocPlanner.FloorKwh(40, 1.0, 0, 0, 20, 30), r.Kwh);
        Assert.Equal(32, r.StoredKwh);
    }

    [Fact]
    public void ByDayTheLumpSumFloorCountsNetSolarAfterHeating()
    {
        var withSolar = FloorPlanner.Compute(Input(now: Morning, netSolar: 10));
        var withHeating = FloorPlanner.Compute(Input(now: Morning, netSolar: 10, heating: 4));
        var noSolar = FloorPlanner.Compute(Input(now: Morning, netSolar: -3));

        Assert.True(withSolar.Kwh < noSolar.Kwh);
        Assert.True(withHeating.Kwh > withSolar.Kwh);
        Assert.Equal(SocPlanner.FloorKwh(40, 1.0, 10, 4, 10, 30), withHeating.Kwh);
    }

    [Fact]
    public void SolarSlotsSwitchToTheHourlyBalance()
    {
        var r = FloorPlanner.Compute(Input(soc: 80, now: Morning, slots: Sun(Morning)));

        Assert.Equal(FloorSource.Hourly, r.Source);
        Assert.Equal(SocPlanner.HourlyFloorKwh(40, Morning, Sun(Morning), 1.0, 1.0, 0, 0.6, 30, 8, 1.5), r.Kwh);
    }

    [Fact]
    public void AnUnknownSocLeavesTheFloorUnknownButStillReportsTheHardFloor()
    {
        var r = FloorPlanner.Compute(Input(soc: null, reserve: 2));

        Assert.False(r.Known);
        Assert.Null(r.Kwh);
        Assert.Null(r.SurplusKwh);
        Assert.Equal(FloorSource.Unknown, r.Source);
        Assert.Equal(SocPlanner.EffectiveHardFloorPercent(30), r.FloorSoc);
        Assert.False(r.UsableForPlanning);
    }

    [Fact]
    public void SurplusIsStoredAboveTheFloorAndReserve()
    {
        var plain = FloorPlanner.Compute(Input(soc: 80));
        var kept = FloorPlanner.Compute(Input(soc: 80, reserve: 3));

        Assert.Equal(Math.Round(32 - plain.Kwh!.Value, 2), plain.SurplusKwh);
        Assert.Equal(Math.Round(plain.SurplusKwh!.Value - 3, 2), kept.SurplusKwh);
    }

    [Fact]
    public void SurplusNeverGoesNegative()
    {
        var r = FloorPlanner.Compute(Input(soc: 10, reserve: 5));
        Assert.Equal(0, r.SurplusKwh);
    }

    [Fact]
    public void FloorSocIsTheFloorPlusReserveAsAPercentOfCapacity()
    {
        var r = FloorPlanner.Compute(Input(soc: 80, reserve: 4));
        double expected = Math.Max(SocPlanner.EffectiveHardFloorPercent(30), (r.Kwh!.Value + 4) / 40 * 100);

        Assert.Equal(expected, r.FloorSoc, 9);
    }

    [Fact]
    public void FloorSocNeverFallsBelowTheHardFloor()
    {
        var r = FloorPlanner.Compute(Input(soc: 80, now: Morning, netSolar: 1000, conserve: 10));
        Assert.True(r.FloorSoc >= SocPlanner.EffectiveHardFloorPercent(10));
    }

    [Fact]
    public void AZeroCapacityBatteryIsNotUsableForPlanning()
    {
        var r = FloorPlanner.Compute(Input(soc: 50, capacity: 0));

        Assert.False(r.UsableForPlanning);
        Assert.Equal(SocPlanner.EffectiveHardFloorPercent(30), r.FloorSoc);
        Assert.Equal(0, r.StoredKwh);
    }

    [Fact]
    public void ASocOverOneHundredIsNotClamped()
    {
        Assert.Equal(44, FloorPlanner.Compute(Input(soc: 110)).StoredKwh, 9);
    }

    [Fact]
    public void ZeroSocStoresNothingAndHasNoSurplus()
    {
        var r = FloorPlanner.Compute(Input(soc: 0));
        Assert.Equal(0, r.StoredKwh);
        Assert.Equal(0, r.SurplusKwh);
        Assert.True(r.Known);
    }

    [Fact]
    public void TheFloorIsRoundedToTwoPlacesAndNeverExceedsCapacity()
    {
        var r = FloorPlanner.Compute(Input(now: new DateTime(2026, 11, 17, 18, 0, 0, DateTimeKind.Local), conserve: 100));
        Assert.True(r.Kwh <= 40);
        Assert.Equal(Math.Round(r.Kwh!.Value, 2), r.Kwh);
    }

    [Fact]
    public void ThePlannerIsDeterministic()
    {
        var a = FloorPlanner.Compute(Input(now: Morning, slots: Sun(Morning), reserve: 1));
        var b = FloorPlanner.Compute(Input(now: Morning, slots: Sun(Morning), reserve: 1));
        Assert.Equal(a, b);
    }
}

public class ReservePlannerTests
{
    private static ReserveInput Input(bool refillKeep = false, bool later = true, double room = 10, double netSolar = 4,
        bool noLoss = true, BoughtEnergy.Result? bought = null, double? live = 0.05) =>
        new(refillKeep, later, room, netSolar, noLoss, bought, live, 1.0);

    [Fact]
    public void NothingIsKeptByDefault()
    {
        var p = ReservePlanner.Plan(Input());

        Assert.Equal(0, p.TotalKwh);
        Assert.Equal(ReservePlan.RefillNote, p.Note);
    }

    [Fact]
    public void RefillKeepIsOptInAndNeedsALaterWindow()
    {
        double expected = RefillHorizon.KeepKwh(10, 4);

        Assert.Equal(expected, ReservePlanner.Plan(Input(refillKeep: true)).RefillKwh);
        Assert.Equal(0, ReservePlanner.Plan(Input(refillKeep: true, later: false)).RefillKwh);
        Assert.Equal(0, ReservePlanner.Plan(Input(refillKeep: false)).RefillKwh);
    }

    [Fact]
    public void BoughtEnergyIsKeptWhileTheLivePriceIsBelowBreakEven()
    {
        var bought = new BoughtEnergy.Result(3, 0.18);
        var p = ReservePlanner.Plan(Input(bought: bought, live: 0.05));

        Assert.Equal(BoughtEnergy.KeepKwh(bought, 0.05, 1.0), p.BoughtKwh);
        Assert.True(p.BoughtKwh > 0);
        Assert.Contains("bought from the grid", p.Note);
        Assert.Contains("0.18", p.Note);
        Assert.Contains("0.05", p.Note);
    }

    [Fact]
    public void BoughtEnergyIsReleasedOnceThePriceReachesBreakEven()
    {
        var bought = new BoughtEnergy.Result(3, 0.18);
        var p = ReservePlanner.Plan(Input(bought: bought, live: 0.30));

        Assert.Equal(0, p.BoughtKwh);
        Assert.Equal(ReservePlan.RefillNote, p.Note);
    }

    [Fact]
    public void ASpikeAlwaysSellsEvenBoughtEnergy()
    {
        var p = ReservePlanner.Plan(Input(bought: new BoughtEnergy.Result(3, 0.18), live: 1.5));
        Assert.Equal(0, p.BoughtKwh);
    }

    [Fact]
    public void TheNoLossOptionOffIgnoresBoughtEnergy()
    {
        var p = ReservePlanner.Plan(Input(noLoss: false, bought: new BoughtEnergy.Result(3, 0.18)));
        Assert.Equal(0, p.BoughtKwh);
    }

    [Fact]
    public void NoMeasurementMeansNoBoughtReserve()
    {
        Assert.Equal(0, ReservePlanner.Plan(Input(bought: null)).BoughtKwh);
    }

    [Fact]
    public void AMissingLivePriceKeepsNothingExtraBeyondWhatTheKeepRuleSays()
    {
        var bought = new BoughtEnergy.Result(3, 0.18);
        var p = ReservePlanner.Plan(Input(bought: bought, live: null));
        Assert.Equal(BoughtEnergy.KeepKwh(bought, null, 1.0), p.BoughtKwh);
    }

    [Fact]
    public void TheMinimumBoughtAmountIsAppliedWhenMeasuringNotByThePlanner()
    {
        var small = new BoughtEnergy.Result(BoughtEnergy.MinKwh / 2, 0.18);
        var p = ReservePlanner.Plan(Input(bought: small));
        Assert.Equal(BoughtEnergy.KeepKwh(small, 0.05, 1.0), p.BoughtKwh);

        var none = new BoughtEnergy.Result(0, 0);
        Assert.Equal(0, ReservePlanner.Plan(Input(bought: none)).BoughtKwh);
    }

    [Fact]
    public void TheTotalIsTheRefillKeepPlusTheBoughtKeep()
    {
        var bought = new BoughtEnergy.Result(3, 0.18);
        var p = ReservePlanner.Plan(Input(refillKeep: true, bought: bought));
        Assert.Equal(p.RefillKwh + p.BoughtKwh, p.TotalKwh);
    }

    [Fact]
    public void TheNoteIsFormattedWithTheInvariantCulture()
    {
        var old = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var p = ReservePlanner.Plan(Input(bought: new BoughtEnergy.Result(3, 0.18), live: 0.05));
            Assert.Contains("$0.18", p.Note);
            Assert.DoesNotContain("0,18", p.Note);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = old; }
    }
}
