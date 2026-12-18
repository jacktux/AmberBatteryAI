using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

/// <summary>
/// How much of the forecast solar actually arrived recently: measured solar energy over the last hour divided by what the
/// current forecast slots promised for the same hour. Used to scale the remaining forecast when judging the hot water Full
/// check, so a day that is delivering half of Solcast is treated as such. It only ever lowers the forecast.
/// </summary>
public static class SolarDelivery
{
    public const double WindowHours = 1;
    public const int MinSamples = 6;
    public const double MinForecastKwh = 1.0;
    public const double MinRatio = 0.3;

    public record Result(double Ratio, double ForecastKwh, double MeasuredKwh, bool Applied)
    {
        public string Text => Applied ? $"solar arriving at {Ratio * 100:0}% of forecast (last hour {MeasuredKwh:0.0} kWh against {ForecastKwh:0.0} kWh)" : "";
    }

    public static Result Compute(IEnumerable<TelemetrySample> samples, IReadOnlyList<SocPlanner.SolarSlot> slots, DateTime now)
    {
        var from = now.AddHours(-WindowHours);
        var recent = samples.Where(s => s.SolarPowerW is not null && s.Timestamp.LocalDateTime > from && s.Timestamp.LocalDateTime <= now).ToList();
        double forecastKwh = 0;
        foreach (var slot in slots)
        {
            var start = slot.Start < from ? from : slot.Start;
            var end = slot.Start.AddMinutes(30) > now ? now : slot.Start.AddMinutes(30);
            if (end > start) forecastKwh += slot.Kw * (end - start).TotalHours;
        }

        if (recent.Count < MinSamples || forecastKwh < MinForecastKwh)
            return new Result(1, forecastKwh, 0, false);

        double measuredKwh = recent.Average(s => s.SolarPowerW!.Value) / 1000.0 * WindowHours;
        double ratio = Math.Clamp(measuredKwh / forecastKwh, MinRatio, 1.0);
        return new Result(ratio, forecastKwh, measuredKwh, ratio < 0.999);
    }
}
