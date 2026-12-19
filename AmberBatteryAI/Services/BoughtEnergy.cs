using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

/// <summary>
/// Energy bought from the grid into the battery recently, and what it cost. The look-ahead and peak resell rules buy to cover
/// a need, and a small later surplus over the floor can then be sold at a price below what was paid (19 Dec: bought at
/// about $0.18, sold 1.2 kWh at $0.088). While the live feed-in price is below what the recent purchase would need to
/// break even, that much energy is kept above the floor.
/// </summary>
public static class BoughtEnergy
{
    public const double MinKwh = 0.5;
    /// <summary>Longest a sample is held when the next one is missing.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(15);

    public record Result(double Kwh, double AvgPrice)
    {
        public double BreakEvenFeedIn(double roundTrip = PeakPrep.Efficiency) => roundTrip > 0 ? AvgPrice / roundTrip : AvgPrice;
    }

    /// <summary>Grid energy that went into the battery in the last <paramref name="hours"/> hours and its average buy price.</summary>
    public static Result Compute(IEnumerable<TelemetrySample> samples, DateTimeOffset now, double hours)
    {
        var from = now.AddHours(-Math.Max(0.25, hours));
        var ordered = samples.Where(s => s.Timestamp > from && s.Timestamp <= now).OrderBy(s => s.Timestamp).ToList();
        double kwh = 0, cost = 0;
        for (int i = 0; i < ordered.Count; i++)
        {
            var s = ordered[i];
            if (s.GridImportW is not double gridW || s.BatteryPowerW is not double battW || s.ImportPrice is not double price) continue;
            double chargeW = Math.Max(0, -battW);
            double toBatteryW = Math.Min(Math.Max(0, gridW), chargeW);
            if (toBatteryW < 500) continue;

            var until = i + 1 < ordered.Count ? ordered[i + 1].Timestamp : now;
            var span = until - s.Timestamp;
            if (span > MaxGap) span = MaxGap;
            if (span <= TimeSpan.Zero) continue;
            double e = toBatteryW / 1000.0 * span.TotalHours;
            kwh += e;
            cost += e * price;
        }

        return kwh < MinKwh ? new Result(0, 0) : new Result(Math.Round(kwh, 2), Math.Round(cost / kwh, 4));
    }

    /// <summary>
    /// Energy to keep: what was recently bought, while the live feed-in price is below its break-even (average price / round trip).
    /// Zero for a spike, when there is no price, or when the price covers the cost.
    /// </summary>
    public static double KeepKwh(Result bought, double? liveFeedIn, double spikePrice)
    {
        if (bought.Kwh <= 0 || liveFeedIn is not double live) return 0;
        if (live >= spikePrice || live >= bought.BreakEvenFeedIn()) return 0;
        return bought.Kwh;
    }
}
