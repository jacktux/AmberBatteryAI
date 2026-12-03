namespace AmberBatteryAI.Services;

/// <summary>
/// Later feed-in forecasts have been too high on average (the 3 Dec log forecast $1.04 for 19:30 and $0.62-0.86 arrived).
/// This lowers later price points by the measured mean error for their distance, so a hold for a forecast peak only
/// happens when the peak is still better after the usual overshoot. It never raises a price.
/// </summary>
public static class ForecastBiasAdjust
{
    public const int MinSamples = 20;
    /// <summary>Never take more than this share off a price.</summary>
    public const double MaxShare = 0.4;

    public static List<ExportPricePlanner.Slot> Apply(IReadOnlyList<ExportPricePlanner.Slot> slots, DateTimeOffset now, ForecastBiasReport? bias)
    {
        if (bias is null || bias.Buckets.Count == 0) return slots.ToList();
        var byBucket = bias.Buckets.Where(b => b.Count >= MinSamples && b.MeanError is double m && m < 0)
            .ToDictionary(b => b.Bucket, b => b.MeanError!.Value);
        if (byBucket.Count == 0) return slots.ToList();

        return slots.Select(s =>
        {
            double leadMin = (s.Time - now).TotalMinutes;
            if (leadMin < 60 || !byBucket.TryGetValue(ForecastErrorCalculator.BucketFor(leadMin), out double err)) return s;
            double adjust = Math.Max(err, -MaxShare * Math.Max(0, s.Value));
            return s with { Value = Math.Round(s.Value + adjust, 4) };
        }).ToList();
    }
}
