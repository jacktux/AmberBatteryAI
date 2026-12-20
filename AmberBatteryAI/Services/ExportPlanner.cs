namespace AmberBatteryAI.Services;

/// <summary>E2: the midday export penalty as a price transform with an explicit inverse. Home Assistant compares gross prices.</summary>
public sealed record MiddayPriceTransform(MiddayExport.Settings Settings, bool PenaltyActive, DateTimeOffset LocalNow)
{
    /// <summary>The penalty that applies to the live price right now.</summary>
    public double PenaltyNow => PenaltyActive && MiddayExport.InWindow(LocalNow, Settings) ? Settings.PenaltyPerKwh : 0;

    /// <summary>Slot prices net of the penalty inside the window.</summary>
    public List<ExportPricePlanner.Slot> Net(IReadOnlyList<ExportPricePlanner.Slot> slots) => MiddayExport.Adjust(slots, Settings, PenaltyActive);

    /// <summary>The inverse of <see cref="Net"/>.</summary>
    public List<ExportPricePlanner.Slot> Restore(IReadOnlyList<ExportPricePlanner.Slot> slots) =>
        slots.Select(s => PenaltyActive && MiddayExport.InWindow(s.Time.ToLocalTime(), Settings) ? s with { Value = s.Value + Settings.PenaltyPerKwh } : s).ToList();

    public double? NetLive(double? gross) => gross - PenaltyNow;

    /// <summary>The inverse of <see cref="NetLive"/> and the conversion of the chosen threshold back to what Home Assistant compares.</summary>
    public double Gross(double net) => net + PenaltyNow;
}

/// <summary>E4: the hold chain. The look-ahead decides first; a premium sell window (peak prep) can turn a SELL into a HOLD.</summary>
public static class ExportHoldPolicy
{
    public static ExportPricePlanner.LookAhead Resolve(ExportPricePlanner.LookAhead look, PeakPrep.Peak? peak, double? netLivePrice, double penaltyNow)
    {
        if (look.Hold || peak is null || netLivePrice is not double live || !PeakPrep.ShouldHold(peak, look.NowPrice, live + penaltyNow))
            return look;
        return look with
        {
            Hold = true,
            LaterTime = new DateTimeOffset(peak.BestTime),
            LaterPrice = peak.Price,
            LaterDiscountedPrice = Math.Round(peak.Price * PeakPrep.PeakTrust, 3),
            Reason = "holding for the premium sell window"
        };
    }
}

/// <summary>F8: the export stop SOC, computed once.</summary>
public sealed record ExportStop(double Unclamped, double Planned)
{
    /// <summary>
    /// <see cref="Unclamped"/> is the floor plus the margin, capped at 100: the code's own stop before the safety clamp.
    /// <see cref="Planned"/> adds the option limits and rounds: what the prompt shows as the real start level.
    /// </summary>
    public static ExportStop From(double floorSoc, double marginPoints, double minStopSoc, double maxStopSoc)
    {
        double raw = Math.Min(100.0, floorSoc + marginPoints);
        return new ExportStop(raw, Math.Round(Math.Clamp(raw, minStopSoc, maxStopSoc), 0));
    }
}

public enum ExportPlanStatus { NoSlots, NoThreshold, Ready }

public sealed record ExportPlanInput(
    IReadOnlyList<ExportPricePlanner.Slot> Slots,
    DateTimeOffset Now,
    DateTimeOffset LocalNow,
    double? LiveFeedIn,
    double SellableKwh,
    double SurplusKwh,
    double ExportPowerKw,
    double ExportPriceHysteresis,
    double? HomeLoadWatts,
    double MaxExportWatts,
    double CoverHours,
    MiddayExport.Settings Midday,
    bool MiddayPenaltyActive,
    PeakPrep.Peak? Peak,
    DateTimeOffset? LaterCutoff,
    ForecastBiasReport? Bias);

/// <summary>The export decision inputs resolved once (E2-E5). <see cref="Price"/> is gross, as Home Assistant compares it.</summary>
public sealed record ExportPlan(
    ExportPlanStatus Status,
    string Window,
    double Price,
    double Threshold,
    int PowerLimitWatts,
    bool Hold,
    LeverEnvelope? Envelope,
    int HoldLimitWatts,
    int SellNowLimitWatts)
{
    public static ExportPlan None(ExportPlanStatus status) => new(status, "unknown", 0, 0, 0, false, null, 0, 0);
}

public static class ExportPlanner
{
    /// <summary>E3: midday net-of-penalty, then trim at tomorrow's refill, then the opt-in forecast bias shift, in that order.</summary>
    public static (List<ExportPricePlanner.Slot> Slots, bool Trimmed) PrepareSlots(IReadOnlyList<ExportPricePlanner.Slot> slots, MiddayPriceTransform midday, DateTimeOffset? laterCutoff, ForecastBiasReport? bias, DateTimeOffset now)
    {
        var (trimmed, wasTrimmed) = RefillHorizon.Trim(midday.Net(slots), laterCutoff);
        return (ForecastBiasAdjust.Apply(trimmed, now, bias), wasTrimmed);
    }

    public static ExportPlan Plan(ExportPlanInput i)
    {
        if (i.Slots.Count == 0) return ExportPlan.None(ExportPlanStatus.NoSlots);

        var midday = new MiddayPriceTransform(i.Midday, i.MiddayPenaltyActive, i.LocalNow);
        var (slots, trimmed) = PrepareSlots(i.Slots, midday, i.LaterCutoff, i.Bias, i.Now);
        double penaltyNow = midday.PenaltyNow;

        double? suggested = ExportPricePlanner.SuggestThreshold(slots, i.Now, i.SellableKwh, i.ExportPowerKw);
        if (suggested is null) return ExportPlan.None(ExportPlanStatus.NoThreshold);

        double? live = midday.NetLive(i.LiveFeedIn);
        var look = ExportPricePlanner.CompareWithLater(slots, i.Now, i.ExportPowerKw, live, i.SellableKwh);
        look = ExportHoldPolicy.Resolve(look, i.Peak, live, penaltyNow);

        double forecastMax = slots.Max(s => s.Value);
        double threshold = ExportPricePlanner.ApplyLookAhead(suggested.Value, look, live, forecastMax, i.ExportPriceHysteresis);

        int LimitFor(double thr) => ExportPricePlanner.SuggestExportRamp(slots, i.Now, live, i.SurplusKwh,
            ExportPricePlanner.EffectiveSellFloor(thr, i.ExportPriceHysteresis), i.MaxExportWatts, i.HomeLoadWatts, i.CoverHours, thr).LimitWatts;

        var ramp = ExportPricePlanner.SuggestExportRamp(slots, i.Now, live, i.SurplusKwh,
            ExportPricePlanner.EffectiveSellFloor(threshold, i.ExportPriceHysteresis), i.MaxExportWatts, i.HomeLoadWatts, i.CoverHours, threshold);

        // Windows are 30-minute averages, so a single 5-minute blip is not reported as the best window.
        var best = ExportPricePlanner.Smooth(slots).MaxBy(s => s.Value)!;
        string window = $"{best.Time.ToLocalTime():HH:mm} @ ${Math.Round(best.Value, 3)}/kWh (30-min average) | look-ahead: {look.Text(t => t.ToLocalTime().ToString("HH:mm"))}";
        window += $" | export ramp: {ramp.LimitWatts} W ({ramp.Text})";
        if (trimmed && i.LaterCutoff is DateTimeOffset cut) window += $" | prices after {cut.ToLocalTime():ddd HH:mm} are ignored because tomorrow's solar refills the battery";
        if (i.MiddayPenaltyActive) window += $" | feed-in prices {i.Midday.StartHour:0.#}:00-{i.Midday.EndHour:0.#}:00 are shown net of the ${i.Midday.PenaltyPerKwh:0.###}/kWh midday export penalty";

        // E5: the limit that goes with each strategy, sized the same way as the code's own.
        double holdThreshold = ExportPricePlanner.ApplyLookAhead(suggested.Value, look with { Hold = true }, live, forecastMax, i.ExportPriceHysteresis);
        int holdLimit = LimitFor(holdThreshold);
        int sellNowLimit = LimitFor(LeverPlanner.SellNowPrice(suggested.Value, live));
        var envelope = new LeverEnvelope(live, suggested.Value, threshold, look.Hold, look.LaterPrice, look.LaterDiscountedPrice, forecastMax, i.ExportPriceHysteresis,
            holdLimit, sellNowLimit, penaltyNow);

        return new ExportPlan(ExportPlanStatus.Ready, window, Math.Round(midday.Gross(threshold), 3), threshold, ramp.LimitWatts, look.Hold, envelope, holdLimit, sellNowLimit);
    }
}
