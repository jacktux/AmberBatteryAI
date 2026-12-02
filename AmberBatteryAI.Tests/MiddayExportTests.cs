using AmberBatteryAI.Models;
using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class MiddayExportTests
{
    private static readonly MiddayExport.Settings N61 = new(0.019, 8, 10, 14);

    private static DateTimeOffset Local(int month, int day, int hour, int minute = 0) =>
        new(new DateTime(2026, month, day, hour, minute, 0, DateTimeKind.Local));

    private static TelemetrySample Sample(DateTimeOffset time, double exportW) =>
        new() { Timestamp = time, GridExportW = exportW };

    [Fact]
    public void CountsOnlyWindowExportOfThisMonth()
    {
        var samples = new[]
        {
            Sample(Local(11, 30, 11), 20000),
            Sample(Local(12, 2, 9, 55), 5000),
            Sample(Local(12, 2, 10, 0), 6000),
            Sample(Local(12, 2, 10, 5), 6000),
            Sample(Local(12, 2, 14, 0), 6000),
        };

        double kwh = MiddayExport.MonthToDateKwh(samples, Local(12, 2, 15), N61, TimeSpan.FromMinutes(15));

        // 10:00-10:05 at 6 kW (0.5 kWh) plus 10:05 held for the 15 minute gap cap (1.5 kWh).
        Assert.Equal(2.0, kwh, 3);
    }

    [Fact]
    public void AllowanceIsActiveNearTheLimit()
    {
        Assert.False(MiddayExport.Assess(5.0, N61).PenaltyActive);
        var near = MiddayExport.Assess(7.5, N61);
        Assert.True(near.PenaltyActive);
        Assert.Equal(0.5, near.RemainingKwh, 3);
        Assert.True(MiddayExport.Assess(12, N61).PenaltyActive);
        Assert.False(MiddayExport.Assess(12, new MiddayExport.Settings(0, 8, 10, 14)).Enabled);
    }

    [Fact]
    public void PenaltyComesOffWindowSlotsOnly()
    {
        var slots = new List<ExportPricePlanner.Slot> { new(Local(12, 2, 11), 0.10), new(Local(12, 2, 14), 0.10), new(Local(12, 2, 17), 0.20) };

        var adjusted = MiddayExport.Adjust(slots, N61, true);
        Assert.Equal(0.081, adjusted[0].Value, 4);
        Assert.Equal(0.10, adjusted[1].Value, 4);
        Assert.Equal(0.20, adjusted[2].Value, 4);
        Assert.Equal(0.10, MiddayExport.Adjust(slots, N61, false)[0].Value, 4);
    }

    [Fact]
    public void LeverResultIsConvertedBackToTheLiveScale()
    {
        var env = new LeverEnvelope(0.10, 0.12, 0.12, false, 0.13, 0.13, 0.14, 0.01, null, null, 0.019);
        var result = LeverPlanner.Evaluate(env, null, true);
        Assert.Equal(0.139, result.ExportPrice, 3);
    }
}
