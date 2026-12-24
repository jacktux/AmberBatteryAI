using System.Globalization;

namespace AmberBatteryAI.Services;

/// <summary>
/// Decides when the hot water tank may be heated to the FULL target (80 C). FULL is only allowed when solar can pay
/// for the extra heating without putting the 18:00 battery requirement (enough to reach 30% at 06:00 next day) at risk. Otherwise the tank stays on MINIMAL (60 C).
/// </summary>
public static partial class HotWaterPlanner
{
    public const double FullTempC = 80;
    public const double MinimalTempC = 60;
    public const double FullWindowStartHour = 11;
    public const double FullWindowEndHour = 16;
    public const double MinimalHeatingEndHour = 16.5;
    public const double MinSocPercent = 25;

    /// <param name="Ok">True when the mode may be FULL.</param>
    /// <param name="Detail">Why, in words the model and the decision history can show.</param>
    /// <param name="ReserveKwh">
    /// Battery energy to keep for the heating, so exports do not use it. When FULL is allowed it is the energy to reach 80 C
    /// (zero when the grid pays for it). Otherwise it is the energy still needed to reach 60 C, until heating stops at 16:30.
    /// </param>
    /// <summary>The car as seen by the Full check: how fast it draws now, what it still needs, and its priority.</summary>
    public record CarDraw(double PowerKw, double? NeedKwh, bool? Plugged, EvPriority Priority, double AssumedChargeKw = 3.7);

    /// <summary>Energy the car is expected to take from now until 18:00. Charging cars take their current power until their need is met; a Must Charge car that is plugged in but not drawing yet is assumed to start at the assumed wallbox power.</summary>
    public static double CarKwhUntil18(CarDraw? car, double hourOfDay)
    {
        if (car is null || car.Plugged == false) return 0;
        double hours = Math.Max(0, 18 - hourOfDay);
        double need = car.NeedKwh ?? double.MaxValue;
        if (need <= 0) return 0;
        double kw = car.PowerKw > 0.2 ? car.PowerKw : car.Priority == EvPriority.MustCharge ? Math.Max(0, car.AssumedChargeKw) : 0;
        return Math.Round(Math.Min(need, kw * hours), 2);
    }

    /// <summary>
    /// Battery energy the hot water heating is expected to use before <paramref name="beforeHour"/> (the premium window opens), so grid
    /// buying can cover it while the price is low. Zero when the tank is at 80 C or unknown, or the Full window opens at or after
    /// <paramref name="beforeHour"/>. Inside the Full window it counts only while the check says YES; before it the schedule is expected to trigger.
    /// </summary>
    public static double ExpectedHeatingKwhBefore(double? tankC, double hourOfDay, double beforeHour, double kwhPerDegC, bool fullOkNow, bool solarCoversFull)
    {
        if (tankC is not double t || t >= FullTempC || kwhPerDegC <= 0 || hourOfDay >= beforeHour) return 0;
        bool fullLikely = FullWindowStartHour < beforeHour && solarCoversFull && (hourOfDay < FullWindowStartHour || fullOkNow);
        // On grid days the tank stays on Minimal: only the heating up to 60 C still to come is counted.
        double target = fullLikely ? FullTempC : hourOfDay < MinimalHeatingEndHour ? MinimalTempC : t;
        return Math.Round(Math.Max(0, target - t) * kwhPerDegC, 2);
    }

    public record FullAssessment(bool Ok, string Detail, double ReserveKwh, bool SolarCoversFull = true)
    {
        public string Text => (Ok ? "YES - " : "NO - ") + Detail;
    }

    /// <summary>An already-Full tank stays Full while solar is this far short of the fill-up plus heating, so the check does not flip at the line.</summary>
    public const double GridDayHoldKwh = 3;

    /// <summary>
    /// Full is for days when solar pays for it. When the net solar still to come cannot cover refilling the battery (<paramref name="roomKwh"/>
    /// to the import stop SOC) plus the Full heating, the battery has to be topped up from the grid, so the tank stays on Minimal (60 C).
    /// <paramref name="roomKwh"/> null skips the rule. A negative import price (heating is paid) is exempt.
    /// </summary>
    public static FullAssessment AssessFull(
        double? tankC, double? socPercent, double capacityKwh, double netSolarKwhUntil18, double requiredKwhAt18, double kwhPerDegC, double hourOfDay,
        double? importPriceNow, CarDraw? car, double minSocPercent, double marginKwh, bool alreadyFull, double? roomKwh)
    {
        var r = AssessFull(tankC, socPercent, capacityKwh, netSolarKwhUntil18, requiredKwhAt18, kwhPerDegC, hourOfDay, importPriceNow, car, minSocPercent, marginKwh, alreadyFull);
        if (roomKwh is not double room || tankC is not double t || t >= FullTempC || importPriceNow is < 0) return r;

        double heat = (FullTempC - t) * kwhPerDegC;
        double need = room + heat;
        double have = netSolarKwhUntil18 + (alreadyFull ? GridDayHoldKwh : 0);
        if (have >= need) return r;
        string why = $"net solar {N(netSolarKwhUntil18)} kWh cannot cover refilling the battery ({N(room)} kWh room) plus heating {N(t)} C to {FullTempC:0} C ({N(heat)} kWh), so the battery would be filled from the grid: staying on Minimal";
        return r with { Ok = false, Detail = r.Ok ? why : $"{r.Detail}; {why}", SolarCoversFull = false };
    }

    public static FullAssessment AssessFull(
        double? tankC,
        double? socPercent,
        double capacityKwh,
        double netSolarKwhUntil18,
        double requiredKwhAt18,
        double kwhPerDegC,
        double hourOfDay,
        double? importPriceNow,
        CarDraw? car = null,
        double minSocPercent = MinSocPercent,
        double marginKwh = 0,
        bool alreadyFull = false)
    {
        if (tankC is null)
            return new FullAssessment(false, "tank temperature unavailable", 0);

        double minimalReserveKwh = hourOfDay < MinimalHeatingEndHour
            ? Math.Max(0, (MinimalTempC - tankC.Value) * kwhPerDegC)
            : 0;

        if (tankC >= FullTempC)
            return new FullAssessment(false, $"tank is already at {N(tankC.Value)} C", minimalReserveKwh);

        if (importPriceNow is < 0)
            return new FullAssessment(true, $"import price is negative ({P(importPriceNow.Value)} $/kWh), so heating from the grid is paid", 0);

        if (hourOfDay < FullWindowStartHour || hourOfDay >= FullWindowEndHour)
            return new FullAssessment(false, $"outside the {FullWindowStartHour:00}:00-{FullWindowEndHour:00}:00 solar heating window", minimalReserveKwh);
        if (socPercent is null)
            return new FullAssessment(false, "battery SOC unavailable", minimalReserveKwh);
        // Once the tank is already on Full it may continue a few points lower, so it does not flip at the line.
        double socNeeded = alreadyFull ? Math.Max(MinSocPercent, minSocPercent - 5) : minSocPercent;
        if (socPercent < socNeeded)
            return new FullAssessment(false, $"battery SOC is below {socNeeded:0}%", minimalReserveKwh);

        double storedKwh = socPercent.Value / 100 * capacityKwh;
        double targetKwh = requiredKwhAt18;
        double kwhToFull = (FullTempC - tankC.Value) * kwhPerDegC;
        double carKwh = CarKwhUntil18(car, hourOfDay);
        double projectedKwh = storedKwh + netSolarKwhUntil18 - kwhToFull - carKwh;
        string carText = carKwh > 0 ? $", with the car taking about {N(carKwh)} kWh ({(car!.PowerKw > 0.2 ? $"charging at {N(car.PowerKw)} kW" : "Must Charge")})" : "";

        if (projectedKwh < targetKwh + Math.Max(0, marginKwh))
            return new FullAssessment(false, $"06:00 target at risk (needs a {N(Math.Max(0, marginKwh))} kWh margin): heating {N(tankC.Value)} C to {FullTempC:0} C needs about {N(kwhToFull)} kWh, leaving a projected {N(projectedKwh)} kWh at 18:00{carText} against the {N(targetKwh)} kWh needed to reach 30% at 06:00", minimalReserveKwh);

        return new FullAssessment(
            true,
            $"heating {N(tankC.Value)} C to {FullTempC:0} C needs about {N(kwhToFull)} kWh and the projected battery at 18:00 is still {N(projectedKwh)} kWh{carText} (needed {N(targetKwh)} kWh)",
            kwhToFull);
    }

    private static string N(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    private static string P(double price) => price.ToString("0.###", CultureInfo.InvariantCulture);
}
