using System.Globalization;
using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

/// <summary>
/// Tariffs such as Endeavour Energy N61 charge a small penalty on grid export in a midday window once a monthly
/// allowance is used up. The allowance is a per-day figure averaged over the billing month, so the month's pool is
/// FreeKwh x days in the month. This tracks the month's export in that window and takes the penalty off the prices the
/// export planner sees, so the battery is not sold at midday for less than the penalty costs.
/// </summary>
public static class MiddayExport
{
    /// <summary>Treat the allowance as used this close to the limit, so one 30-minute run cannot overshoot it by much.</summary>
    public const double SafetyMarginKwh = 1.0;

    /// <param name="FreeKwh">Penalty-free export per day (averaged over the month), not a monthly total.</param>
    public record Settings(double PenaltyPerKwh, double FreeKwh, double StartHour, double EndHour)
    {
        public bool Enabled => PenaltyPerKwh > 0 && EndHour > StartHour;
    }

    public record Status(bool Enabled, double UsedKwh, double RemainingKwh, bool PenaltyActive, string Text);

    public static Settings From(IConfiguration config) => new(
        config.GetValue("Optimizer:MiddayExportPenalty", 0.0),
        Math.Max(0, config.GetValue("Optimizer:MiddayExportFreeKwh", 8.0)),
        config.GetValue("Optimizer:MiddayWindowStartHour", 10.0),
        config.GetValue("Optimizer:MiddayWindowEndHour", 14.0));

    /// <summary>The penalty-free pool for the calendar month containing <paramref name="asOf"/>: kWh per day x days in the month.</summary>
    public static double MonthAllowanceKwh(DateTimeOffset asOf, Settings s) => s.FreeKwh * DateTime.DaysInMonth(asOf.Year, asOf.Month);

    public static bool InWindow(DateTimeOffset time, Settings s)
    {
        double hour = time.Hour + time.Minute / 60.0;
        return hour >= s.StartHour && hour < s.EndHour;
    }

    /// <summary>
    /// Grid export in the window so far this calendar month. Each sample holds until the next one for at most
    /// <paramref name="maxGap"/>, as in the P&amp;L, so gaps are not filled with made-up energy.
    /// </summary>
    public static double MonthToDateKwh(IEnumerable<TelemetrySample> samples, DateTimeOffset asOf, Settings s, TimeSpan maxGap)
    {
        if (!s.Enabled) return 0;
        var ordered = samples.OrderBy(x => x.Timestamp).ToList();
        double total = 0;
        for (int i = 0; i < ordered.Count; i++)
        {
            var sample = ordered[i];
            if (sample.Timestamp.Year != asOf.Year || sample.Timestamp.Month != asOf.Month) continue;
            if (!InWindow(sample.Timestamp, s) || sample.GridExportW is not double exportW) continue;

            var until = i + 1 < ordered.Count ? ordered[i + 1].Timestamp : asOf;
            var span = until - sample.Timestamp;
            if (span > maxGap) span = maxGap;
            if (span > TimeSpan.Zero) total += Math.Max(0, exportW) / 1000.0 * span.TotalHours;
        }

        return total;
    }

    public static Status Assess(double usedKwh, Settings s, DateTimeOffset asOf)
    {
        if (!s.Enabled) return new Status(false, 0, 0, false, "off");
        double allowance = MonthAllowanceKwh(asOf, s);
        double remaining = Math.Max(0, allowance - usedKwh);
        bool active = remaining <= SafetyMarginKwh;
        string text = $"midday export {usedKwh.ToString("0.0", CultureInfo.InvariantCulture)} of {allowance.ToString("0.#", CultureInfo.InvariantCulture)} kWh this month ({s.FreeKwh.ToString("0.#", CultureInfo.InvariantCulture)} kWh/day x {DateTime.DaysInMonth(asOf.Year, asOf.Month)} days) " +
            (active
                ? $"- allowance used, ${s.PenaltyPerKwh.ToString("0.###", CultureInfo.InvariantCulture)}/kWh penalty applies {s.StartHour:0.#}:00-{s.EndHour:0.#}:00"
                : $"- {remaining.ToString("0.0", CultureInfo.InvariantCulture)} kWh still penalty-free");
        return new Status(true, Math.Round(usedKwh, 2), Math.Round(remaining, 2), active, text);
    }

    /// <summary>Takes the penalty off every slot inside the window. Slots outside it are unchanged.</summary>
    public static List<ExportPricePlanner.Slot> Adjust(IReadOnlyList<ExportPricePlanner.Slot> slots, Settings s, bool penaltyActive) =>
        slots.Select(slot => penaltyActive && InWindow(slot.Time.ToLocalTime(), s)
            ? slot with { Value = slot.Value - s.PenaltyPerKwh }
            : slot).ToList();
}
