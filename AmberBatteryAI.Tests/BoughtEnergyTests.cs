using AmberBatteryAI.Models;
using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class BoughtEnergyTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 14, 30, 0, TimeSpan.FromHours(11));

    private static TelemetrySample S(int minutesAgo, double gridImportW, double batteryW, double price) =>
        new() { Timestamp = Now.AddMinutes(-minutesAgo), GridImportW = gridImportW, BatteryPowerW = batteryW, ImportPrice = price };

    [Fact]
    public void CountsOnlyGridEnergyThatChargedTheBatteryAndItsAveragePrice()
    {
        var samples = new List<TelemetrySample>();
        // 30 minutes at 6 kW grid into a 6 kW charge at $0.18 = 3 kWh.
        for (int m = 240; m > 210; m -= 5) samples.Add(S(m, 6000, -6000, 0.18));
        samples.Add(S(210, 0, 0, 0.18));
        // Grid import to the house only (battery idle) and solar charging (no import) do not count.
        for (int m = 200; m > 170; m -= 5) samples.Add(S(m, 3000, 0, 0.30));
        for (int m = 160; m > 130; m -= 5) samples.Add(S(m, 0, -5000, 0.30));
        samples.Add(S(129, 0, 0, 0.30));
        var r = BoughtEnergy.Compute(samples, Now, 8);
        Assert.Equal(3.0, r.Kwh, 1);
        Assert.Equal(0.18, r.AvgPrice, 3);
        Assert.Equal(0.20, r.BreakEvenFeedIn(), 3);
    }

    [Fact]
    public void IgnoresOldPurchasesAndSmallAmounts()
    {
        var old = new List<TelemetrySample>();
        for (int m = 900; m > 870; m -= 5) old.Add(S(m, 6000, -6000, 0.18));
        old.Add(S(870, 0, 0, 0.18));
        Assert.Equal(0, BoughtEnergy.Compute(old, Now, 8).Kwh);
        Assert.Equal(0, BoughtEnergy.Compute(new[] { S(8, 6000, -6000, 0.18), S(5, 0, 0, 0.18) }, Now, 8).Kwh);
    }

    [Fact]
    public void KeepsTheBoughtEnergyUntilThePriceCoversItsCostAndNeverBlocksASpike()
    {
        var bought = new BoughtEnergy.Result(4, 0.18);
        Assert.Equal(4, BoughtEnergy.KeepKwh(bought, 0.088, 1.0));
        Assert.Equal(4, BoughtEnergy.KeepKwh(bought, 0.19, 1.0));
        Assert.Equal(0, BoughtEnergy.KeepKwh(bought, 0.21, 1.0));
        Assert.Equal(0, BoughtEnergy.KeepKwh(bought, 1.2, 1.0));
        Assert.Equal(0, BoughtEnergy.KeepKwh(new BoughtEnergy.Result(0, 0), 0.05, 1.0));
        Assert.Equal(0, BoughtEnergy.KeepKwh(bought, null, 1.0));
    }
}
