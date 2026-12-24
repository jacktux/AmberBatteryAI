using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class HotWaterInputTests
{
    private static HotWaterInput Make(double? tank = 60.6, double? soc = 40, SolarDelivery.Result? delivery = null, bool already = false, double minSoc = 35, double margin = 3) =>
        new(tank, soc, 40, 60, 1, 20, 12, 0.19, null, delivery ?? new SolarDelivery.Result(1, 0, 0, false), already, 1, 1, 0.12, minSoc, margin);

    [Fact]
    public void ParseHelpers()
    {
        Assert.Equal(54.5, HotWaterInput.ParseTank("54.5 C"));
        Assert.Null(HotWaterInput.ParseTank("unavailable"));
        Assert.Null(HotWaterInput.ParseTank(null));
        Assert.Null(HotWaterInput.ParseFinite("NaN"));
        Assert.Null(HotWaterInput.ParseFinite("Infinity"));
        Assert.Equal(12.5, HotWaterInput.ParseFinite("12.5"));
    }

    [Fact]
    public void MissingTankOrSocIsNotOk()
    {
        Assert.False(HotWaterPlanner.Assess(Make(tank: null)).Ok);
        Assert.False(HotWaterPlanner.Assess(Make(soc: null)).Ok);
    }

    [Fact]
    public void EqualsAssessFullWithLegacyNetSolar()
    {
        var i = Make();
        double net = SolarBudget.At(i.RemainingSolarKwh, i.AvgLoadKw, i.DaytimeLoadKw, i.HourOfDay, i.SolarConfidence).NetKwh;
        var expected = HotWaterPlanner.AssessFull(i.TankC, i.SocPercent, 40, net, SocPlanner.RequiredKwhAt18(40, 1, 20), 0.12, 12, 0.19, null, 35, 3, false, 40 - i.SocPercent / 100 * 40);
        var actual = HotWaterPlanner.Assess(i);
        Assert.Equal(expected.Ok, actual.Ok);
        Assert.Equal(expected.Detail, actual.Detail);
    }

    [Fact]
    public void DeliveryTextIsAppendedOnlyWhenApplied()
    {
        var plain = HotWaterPlanner.Assess(Make());
        var scaled = HotWaterPlanner.Assess(Make(delivery: new SolarDelivery.Result(0.5, 2, 1, true)));
        Assert.EndsWith("; " + new SolarDelivery.Result(0.5, 2, 1, true).Text, scaled.Detail);
        Assert.DoesNotContain("solar arriving", plain.Detail);
    }

    [Fact]
    public void AlreadyFullAllowsLowerSocAndClampsApply()
    {
        Assert.False(HotWaterPlanner.Assess(Make(soc: 31)).Ok);
        Assert.False(HotWaterPlanner.Assess(Make(soc: 20, already: true)).Ok);
        Assert.True(HotWaterPlanner.Assess(Make(soc: 60)).Ok);
        Assert.Equal(HotWaterPlanner.Assess(Make(soc: 99, minSoc: 100)).Ok, HotWaterPlanner.Assess(Make(soc: 99, minSoc: 150)).Ok);
        Assert.Equal(HotWaterPlanner.Assess(Make(margin: 0)).Ok, HotWaterPlanner.Assess(Make(margin: -5)).Ok);
    }
}
