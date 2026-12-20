namespace AmberBatteryAI.Services;

/// <summary>
/// E6: the one extreme-spike threshold. A feed-in price above it is sold into flat out and the floor is not applied.
/// ExportPricePlanner and PriceWatchRules both read this constant (it used to be written twice).
/// </summary>
public static class SpikePolicy
{
    public const double ExtremeSpikeDollars = 1.00;

    /// <summary>Strictly above the threshold, as both callers always compared.</summary>
    public static bool IsSpike(double? feedInPrice) => feedInPrice is double p && p > ExtremeSpikeDollars;

    /// <summary>The export price and stop SOC while spiking: sell down to the hard floor + 2; the price stays at or below live so the export starts.</summary>
    public static (double ExportPrice, double StopSoc) Override(double liveFeedIn, double? suggestedPrice, double conservePercent) =>
        (Math.Round(suggestedPrice is double s ? Math.Min(s, liveFeedIn) : liveFeedIn, 3), SocPlanner.EffectiveHardFloorPercent(conservePercent) + 2);
}

/// <summary>
/// E10: the invariant that the HA automations never import and export at once: import price at least $0.05 below the export price.
/// Two margins exist today and both are kept until they are intentionally unified:
///  - 0.055: when GRID BUYING, the export price is raised to buy + 0.055 (or the buy is cancelled when that exceeds the highest allowed export price);
///  - 0.10: the final guard, when import is still within $0.05 of export, import is lowered to export - 0.10.
/// </summary>
public static class PriceGuard
{
    public const double MinGapDollars = 0.05;
    public const double BuyLiftMarginDollars = 0.055;
    public const double ImportDropMarginDollars = 0.10;

    public enum BuyOutcome { Fine, Lifted, Cancelled }

    /// <summary>Grid-buy step: is the buy price too close to the export price, and what export price fixes it?</summary>
    public static (BuyOutcome Outcome, double ExportPrice) ForBuy(double buyPrice, double exportPrice, double maxExportPrice)
    {
        if (buyPrice <= exportPrice - MinGapDollars) return (BuyOutcome.Fine, exportPrice);
        double needed = Math.Round(buyPrice + BuyLiftMarginDollars, 3);
        return needed <= maxExportPrice ? (BuyOutcome.Lifted, needed) : (BuyOutcome.Cancelled, exportPrice);
    }

    /// <summary>Final guard: null when the import price is already far enough below the export price.</summary>
    public static double? LowerImport(double importPrice, double exportPrice) =>
        importPrice >= exportPrice - MinGapDollars ? Math.Round(exportPrice - ImportDropMarginDollars, 2) : null;
}
