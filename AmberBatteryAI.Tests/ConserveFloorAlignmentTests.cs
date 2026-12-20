using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class ConserveFloorAlignmentTests
{
    private static EvGrabInput Input(double floor, double conserve, EvPriority priority = EvPriority.NiceToHave, double basePct = 90, double feedIn = 0.10, bool solar = true) =>
        new(basePct, floor, false, feedIn, solar, 10, 60, priority, ConservePercent: conserve);

    [Fact]
    public void MustChargeNeverGoesBelowTheConserveFloorEvenIfTheCallerPassesALowerOne()
    {
        var d = EvThresholdPlanner.Decide(Input(floor: 20, conserve: 60, EvPriority.MustCharge));
        Assert.Equal(60, d.Threshold);
    }

    [Fact]
    public void ZeroFeedInLoweringStopsAtTheConserveFloor()
    {
        var d = EvThresholdPlanner.Decide(Input(floor: 15, conserve: 70, feedIn: 0));
        Assert.Equal(70, d.Threshold);
    }

    [Fact]
    public void ALowConserveStillUsesTheAbsoluteHardFloor()
    {
        Assert.Equal(SocPlanner.HardFloorPercent, EvThresholdPlanner.Decide(Input(floor: 0, conserve: 0, EvPriority.MustCharge)).Threshold);
        Assert.Equal(SocPlanner.HardFloorPercent, EvThresholdPlanner.Decide(Input(floor: 0, conserve: 5, EvPriority.MustCharge)).Threshold);
    }

    [Fact]
    public void ACallerFloorAboveConserveIsKept()
    {
        Assert.Equal(75, EvThresholdPlanner.Decide(Input(floor: 75, conserve: 40, EvPriority.MustCharge)).Threshold);
    }

    [Fact]
    public void ConserveAboveOneHundredIsCappedAtOneHundred()
    {
        Assert.Equal(100, EvThresholdPlanner.Decide(Input(floor: 20, conserve: 150, EvPriority.MustCharge)).Threshold);
    }

    [Fact]
    public void AtTheLimitTheUsersOwnValueStillWins()
    {
        var d = EvThresholdPlanner.Decide(new(55, 20, false, 0.1, true, 10, 60, EvPriority.MustCharge, CarAtLimit: true, ConservePercent: 60));
        Assert.Equal(55, d.Threshold);
    }

    // ---- projection reuses the one floor calculation ----------------------------------------------------------------

    private static readonly DateTime Now = new(2026, 11, 17, 10, 0, 0, DateTimeKind.Local);

    private static FloorInput Input(IReadOnlyList<SocPlanner.SolarSlot> slots, double heating = 0, double netSolar = 0) =>
        new(null, 40, netSolar, 1.0, 1.0, heating, Now, 30, 0.6, slots, 8, 1.5, 0);

    private static List<SocPlanner.SolarSlot> Sun() =>
        Enumerable.Range(0, 96).Select(i => new SocPlanner.SolarSlot(Now.Date.AddMinutes(i * 30), i is >= 14 and <= 34 ? 5.0 : 0.0)).ToList();

    [Fact]
    public void FloorUsesTheHourlyBalanceWhenThereAreSolarSlots()
    {
        var (kwh, source) = FloorPlanner.Floor(Input(Sun()), fallbackKwh: 99);

        Assert.Equal(FloorSource.Hourly, source);
        Assert.Equal(SocPlanner.HourlyFloorKwh(40, Now, Sun(), 1.0, 1.0, 0, 0.6, 30, 8, 1.5), kwh);
    }

    [Fact]
    public void FloorUsesTheSuppliedFallbackWhenThereAreNoSlots()
    {
        var (kwh, source) = FloorPlanner.Floor(Input([]), fallbackKwh: 12.34);

        Assert.Equal(12.34, kwh);
        Assert.Equal(FloorSource.LumpSum, source);
    }

    [Fact]
    public void FloorWithoutAFallbackIsTheLumpSumFloor()
    {
        var (kwh, _) = FloorPlanner.Floor(Input([], heating: 2, netSolar: 6));
        Assert.Equal(SocPlanner.FloorKwh(40, 1.0, 6, 2, 10, 30), kwh);
    }

    [Fact]
    public void ComputeAndFloorAgreeSoThereIsOneCalculation()
    {
        var input = Input(Sun()) with { SocPercent = 70 };
        Assert.Equal(Math.Round(FloorPlanner.Floor(input).Kwh, 2), FloorPlanner.Compute(input).Kwh);
    }
}
