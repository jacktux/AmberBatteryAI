namespace AmberBatteryAI.Services;

public enum FloorSource { Unknown, Hourly, LumpSum }

/// <summary>Everything the floor depends on, as typed values. No I/O and no clock: <see cref="Now"/> is the local time.</summary>
public sealed record FloorInput(
    double? SocPercent,
    double CapacityKwh,
    double NetSolarKwhUntil18,
    double AvgLoadKw,
    double DaytimeLoadKw,
    double HeatingReserveKwh,
    DateTime Now,
    double ConservePercent,
    double SolarConfidence,
    IReadOnlyList<SocPlanner.SolarSlot> SolarSlots,
    double MorningSolarStartHour,
    double MorningLoadKw,
    double ReserveKwh);

/// <summary>
/// The lowest stored energy the battery may fall to now (F1, F5). <see cref="Kwh"/> is null when the SOC is unknown.
/// </summary>
public sealed record FloorResult(double? Kwh, double FloorSoc, double StoredKwh, double? SurplusKwh, FloorSource Source, double ReserveKwh)
{
    public bool Known => Kwh.HasValue;

    /// <summary>True when the floor can drive the other planners: known, and a battery size to divide by.</summary>
    public bool UsableForPlanning { get; init; }
}

public static class FloorPlanner
{
    /// <summary>
    /// The floor in kWh at <see cref="FloorInput.Now"/>: the hourly balance, else <paramref name="fallbackKwh"/> when given, else the lump-sum floor.
    /// The day projection passes the floor the optimizer just computed as its fallback.
    /// </summary>
    public static (double Kwh, FloorSource Source) Floor(FloorInput i, double? fallbackKwh = null)
    {
        var hourly = SocPlanner.HourlyFloorKwh(i.CapacityKwh, i.Now, i.SolarSlots, i.AvgLoadKw, i.DaytimeLoadKw, i.HeatingReserveKwh,
            i.SolarConfidence, i.ConservePercent, i.MorningSolarStartHour, i.MorningLoadKw);
        if (hourly.HasValue) return (hourly.Value, FloorSource.Hourly);
        if (fallbackKwh.HasValue) return (fallbackKwh.Value, FloorSource.LumpSum);
        return (SocPlanner.FloorKwh(i.CapacityKwh, i.AvgLoadKw, i.NetSolarKwhUntil18, i.HeatingReserveKwh, i.Now.TimeOfDay.TotalHours, i.ConservePercent), FloorSource.LumpSum);
    }

    /// <summary>
    /// Hourly backward balance, falling back to the lump-sum floor when there is no solar forecast. The surplus is what is stored
    /// above the floor and the reserve. The floor SOC is the floor plus the reserve, never below the conserve target.
    /// </summary>
    public static FloorResult Compute(FloorInput i)
    {
        double hardFloorSoc = SocPlanner.EffectiveHardFloorPercent(i.ConservePercent);
        if (i.SocPercent is not double socPct)
            return new FloorResult(null, hardFloorSoc, 0, null, FloorSource.Unknown, i.ReserveKwh);

        double stored = socPct / 100.0 * i.CapacityKwh;
        var (floorKwh, source) = Floor(i);

        // The prompt and the planners saw the floor rounded to two places.
        floorKwh = Math.Round(floorKwh, 2);
        double surplus = Math.Max(0, Math.Round(stored - floorKwh - i.ReserveKwh, 2));
        bool usable = i.CapacityKwh > 0;
        double floorSoc = usable
            ? Math.Max(hardFloorSoc, (floorKwh + i.ReserveKwh) / i.CapacityKwh * 100.0)
            : hardFloorSoc;
        return new FloorResult(floorKwh, floorSoc, stored, surplus, source, i.ReserveKwh) { UsableForPlanning = usable };
    }
}
