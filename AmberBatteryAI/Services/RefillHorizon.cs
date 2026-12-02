namespace AmberBatteryAI.Services;

/// <summary>
/// Energy sold tonight is replaced by tomorrow's solar, so a price after that refill is no reason to keep tonight's surplus.
/// The only energy worth keeping is what tomorrow's solar cannot replace (<see cref="KeepKwh"/>). This finds the point after
/// which feed-in prices are ignored by the look-ahead, and trims the forecast to it.
/// </summary>
public static class RefillHorizon
{
    /// <summary>Prices up to this long after tomorrow's solar takeover still count (the takeover is an estimate).</summary>
    public static readonly TimeSpan Margin = TimeSpan.FromHours(1);

    /// <summary>
    /// The latest time a later price should still count, or null when there is no cut-off: there is no Solcast forecast for
    /// tomorrow, or today's solar takeover has not happened yet (the battery will be refilled today, not tomorrow).
    /// </summary>
    public static DateTimeOffset? Cutoff(DateTime now, bool tomorrowForecastKnown, IReadOnlyList<SocPlanner.SolarSlot> solarSlots,
        double avgLoadKw, double daytimeLoadKw, double solarConfidence, double morningSolarFallbackHour, double morningLoadKw)
    {
        if (!tomorrowForecastKnown) return null;

        DateTime sixAm = now.Date.AddHours(6);
        if (sixAm <= now) sixAm = sixAm.AddDays(1);
        DateTime takeover = SocPlanner.MorningSolarTakeover(sixAm, solarSlots, avgLoadKw, daytimeLoadKw, solarConfidence, morningSolarFallbackHour, morningLoadKw);
        if (takeover.Date != now.Date.AddDays(1)) return null;

        var local = DateTime.SpecifyKind(takeover, DateTimeKind.Local) + Margin;
        return new DateTimeOffset(local);
    }

    /// <summary>
    /// Energy to keep because tomorrow's net solar cannot fill the battery again from the conserve target: selling more than
    /// the rest would leave the battery short of full at the end of tomorrow's solar day.
    /// </summary>
    public static double KeepKwh(double roomKwh, double tomorrowNetSolarKwh) =>
        Math.Round(Math.Max(0, roomKwh - Math.Max(0, tomorrowNetSolarKwh)), 2);

    /// <summary>The slots up to the cut-off. Returns the original list when the cut-off would remove every slot.</summary>
    public static (List<ExportPricePlanner.Slot> Slots, bool Trimmed) Trim(IReadOnlyList<ExportPricePlanner.Slot> slots, DateTimeOffset? cutoff)
    {
        if (cutoff is not DateTimeOffset cut) return (slots.ToList(), false);
        var kept = slots.Where(s => s.Time <= cut).ToList();
        return kept.Count == 0 || kept.Count == slots.Count ? (slots.ToList(), false) : (kept, true);
    }
}
