using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

/// <summary>
/// The house load actually measured overnight and in the morning, from the telemetry samples, so the floor does not have to
/// rely on two numbers typed into the options. Car charging is taken out. Needs a few nights of samples; otherwise the
/// caller keeps its options.
/// </summary>
public static class MeasuredLoad
{
    public const int MinNights = 3;
    public const double OvernightSafety = 1.05;
    public const double MorningPercentile = 0.75;
    public const double NightStartHour = 21;
    public const double NightEndHour = 6;
    public const double MorningEndHour = 7.5;
    /// <summary>A night or morning needs this share of its expected samples to count.</summary>
    public const double MinCoverage = 0.5;

    public record Result(double? OvernightKw, double? MorningKw, int Nights, int Mornings)
    {
        public string Text(double optionOvernight, double optionMorning) =>
            $"overnight load {(OvernightKw is double o ? $"{o:0.00} kW measured over {Nights} nights" : $"{optionOvernight:0.00} kW from the option (only {Nights} nights measured)")}, " +
            $"morning load {(MorningKw is double m ? $"{m:0.00} kW measured over {Mornings} mornings" : $"{optionMorning:0.00} kW from the option (only {Mornings} mornings measured)")}";
    }

    private static double HomeKw(TelemetrySample s) =>
        Math.Max(0, (s.HomePowerW ?? 0) - Math.Max(0, s.EvPowerW ?? 0)) / 1000.0;

    private static double Percentile(List<double> values, double p)
    {
        values.Sort();
        double pos = (values.Count - 1) * p;
        int lo = (int)Math.Floor(pos), hi = (int)Math.Ceiling(pos);
        return values[lo] + (values[hi] - values[lo]) * (pos - lo);
    }

    public static Result Compute(IEnumerable<TelemetrySample> samples, DateTimeOffset now, int sampleMinutes)
    {
        sampleMinutes = Math.Clamp(sampleMinutes <= 0 ? 5 : sampleMinutes, 1, 60);
        var withHome = samples.Where(s => s.HomePowerW is not null && s.Timestamp <= now).ToList();

        // A night belongs to the evening it starts on (21:00 to 06:00 the next day).
        var nights = new Dictionary<DateOnly, List<double>>();
        var mornings = new Dictionary<DateOnly, List<double>>();
        foreach (var s in withHome)
        {
            double hour = s.Timestamp.Hour + s.Timestamp.Minute / 60.0;
            var date = DateOnly.FromDateTime(s.Timestamp.DateTime);
            if (hour >= NightStartHour) Add(nights, date, HomeKw(s));
            else if (hour < NightEndHour) Add(nights, date.AddDays(-1), HomeKw(s));
            else if (hour < MorningEndHour) Add(mornings, date, HomeKw(s));
        }

        // Only complete past nights and mornings count: today's partial data would skew them.
        var today = DateOnly.FromDateTime(now.DateTime);
        int expectedNight = (int)((24 - NightStartHour + NightEndHour) * 60 / sampleMinutes);
        int expectedMorning = (int)((MorningEndHour - NightEndHour) * 60 / sampleMinutes);
        // The night that started yesterday is still running until 06:00.
        var lastNight = now.Hour < NightEndHour ? today.AddDays(-2) : today.AddDays(-1);
        var nightMeans = nights.Where(n => n.Key <= lastNight && n.Value.Count >= expectedNight * MinCoverage)
            .Select(n => n.Value.Average()).ToList();
        var morningMeans = mornings.Where(m => m.Key < today && m.Value.Count >= expectedMorning * MinCoverage)
            .Select(m => m.Value.Average()).ToList();

        double? overnight = nightMeans.Count >= MinNights ? Math.Round(nightMeans.Average() * OvernightSafety, 3) : null;
        double? morning = morningMeans.Count >= MinNights ? Math.Round(Percentile(morningMeans, MorningPercentile), 3) : null;
        return new Result(overnight, morning, nightMeans.Count, morningMeans.Count);
    }

    private static void Add(Dictionary<DateOnly, List<double>> map, DateOnly key, double value)
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = new List<double>();
        list.Add(value);
    }
}
