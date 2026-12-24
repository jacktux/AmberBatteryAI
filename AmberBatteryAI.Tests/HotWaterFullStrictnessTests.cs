using AmberBatteryAI.Models;
using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class HotWaterFullStrictnessTests
{
    // 40 kWh battery, 16.5 kWh needed at 18:00, tank at 60.6 C (2.3 kWh to Full), midday.
    private static HotWaterPlanner.FullAssessment Check(double soc, double netSolar, double minSoc = 35, double margin = 3, bool alreadyFull = false, double tank = 60.6) =>
        HotWaterPlanner.AssessFull(tank, soc, 40, netSolar, 16.5, 0.12, 12, 0.19, null, minSoc, margin, alreadyFull);

    [Fact]
    public void MinimumSocBlocksFullAndAlreadyFullMayContinueFivePointsLower()
    {
        Assert.False(Check(25.5, 20).Ok);
        Assert.True(Check(36, 20).Ok);
        Assert.False(Check(31, 20).Ok);
        Assert.True(Check(31, 20, alreadyFull: true).Ok);
        Assert.False(Check(29, 20, alreadyFull: true).Ok);
    }

    [Fact]
    public void ProjectionMustBeatTheNeedByTheMargin()
    {
        // stored 16 kWh + solar - 2.3 heating: 16 + 3.2 - 2.3 = 16.9 against 16.5 needed, a 0.4 margin.
        Assert.False(Check(40, 3.2).Ok);
        Assert.True(Check(40, 3.2, margin: 0).Ok);
        Assert.True(Check(40, 6).Ok);
    }

    [Fact]
    public void OldSettingsRestoreTheOldCheck()
    {
        Assert.True(Check(25.5, 20, minSoc: 25, margin: 0).Ok);
    }
}

public class SolarDeliveryTests
{
    private static readonly DateTime Now = new(2026, 12, 18, 11, 15, 0, DateTimeKind.Local);

    private static List<SocPlanner.SolarSlot> Forecast(double kw) =>
        Enumerable.Range(0, 6).Select(i => new SocPlanner.SolarSlot(Now.Date.AddHours(10).AddMinutes(30 * i), kw)).ToList();

    private static List<TelemetrySample> Samples(double watts, int count = 12) =>
        Enumerable.Range(0, count).Select(i => new TelemetrySample
        {
            Timestamp = new DateTimeOffset(Now.AddMinutes(-5 * i)),
            SolarPowerW = watts
        }).ToList();

    [Fact]
    public void ScalesDownWhenLessSolarArrivesThanForecast()
    {
        var r = SolarDelivery.Compute(Samples(1800), Forecast(4.2), Now);
        Assert.True(r.Applied);
        Assert.InRange(r.Ratio, 0.40, 0.45);
        Assert.Contains("%", r.Text);
    }

    [Fact]
    public void NeverRaisesOrAppliesWithoutEnoughData()
    {
        Assert.False(SolarDelivery.Compute(Samples(6000), Forecast(4.2), Now).Applied);
        Assert.Equal(1, SolarDelivery.Compute(Samples(6000), Forecast(4.2), Now).Ratio);
        Assert.False(SolarDelivery.Compute(Samples(500, count: 3), Forecast(4.2), Now).Applied);
        Assert.False(SolarDelivery.Compute(Samples(500), Forecast(0.5), Now).Applied);
        Assert.Equal(SolarDelivery.MinRatio, SolarDelivery.Compute(Samples(10), Forecast(4.2), Now).Ratio);
    }

    [Fact]
    public void StaysMinimalWhenSolarCannotCoverRefillPlusHeating()
    {
        // 24 Dec 12:15: 40 kWh battery at 52% (19.2 kWh room), net solar 2 kWh, tank 22.8 C.
        var grid = HotWaterPlanner.AssessFull(22.8, 52, 40, 2, 13.9, 0.12, 12.25, 0.12, null, 35, 3, false, 19.2);
        Assert.False(grid.Ok);
        Assert.False(grid.SolarCoversFull);
        Assert.Contains("filled from the grid: staying on Minimal", grid.Detail);
        // The same inputs without the rule pass the old check.
        Assert.True(HotWaterPlanner.AssessFull(22.8, 52, 40, 2, 13.9, 0.12, 12.25, 0.12, null, 35, 0, false).Ok);
    }

    [Fact]
    public void FullStillAllowedWhenSolarCoversBothAndLatchedFullHasSlack()
    {
        Assert.True(HotWaterPlanner.AssessFull(22.8, 52, 40, 30, 13.9, 0.12, 12.25, 0.12, null, 35, 3, false, 19.2).Ok);
        Assert.False(HotWaterPlanner.AssessFull(22.8, 52, 40, 24, 13.9, 0.12, 12.25, 0.12, null, 35, 3, false, 19.2).Ok);
        Assert.True(HotWaterPlanner.AssessFull(22.8, 52, 40, 24, 13.9, 0.12, 12.25, 0.12, null, 35, 3, true, 19.2).Ok);
        Assert.False(HotWaterPlanner.AssessFull(22.8, 52, 40, 20, 13.9, 0.12, 12.25, 0.12, null, 35, 3, true, 19.2).Ok);
        // A negative import price pays for the heating.
        Assert.True(HotWaterPlanner.AssessFull(22.8, 52, 40, 0, 13.9, 0.12, 12.25, -0.01, null, 35, 3, false, 19.2).Ok);
    }
}
