using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

/// <summary>Every typed input the planners need, gathered before any decision is made. No I/O reaches the planners.</summary>
public sealed record CyclePlanInput
{
    // The moment and the battery
    public required DateTime LocalNow { get; init; }
    public required DateTimeOffset Now { get; init; }
    public required DateTimeOffset LocalNowOffset { get; init; }
    public required double? SocPercent { get; init; }
    public required double CapacityKwh { get; init; }
    public required double ConservePercent { get; init; }
    public required PlannerSettings Settings { get; init; }
    public required double AvgLoadKw { get; init; }
    public required double MorningLoadKw { get; init; }
    public required double RemainingSolarKwh { get; init; }
    public required IReadOnlyList<SocPlanner.SolarSlot> SolarSlots { get; init; }

    // Hot water (H1, H2)
    public required double? TankC { get; init; }
    public required double? ImportPrice { get; init; }
    public required HotWaterPlanner.CarDraw? CarDraw { get; init; }
    public required SolarDelivery.Result Delivery { get; init; }
    public required bool HotWaterAlreadyFull { get; init; }
    public required double HotWaterKwhPerDegC { get; init; }
    public required double HotWaterMinSoc { get; init; }
    public required double HotWaterMarginKwh { get; init; }

    // Reserve (F6)
    public required ReserveInput Reserve { get; init; }

    // Export (E2-E5, F8)
    public required IReadOnlyList<ExportPricePlanner.Slot> FeedInSlots { get; init; }
    public required double? LiveFeedIn { get; init; }
    public required double ExportPowerKw { get; init; }
    public required double ExportPriceHysteresis { get; init; }
    public required double? HomeLoadWatts { get; init; }
    public required double MaxExportWatts { get; init; }
    public required double CoverHours { get; init; }
    public required MiddayExport.Settings Midday { get; init; }
    public required bool MiddayPenaltyActive { get; init; }
    public required PeakPrep.Peak? Peak { get; init; }
    public required DateTimeOffset? LaterCutoff { get; init; }
    public required ForecastBiasReport? Bias { get; init; }
    public required double StopMarginPoints { get; init; }
    public required double MinExportStopSoc { get; init; }
    public required double MaxExportStopSoc { get; init; }

    // Grid buying (G1, G3)
    public required bool LookAheadBuyEnabled { get; init; }
    public required IReadOnlyList<PricePoint> BuyPrices { get; init; }
    public required double CheapImportPrice { get; init; }
    public required double StretchImportPrice { get; init; }
    public required double MaxImportPrice { get; init; }
    public required double MaxImportStopSoc { get; init; }
    public required double ImportSocHysteresis { get; init; }
    public required EvStatus Car { get; init; }
    public required double? EvPowerW { get; init; }
    public required double GridBuyPowerKw { get; init; }
    public required double LookAheadTolerance { get; init; }
    public required PeakPrep.Settings PeakSettings { get; init; }
    public required bool ForceOn { get; init; }
    public required double ForceTarget { get; init; }
    public required DateTimeOffset? PreviousNextBuyWindow { get; init; }
    public required TimeZoneInfo Zone { get; init; }
}

/// <summary>What the prompt shows for the export side. Strings are produced here once, at the boundary.</summary>
public sealed record ExportOutcome(string FloorKwh, string SurplusKwh, string BestWindow, string SuggestedPrice, string SuggestedPowerLimit, bool Hold, LeverEnvelope? Envelope);

public sealed record CyclePlan(
    SolarBudget Solar,
    HotWaterPlanner.FullAssessment HotWater,
    ReservePlan Reserve,
    FloorResult Floor,
    ExportStop ExportStop,
    ExportOutcome Export,
    GridBuyDecision GridBuy);

/// <summary>3.6: runs the pure planners in their documented order. Hot water first (its heating reserve feeds the floor, H4), then the reserve, the floor, the export, the stop SOC and the grid buy.</summary>
public static class CyclePlanner
{
    public static CyclePlan Plan(CyclePlanInput i)
    {
        double hour = i.LocalNow.TimeOfDay.TotalHours;

        var hotWater = HotWaterPlanner.Assess(new HotWaterInput(i.TankC, FiniteOrNull(i.SocPercent), i.CapacityKwh, i.RemainingSolarKwh, i.AvgLoadKw, i.ConservePercent, hour,
            i.ImportPrice, i.CarDraw, i.Delivery, i.HotWaterAlreadyFull, i.Settings.SolarConfidenceRaw, i.Settings.DaytimeLoadKw, i.HotWaterKwhPerDegC, i.HotWaterMinSoc, i.HotWaterMarginKwh, i.MaxImportStopSoc));

        var reserve = ReservePlanner.Plan(i.Reserve);
        var solar = SolarBudget.At(i.RemainingSolarKwh, i.AvgLoadKw, i.Settings.DaytimeLoadKw, hour, i.Settings.SolarConfidence);

        var floor = FloorPlanner.Compute(new FloorInput(i.SocPercent, i.CapacityKwh, solar.NetKwh, i.AvgLoadKw, i.Settings.DaytimeLoadKw, hotWater.ReserveKwh,
            i.LocalNow, i.ConservePercent, i.Settings.SolarConfidence, i.SolarSlots, i.Settings.MorningSolarStartHour, i.MorningLoadKw, reserve.TotalKwh));

        var stop = ExportStop.From(floor.FloorSoc, i.StopMarginPoints, i.MinExportStopSoc, i.MaxExportStopSoc);
        var export = Export(i, floor, reserve);
        var grid = GridBuy(i, floor, solar, hotWater);
        return new CyclePlan(solar, hotWater, reserve, floor, stop, export, grid);
    }

    private static double? FiniteOrNull(double? v) => v is double d && double.IsFinite(d) ? d : null;

    private static ExportOutcome Export(CyclePlanInput i, FloorResult floor, ReservePlan reserve)
    {
        const string u = "unknown";
        if (floor.Kwh is not double floorKwh || floor.SurplusKwh is not double surplus)
            return new ExportOutcome(u, u, u, u, u, false, null);

        double sellable = Math.Max(0, SocPlanner.SellableKwh(floor.StoredKwh, floorKwh, i.CapacityKwh, i.StopMarginPoints) - reserve.TotalKwh);
        ExportPlan plan;
        try
        {
            plan = ExportPlanner.Plan(new ExportPlanInput(i.FeedInSlots, i.Now, i.LocalNowOffset, i.LiveFeedIn, sellable, surplus, i.ExportPowerKw, i.ExportPriceHysteresis,
                i.HomeLoadWatts, i.MaxExportWatts, i.CoverHours, i.Midday, i.MiddayPenaltyActive, i.Peak, i.LaterCutoff, i.Bias));
        }
        catch
        {
            const string x = "unavailable";
            return new ExportOutcome(floorKwh.ToString("0.##"), surplus.ToString("0.##"), x, x, x, false, null);
        }

        string window, price, limit;
        bool hold = false;
        LeverEnvelope? envelope = null;
        switch (plan.Status)
        {
            case ExportPlanStatus.Ready:
                (window, price, limit, hold, envelope) = (plan.Window, plan.Price.ToString("0.000"), plan.PowerLimitWatts.ToString(), plan.Hold, plan.Envelope);
                break;
            default:
                (window, price, limit) = (u, u, u);
                break;
        }

        if (reserve.TotalKwh > 0 && window.Length > 0 && window != "unknown" && window != "unavailable")
            window += $" | keeping {reserve.TotalKwh:0.##} kWh above the floor because {reserve.Note}; the rest is sold tonight";
        return new ExportOutcome(floorKwh.ToString("0.##"), surplus.ToString("0.##"), window, price, limit, hold, envelope);
    }

    private static GridBuyDecision GridBuy(CyclePlanInput i, FloorResult floor, SolarBudget solar, HotWaterPlanner.FullAssessment hotWater)
    {
        double hour = i.LocalNow.TimeOfDay.TotalHours;
        bool floorKnown = floor.Known && floor.UsableForPlanning;
        double soc = i.SocPercent ?? 0;
        double floorKwh = floor.Kwh ?? 0;

        var baseInput = new GridBuyInput(i.ImportPrice, soc, i.CapacityKwh, floorKwh, solar.NetKwh, i.ConservePercent, i.CheapImportPrice,
            i.LookAheadBuyEnabled ? 0 : i.StretchImportPrice, i.MaxImportPrice, i.MaxImportStopSoc, i.Car.NeedKwh, i.Car.Priority);

        var look = new LookAheadBuyInput(i.LocalNow, soc, i.CapacityKwh, floorKwh, i.ConservePercent, i.AvgLoadKw, i.Settings.DaytimeLoadKw, i.MorningLoadKw,
            i.Settings.SolarConfidence, i.Settings.MorningSolarStartHour, i.SolarSlots, i.BuyPrices, i.ImportPrice, i.StretchImportPrice, i.MaxImportPrice, i.MaxImportStopSoc,
            i.GridBuyPowerKw, i.LookAheadTolerance,
            LookAheadBuyPlanner.CarShareKwh(i.Car.NeedKwh, i.Car.Priority, i.EvPowerW, solar.NetKwh, soc / 100 * i.CapacityKwh, floorKwh));

        var resell = new PeakPrep.ResellInput(i.LocalNow, soc, i.CapacityKwh, i.MaxImportStopSoc, i.MaxImportPrice, i.SolarSlots, i.Settings.SolarConfidence,
            i.Settings.DaytimeLoadKw, i.BuyPrices, i.ImportPrice, i.GridBuyPowerKw, i.LookAheadTolerance,
            HotWaterPlanner.ExpectedHeatingKwhBefore(i.TankC, hour, i.PeakSettings.StartHour, i.HotWaterKwhPerDegC, hotWater.Ok, hotWater.SolarCoversFull));

        return GridBuyArbiter.Decide(new GridBuyArbiterInput(floorKnown, i.SocPercent is not null, baseInput, i.LookAheadBuyEnabled, look, i.PeakSettings, i.Peak, resell,
            i.ForceOn, soc, i.ForceTarget, i.MaxImportStopSoc, i.ImportPrice, i.MaxImportPrice, i.PreviousNextBuyWindow, i.Zone));
    }
}
