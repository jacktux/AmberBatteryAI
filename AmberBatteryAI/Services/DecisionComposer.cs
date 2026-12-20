using System.Globalization;
using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

/// <summary>Everything the post-AI composition needs. Values are typed and already parsed; nothing here reads Home Assistant or the clock.</summary>
public sealed record ComposeInput
{
    public required OptimizerDecision Ai { get; init; }
    public required AiLevers? Levers { get; init; }
    public required AiAuthority Authority { get; init; }
    public required LeverEnvelope? Envelope { get; init; }
    public required double? LiveFeedIn { get; init; }
    public required bool FloorParsed { get; init; }
    public required double? SuggestedExportPrice { get; init; }
    public required int? SuggestedExportLimit { get; init; }
    public required double? SurplusKwh { get; init; }
    public required double SocNow { get; init; }
    public required double ConservePercent { get; init; }
    public required double StopMarginPoints { get; init; }
    public required double CodeStopSoc { get; init; }
    public required double PlannedExportStopSoc { get; init; }
    public required double ExportSocHysteresis { get; init; }
    public required double ImportSocHysteresis { get; init; }
    public required bool LookAheadHold { get; init; }
    public required PeakPrep.Settings PeakSettings { get; init; }
    public required DateTime LocalNow { get; init; }
    public required double? HomeLoadWatts { get; init; }
    public required GridBuyPlan GridBuy { get; init; }
    public required bool ForceBuying { get; init; }
    public required double GridBuyPowerWatts { get; init; }
    public required string? CurrentImportState { get; init; }
    public required double? ImportMinStopSoc { get; init; }
    public required string? HotWaterOption { get; init; }
    public required bool HotWaterFullOk { get; init; }
    public required string HotWaterDetail { get; init; }

    public required double MinExportPrice { get; init; }
    public required double MaxExportPrice { get; init; }
    public required double MinExportSoc { get; init; }
    public required double MaxExportSoc { get; init; }
    public required double MaxExportWatts { get; init; }
    public required double MinImportPrice { get; init; }
    public required double MaxImportPrice { get; init; }
    public required double MinImportSoc { get; init; }
    public required double MaxImportSoc { get; init; }
    public required double MaxPowerWatts { get; init; }
}

public sealed record ComposedDecision(
    OptimizerDecision Decision,
    double SafeExportPrice,
    double SafeExportStopSoc,
    double SafeExportLimit,
    double SafeImportPrice,
    double SafeImportStopSoc,
    double SafeImportLimit,
    string? HotWaterOption,
    string? HotWaterAction,
    List<string> Overrides,
    bool SpikeApplied,
    bool LeverApplied,
    LeverResult? LeverResult,
    double CodeStopSoc,
    bool LookAheadHold,
    string PeakPaceText,
    bool ExportDisabled);

/// <summary>
/// 4.2: the post-AI decision, composed from the model's answer and the plan. Pure and ordered exactly as the worker applied it:
/// spike or plan (and levers by AiAuthority: Off skips them, Shadow evaluates without applying, On applies) -> export power limit
/// -> peak pace -> HOLD mode -> clamp -> grid buy (price guard, 0.055 margin) -> import policy -> price guard (0.10 margin) -> hot water.
/// </summary>
public static class DecisionComposer
{
    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    private static bool Is(string? mode, string name) => string.Equals(mode?.Trim(), name, StringComparison.OrdinalIgnoreCase);

    public static ComposedDecision Compose(ComposeInput c)
    {
        var decision = c.Ai;
        var overrides = new List<string>();
        LeverResult? leverResult = null;
        bool leverApplied = false, spikeApplied = false, disabled = false;
        double codeStopSoc = c.CodeStopSoc;
        bool hold = c.LookAheadHold;
        bool spike = SpikePolicy.IsSpike(c.LiveFeedIn);

        if (spike)
        {
            double live = c.LiveFeedIn!.Value;
            var (price, stop) = SpikePolicy.Override(live, c.SuggestedExportPrice, c.ConservePercent);
            decision = decision with { ExportPrice = price, ExportStopSoc = stop };
            spikeApplied = true;
            overrides.Add($"Feed-in spike (${F(live)}/kWh): export_price {F(price)}, export_stop_soc {F(decision.ExportStopSoc)} (hard floor + 2); the floor is not applied.");
        }
        else if (c.FloorParsed && c.SuggestedExportPrice is double suggested)
        {
            codeStopSoc = c.CodeStopSoc;
            decision = decision with { ExportPrice = suggested, ExportStopSoc = codeStopSoc };

            if (c.Authority != AiAuthority.Off && c.Envelope is not null)
            {
                double surplus = c.SurplusKwh ?? 0;
                bool canSell = surplus > 0 && c.SocNow > SocPlanner.ExportStartSoc(c.PlannedExportStopSoc, c.ExportSocHysteresis);
                leverResult = LeverPlanner.Evaluate(c.Envelope, c.Levers, canSell);
                if (c.Authority == AiAuthority.On)
                {
                    leverApplied = true;
                    decision = decision with { ExportPrice = leverResult.ExportPrice, ExportStopSoc = Math.Min(100.0, codeStopSoc + leverResult.ReservePoints) };
                    hold = leverResult.Hold;
                    if (leverResult.Differs)
                        overrides.Add($"AI levers: {leverResult.Strategy}, export_price {F(leverResult.ExportPrice)}{(leverResult.ReservePoints > 0 ? $", +{F(leverResult.ReservePoints)} points reserve" : "")} (look-ahead said {(c.Envelope.CodeHold ? "HOLD" : "SELL NOW")} at {F(c.Envelope.CodeThreshold + c.Envelope.PriceOffset)})");
                }
            }

            if (Math.Abs(decision.ExportPrice - c.Ai.ExportPrice) > 0.0005)
                overrides.Add($"export_price {F(c.Ai.ExportPrice)} -> {F(decision.ExportPrice)} (computed)");
            if (Math.Abs(decision.ExportStopSoc - c.Ai.ExportStopSoc) > 0.5)
                overrides.Add($"export_stop_soc {F(c.Ai.ExportStopSoc)} -> {F(decision.ExportStopSoc)} (computed floor + {c.StopMarginPoints:0.#})");
        }
        else
        {
            decision = decision with { ExportPrice = 9.99 };
            overrides.Add("export_price 9.99: export disabled because the floor or suggested export price was unavailable.");
            disabled = true;
        }

        if (c.SuggestedExportLimit is int limit)
        {
            if (leverApplied && leverResult?.PowerLimitWatts is int leverLimit) limit = leverLimit;
            if (Math.Abs(decision.ExportPowerLimit - limit) > 0.5)
                overrides.Add($"export_power_limit {F(decision.ExportPowerLimit)} -> {limit} (computed)");
            decision = decision with { ExportPowerLimit = limit };
        }

        string paceText = "";
        if (c.PeakSettings.PaceEnabled && !spike && c.SurplusKwh is double paceSurplus)
        {
            var pace = PeakPrep.PaceLimit(c.LocalNow, c.PeakSettings, paceSurplus, c.HomeLoadWatts, ExportPricePlanner.MinExportWatts);
            if (pace is not null)
            {
                paceText = pace.Text;
                if (pace.LimitWatts < decision.ExportPowerLimit)
                {
                    overrides.Add($"export_power_limit {F(decision.ExportPowerLimit)} -> {pace.LimitWatts} (peak pace: {pace.Text})");
                    decision = decision with { ExportPowerLimit = pace.LimitWatts };
                }
            }
        }

        if (hold && Is(decision.Mode, "DISCHARGE"))
        {
            decision = decision with { Mode = "SELF CONSUME" };
            overrides.Add("mode DISCHARGE -> SELF CONSUME (look-ahead says HOLD for a better later window)");
        }

        // Clamp (C1)
        double safeExportPrice = Math.Round(Math.Clamp(decision.ExportPrice, c.MinExportPrice, c.MaxExportPrice), 3);
        double safeExportStopSoc = Math.Round(Math.Clamp(decision.ExportStopSoc, c.MinExportSoc, c.MaxExportSoc), 0);
        double safeExportLimit = Math.Round(Math.Clamp(decision.ExportPowerLimit, 1000, Math.Max(1000, c.MaxExportWatts)), 0);
        double safeImportPrice = Math.Round(Math.Clamp(decision.ImportPrice, c.MinImportPrice, c.MaxImportPrice), 2);
        double safeImportStopSoc = Math.Round(Math.Clamp(decision.ImportStopSoc, c.MinImportSoc, c.MaxImportSoc), 0);
        double safeImportLimit = Math.Round(Math.Clamp(decision.ImportPowerLimit, 1000, c.MaxPowerWatts), 0);

        void NoteLimit(string name, double before, double after, double tolerance)
        {
            if (Math.Abs(before - after) > tolerance) overrides.Add($"{name} {F(before)} -> {F(after)} (limit)");
        }
        NoteLimit("export_price", decision.ExportPrice, safeExportPrice, 0.0005);
        NoteLimit("export_stop_soc", decision.ExportStopSoc, safeExportStopSoc, 0.5);
        NoteLimit("export_power_limit", decision.ExportPowerLimit, safeExportLimit, 0.5);
        NoteLimit("import_price", decision.ImportPrice, safeImportPrice, 0.005);
        NoteLimit("import_stop_soc", decision.ImportStopSoc, safeImportStopSoc, 0.5);
        NoteLimit("import_power_limit", decision.ImportPowerLimit, safeImportLimit, 0.5);

        // Grid buy: the system sets the import values, whatever the model said.
        var plan = c.GridBuy;
        if (plan.Buy && (!spike || c.ForceBuying))
        {
            double buyPrice = Math.Min(plan.Price, c.MaxImportPrice);
            bool buyOk = true;
            var (outcome, exportPrice) = PriceGuard.ForBuy(buyPrice, safeExportPrice, c.MaxExportPrice);
            if (outcome == PriceGuard.BuyOutcome.Lifted)
            {
                overrides.Add($"export_price {F(safeExportPrice)} -> {F(exportPrice)} (kept $0.05 above the grid buy price while buying)");
                safeExportPrice = exportPrice;
            }
            else if (outcome == PriceGuard.BuyOutcome.Cancelled)
            {
                buyOk = false;
                overrides.Add($"grid buy cancelled: the buy price ${F(buyPrice)} cannot stay $0.05 below the highest allowed export price ${F(c.MaxExportPrice)}");
            }

            if (buyOk)
            {
                double buyLimit = Math.Round(Math.Clamp(c.GridBuyPowerWatts, 1000, c.MaxPowerWatts), 0);
                decision = decision with { Mode = "CHARGE" };
                safeImportPrice = Math.Round(buyPrice, 2);
                safeImportStopSoc = Math.Round(Math.Clamp(plan.TargetSocPercent, c.MinImportSoc, c.MaxImportSoc), 0);
                safeImportLimit = Math.Max(safeImportLimit, buyLimit);
                overrides.Add($"grid buy: {plan.Reason} (import_price {F(safeImportPrice)}, import_stop_soc {F(safeImportStopSoc)}, import_power_limit {F(safeImportLimit)})");
            }
        }

        // Import policy (F9, G5)
        if (Is(decision.Mode, "CHARGE") && SnapshotSource.ParseInvariant(c.CurrentImportState) is double importNow && importNow > safeImportPrice)
        {
            decision = decision with { Mode = "SELF CONSUME" };
            overrides.Add($"mode CHARGE -> SELF CONSUME (import price now ${F(importNow)} is above the import threshold ${F(safeImportPrice)}, so no grid charging would start)");
            safeImportStopSoc = Math.Round(Math.Clamp(c.SocNow, c.MinImportSoc, c.MaxImportSoc), 0);
        }

        if (!Is(decision.Mode, "CHARGE"))
        {
            double idleStop = Math.Round(Math.Clamp(c.SocNow, c.MinImportSoc, c.MaxImportSoc), 0);
            if (Math.Abs(idleStop - safeImportStopSoc) > 0.5)
                overrides.Add($"import_stop_soc {F(safeImportStopSoc)} -> {F(idleStop)} (mode is not CHARGE, so no grid charging)");
            safeImportStopSoc = idleStop;
        }

        if (Is(decision.Mode, "CHARGE") && c.ImportMinStopSoc is double minStop && safeImportStopSoc < minStop)
        {
            double requested = safeImportStopSoc;
            safeImportStopSoc = Math.Round(Math.Min(c.MaxImportSoc, minStop), 0);
            overrides.Add($"import_stop_soc {F(requested)} -> {F(safeImportStopSoc)} (charging starts only below the stop SOC minus {F(c.ImportSocHysteresis)}%)");
        }

        // Price guard (E10, 0.10 margin)
        if (PriceGuard.LowerImport(safeImportPrice, safeExportPrice) is double lowered)
        {
            overrides.Add($"import_price {F(safeImportPrice)} -> {F(lowered)} (must stay $0.05 below export_price)");
            safeImportPrice = lowered;
        }

        // Hot water (H3)
        string? option = c.HotWaterOption, action = null;
        if (c.HotWaterFullOk && option != "Full")
        {
            overrides.Add($"hot_water {option ?? "unset"} -> Full ({c.HotWaterDetail})");
            option = "Full"; action = "Full";
        }
        else if (!c.HotWaterFullOk && option == "Full")
        {
            overrides.Add($"hot_water Full -> Minimal ({c.HotWaterDetail})");
            option = "Minimal"; action = "Minimal";
        }

        return new ComposedDecision(decision, safeExportPrice, safeExportStopSoc, safeExportLimit, safeImportPrice, safeImportStopSoc, safeImportLimit,
            option, action, overrides, spikeApplied, leverApplied, leverResult, codeStopSoc, hold, paceText, disabled);
    }
}
