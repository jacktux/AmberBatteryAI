using AmberBatteryAI.Models;
using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class MeasuredLoadTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 8, 0, 0, TimeSpan.FromHours(11));

    private static List<TelemetrySample> Samples(int nights, double nightKw, double morningKw, double? evW = null)
    {
        var list = new List<TelemetrySample>();
        for (int n = 1; n <= nights; n++)
        {
            var start = new DateTimeOffset(2026, 12, 4, 21, 0, 0, TimeSpan.FromHours(11)).AddDays(-n - 1);
            for (var t = start; t < start.AddHours(9); t = t.AddMinutes(5))
                list.Add(new TelemetrySample { Timestamp = t, HomePowerW = nightKw * 1000, EvPowerW = evW });
            for (var t = start.AddHours(9); t < start.AddHours(10.5); t = t.AddMinutes(5))
                list.Add(new TelemetrySample { Timestamp = t, HomePowerW = morningKw * 1000 });
        }
        return list;
    }

    [Fact]
    public void UsesMeasuredLoadWithASafetyFactorWhenThereAreEnoughNights()
    {
        var r = MeasuredLoad.Compute(Samples(5, 0.8, 0.7), Now, 5);
        Assert.Equal(5, r.Nights);
        Assert.Equal(0.84, r.OvernightKw!.Value, 3);
        Assert.Equal(0.7, r.MorningKw!.Value, 3);
    }

    [Fact]
    public void FallsBackWhenTooFewNightsAreMeasured()
    {
        var r = MeasuredLoad.Compute(Samples(2, 0.8, 0.7), Now, 5);
        Assert.Null(r.OvernightKw);
        Assert.Null(r.MorningKw);
        Assert.Contains("from the option", r.Text(0.9, 1.5));
    }

    [Fact]
    public void CarChargingIsNotCountedAsHouseLoad()
    {
        var r = MeasuredLoad.Compute(Samples(4, 4.8, 0.7, evW: 4000), Now, 5);
        Assert.Equal(0.84, r.OvernightKw!.Value, 3);
    }
}

public class ForecastBiasAdjustTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 4, 12, 0, 0, TimeSpan.FromHours(11));

    private static ForecastBiasReport Bias(double meanError, int count = 50) => new()
    {
        Buckets = new List<BucketBias> { new() { Bucket = "4-8h", Count = count, MeanError = meanError, MeanAbsError = Math.Abs(meanError) } }
    };

    [Fact]
    public void LowersLaterPricesByTheOvershootButNeverRaisesOrTouchesNearOnes()
    {
        var slots = new List<ExportPricePlanner.Slot> { new(Now.AddMinutes(30), 0.20), new(Now.AddHours(5), 1.00), new(Now.AddHours(5), 0.10) };
        var adjusted = ForecastBiasAdjust.Apply(slots, Now, Bias(-0.25));
        Assert.Equal(0.20, adjusted[0].Value, 4);
        Assert.Equal(0.75, adjusted[1].Value, 4);
        Assert.Equal(0.06, adjusted[2].Value, 4);

        Assert.Equal(1.00, ForecastBiasAdjust.Apply(slots, Now, Bias(+0.25))[1].Value, 4);
        Assert.Equal(1.00, ForecastBiasAdjust.Apply(slots, Now, Bias(-0.25, count: 5))[1].Value, 4);
        Assert.Equal(1.00, ForecastBiasAdjust.Apply(slots, Now, null)[1].Value, 4);
    }
}
