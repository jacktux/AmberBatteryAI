using System.Globalization;

namespace AmberBatteryAI.Services;

/// <summary>Everything the "can the hot water go to Full" check needs, as typed values (H1, H2). No clock, no config.</summary>
public sealed record HotWaterInput(
    double? TankC,
    double? SocPercent,
    double CapacityKwh,
    double RemainingSolarKwh,
    double AvgLoadKw,
    double ConservePercent,
    double HourOfDay,
    double? ImportPrice,
    HotWaterPlanner.CarDraw? Car,
    SolarDelivery.Result Delivery,
    bool AlreadyFull,
    double SolarConfidence,
    double DaytimeLoadKw,
    double KwhPerDegC,
    double MinSocPercent,
    double MarginKwh,
    double MaxStopSocPercent = 100)
{
    public static double? ParseFinite(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : null;

    /// <summary>"54.5 C" as 54.5; null when unavailable.</summary>
    public static double? ParseTank(string? text) => ParseFinite(text?.Split(' ')[0]);
}

public static partial class HotWaterPlanner
{
    /// <summary>The Full check. The solar delivery ratio scales the forecast, and its text is added to the detail when it applied.</summary>
    public static FullAssessment Assess(HotWaterInput i)
    {
        double net = SolarBudget.At(i.RemainingSolarKwh, i.AvgLoadKw, i.DaytimeLoadKw, i.HourOfDay, i.SolarConfidence).Scaled(i.Delivery.Ratio).NetKwh;
        double? room = i.SocPercent is double soc ? Math.Max(0, i.CapacityKwh * Math.Clamp(i.MaxStopSocPercent, 0, 100) / 100 - soc / 100 * i.CapacityKwh) : null;
        var result = AssessFull(i.TankC, i.SocPercent, i.CapacityKwh, net,
            SocPlanner.RequiredKwhAt18(i.CapacityKwh, i.AvgLoadKw, i.ConservePercent),
            i.KwhPerDegC, i.HourOfDay, i.ImportPrice, i.Car,
            Math.Clamp(i.MinSocPercent, 0, 100), Math.Max(0, i.MarginKwh), i.AlreadyFull, room);
        return i.Delivery.Applied ? result with { Detail = $"{result.Detail}; {i.Delivery.Text}" } : result;
    }
}
