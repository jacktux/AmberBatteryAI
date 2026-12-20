using AmberBatteryAI.Models;
using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class GridBuyArbiterTests
{
    private static readonly DateTime Now = new(2025, 1, 15, 12, 0, 0);
    private static readonly PeakPrep.Settings NoPeak = new(false, 16, 20, true, 11, 3, false, 0.05, 0.01);

    private static GridBuyArbiterInput Input(bool floorKnown = true, bool stopKnown = true, double soc = 50, double? buyNow = 0.05,
        double cheap = 0.10, double stretch = 0, bool force = false, double forceTarget = 80, DateTimeOffset? prev = null)
    {
        var baseInput = new GridBuyInput(buyNow, soc, 40, 8, 0, 20, cheap, stretch, 0.25, 100, null, EvPriority.WhenYouCan);
        var look = new LookAheadBuyInput(Now, soc, 40, 8, 20, 1, 1, 1, 1, 8, new List<SocPlanner.SolarSlot>(), new List<PricePoint>(),
            buyNow, stretch, 0.25, 100, 5, 0.01, 0);
        var resell = new PeakPrep.ResellInput(Now, soc, 40, 100, 0.25, new List<SocPlanner.SolarSlot>(), 1, 1, new List<PricePoint>(), buyNow, 5, 0.01);
        return new GridBuyArbiterInput(floorKnown, stopKnown, baseInput, false, look, NoPeak, null, resell, force, soc, forceTarget, 100, buyNow, 0.25, prev, TimeZoneInfo.Utc);
    }

    [Fact]
    public void NotEligibleIsNotEvaluatedAndKeepsWindow()
    {
        var d = GridBuyArbiter.Decide(Input(floorKnown: false));
        Assert.False(d.Plan.Buy);
        Assert.Equal("not evaluated", d.Plan.Reason);
        Assert.False(d.NextWindowChanged);
        d = GridBuyArbiter.Decide(Input(stopKnown: false));
        Assert.Equal("not evaluated", d.Plan.Reason);
    }

    [Fact]
    public void CheapPriceBuysAndClearsWindowWhenLookAheadOff()
    {
        var d = GridBuyArbiter.Decide(Input(prev: DateTimeOffset.UtcNow));
        Assert.True(d.Plan.Buy);
        Assert.False(d.ForceBuying);
        Assert.True(d.NextWindowChanged);
        Assert.Null(d.NextWindow);
    }

    [Fact]
    public void ForceBeatsABuyingPlan()
    {
        var d = GridBuyArbiter.Decide(Input(force: true, forceTarget: 90));
        Assert.True(d.ForceBuying);
        Assert.Equal(90, d.Plan.TargetSocPercent);
        Assert.False(d.TurnOffForceSwitch);
    }

    [Fact]
    public void ForceAtTargetTurnsSwitchOffAndKeepsBuyingPlan()
    {
        var d = GridBuyArbiter.Decide(Input(soc: 80, force: true, forceTarget: 80));
        Assert.True(d.TurnOffForceSwitch);
        Assert.False(d.ForceBuying);
    }

    [Fact]
    public void ForceWithoutPriceDoesNotTurnSwitchOff()
    {
        var d = GridBuyArbiter.Decide(Input(buyNow: null, force: true));
        Assert.False(d.TurnOffForceSwitch);
        Assert.False(d.Plan.Buy);
    }

    [Fact]
    public void ForceChargeTargetReachedBoundaryAndCap()
    {
        Assert.True(GridBuyPlanner.ForceCharge(79, 80, 100, 0.1, 0.25).TargetReached);
        Assert.False(GridBuyPlanner.ForceCharge(78, 80, 100, 0.1, 0.25).TargetReached);
        Assert.True(GridBuyPlanner.ForceCharge(69, 80, 70, 0.1, 0.25).TargetReached);
        var over = GridBuyPlanner.ForceCharge(10, 80, 100, 0.5, 0.25);
        Assert.False(over.Plan.Buy);
        Assert.False(over.TargetReached);
    }
}
