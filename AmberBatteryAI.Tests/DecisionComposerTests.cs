using AmberBatteryAI.Models;
using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class SpikePolicyTests
{
    [Fact] public void OneSharedThreshold()
    {
        Assert.Equal(1.00, SpikePolicy.ExtremeSpikeDollars);
        Assert.Equal(SpikePolicy.ExtremeSpikeDollars, ExportPricePlanner.ExtremeSpikeDollars);
        Assert.Equal(SpikePolicy.ExtremeSpikeDollars, PriceWatchRules.SpikeDollars);
    }

    [Fact] public void IsSpikeIsStrictlyAbove()
    {
        Assert.False(SpikePolicy.IsSpike(1.00));
        Assert.True(SpikePolicy.IsSpike(1.001));
        Assert.False(SpikePolicy.IsSpike(null));
        Assert.False(SpikePolicy.IsSpike(-5));
    }

    [Fact] public void OverrideCapsPriceAtLiveAndSellsToHardFloorPlus2()
    {
        var (p, stop) = SpikePolicy.Override(2.5, 3.0, 20);
        Assert.Equal(2.5, p);
        Assert.Equal(SocPlanner.EffectiveHardFloorPercent(20) + 2, stop);
        Assert.Equal(1.2, SpikePolicy.Override(2.5, 1.2, 20).ExportPrice);
        Assert.Equal(2.5, SpikePolicy.Override(2.5, null, 20).ExportPrice);
    }
}

public class PriceGuardTests
{
    [Fact] public void MarginsAreSeparateAndDocumented()
    {
        Assert.Equal(0.055, PriceGuard.BuyLiftMarginDollars);
        Assert.Equal(0.10, PriceGuard.ImportDropMarginDollars);
        Assert.Equal(0.05, PriceGuard.MinGapDollars);
    }

    [Fact] public void ForBuy_FineWhenGapIsEnough()
    {
        var (o, e) = PriceGuard.ForBuy(0.10, 0.20, 5);
        Assert.Equal(PriceGuard.BuyOutcome.Fine, o);
        Assert.Equal(0.20, e);
    }

    [Fact] public void ForBuy_LiftsExportByPoint055()
    {
        var (o, e) = PriceGuard.ForBuy(0.10, 0.12, 5);
        Assert.Equal(PriceGuard.BuyOutcome.Lifted, o);
        Assert.Equal(0.155, e);
    }

    [Fact] public void ForBuy_CancelsWhenAboveMaxExport()
    {
        Assert.Equal(PriceGuard.BuyOutcome.Cancelled, PriceGuard.ForBuy(0.10, 0.12, 0.15).Outcome);
        Assert.Equal(PriceGuard.BuyOutcome.Lifted, PriceGuard.ForBuy(0.10, 0.12, 0.155).Outcome);
    }

    [Fact] public void LowerImport_UsesPoint10AndBoundary()
    {
        Assert.Equal(0.10, PriceGuard.LowerImport(0.18, 0.20));
        Assert.Null(PriceGuard.LowerImport(0.15, 0.20));
        Assert.Equal(0.9, PriceGuard.LowerImport(5, 1.0));
    }

    [Fact] public void TwoMarginsGiveDifferentResultsForTheSameGap()
    {
        // buy 0.19 vs export 0.20: lifting makes export 0.245; the final guard would drop import to 0.10 instead.
        Assert.Equal(0.245, PriceGuard.ForBuy(0.19, 0.20, 5).ExportPrice);
        Assert.Equal(0.10, PriceGuard.LowerImport(0.19, 0.20));
    }
}

public class DecisionComposerTests
{
    private static OptimizerDecision Ai(string mode = "SELF CONSUME", double exp = 0.30, double stop = 50, double lim = 5000, double imp = 0.05, double impStop = 80, string? hw = "Minimal") =>
        new(mode, exp, stop, lim, imp, impStop, 5000, hw, "because", null);

    private static LeverEnvelope Env(bool hold = false) => new(0.25, 0.20, 0.20, hold, 0.30, 0.28, 0.35, 0.02, 2000, 5000);

    private static ComposeInput Input(OptimizerDecision? ai = null, AiAuthority auth = AiAuthority.On, double? live = 0.25, bool floor = true, double? suggested = 0.22,
        AiLevers? levers = null, LeverEnvelope? env = null, GridBuyPlan? grid = null, bool hold = false, string? importState = "0.30", double soc = 60, bool hwOk = false, string? hw = "Minimal") => new()
    {
        Ai = ai ?? Ai(), Levers = levers, Authority = auth, Envelope = env, LiveFeedIn = live, FloorParsed = floor, SuggestedExportPrice = suggested,
        SuggestedExportLimit = 3000, SurplusKwh = 5, SocNow = soc, ConservePercent = 20, StopMarginPoints = 2, CodeStopSoc = 40, PlannedExportStopSoc = 40,
        ExportSocHysteresis = 5, ImportSocHysteresis = 5, LookAheadHold = hold,
        PeakSettings = new PeakPrep.Settings(false, 16, 20, true, 11, 3, false, 0.05, 0.01), LocalNow = new DateTime(2025, 1, 15, 12, 0, 0), HomeLoadWatts = 800,
        GridBuy = grid ?? GridBuyPlan.No("no"), ForceBuying = false, GridBuyPowerWatts = 5000, CurrentImportState = importState, ImportMinStopSoc = 55,
        HotWaterOption = hw, HotWaterFullOk = hwOk, HotWaterDetail = "detail",
        MinExportPrice = 0.08, MaxExportPrice = 5, MinExportSoc = 20, MaxExportSoc = 95, MaxExportWatts = 5000,
        MinImportPrice = -1, MaxImportPrice = 0.25, MinImportSoc = 30, MaxImportSoc = 100, MaxPowerWatts = 10000
    };

    [Fact] public void Spike_OverridesPriceAndStop_AndSkipsLevers()
    {
        var r = DecisionComposer.Compose(Input(live: 2.0, env: Env(), levers: new AiLevers { Strategy = "HOLD" }));
        Assert.True(r.SpikeApplied);
        Assert.False(r.LeverApplied);
        Assert.Null(r.LeverResult);
        Assert.Equal(0.22, r.SafeExportPrice);
        Assert.Equal(SocPlanner.EffectiveHardFloorPercent(20) + 2, r.SafeExportStopSoc);
        Assert.Contains(r.Overrides, o => o.StartsWith("Feed-in spike"));
    }

    [Fact] public void Spike_BlocksGridBuyUnlessForced()
    {
        var buy = new GridBuyPlan(true, 0.05, 90, 1, "cheap");
        Assert.DoesNotContain(DecisionComposer.Compose(Input(live: 2.0, grid: buy)).Overrides, o => o.StartsWith("grid buy"));
        var forced = DecisionComposer.Compose(Input(live: 2.0, grid: buy) with { ForceBuying = true });
        Assert.Contains(forced.Overrides, o => o.StartsWith("grid buy"));
    }

    [Fact] public void SpikeAtExactlyOneDollarIsNotASpike()
        => Assert.False(DecisionComposer.Compose(Input(live: 1.0)).SpikeApplied);

    [Fact] public void NoFloor_DisablesExport()
    {
        var r = DecisionComposer.Compose(Input(floor: false));
        Assert.True(r.ExportDisabled);
        Assert.Equal(5, r.SafeExportPrice);
    }

    [Fact] public void Authority_Off_DoesNotEvaluateLevers()
    {
        var r = DecisionComposer.Compose(Input(auth: AiAuthority.Off, env: Env(), levers: new AiLevers { Strategy = "HOLD" }));
        Assert.Null(r.LeverResult);
        Assert.False(r.LeverApplied);
        Assert.Equal(0.22, r.SafeExportPrice);
    }

    [Fact] public void Authority_Shadow_EvaluatesButDoesNotApply()
    {
        var r = DecisionComposer.Compose(Input(auth: AiAuthority.Shadow, env: Env(), levers: new AiLevers { Strategy = "HOLD" }));
        Assert.NotNull(r.LeverResult);
        Assert.False(r.LeverApplied);
        Assert.Equal(0.22, r.SafeExportPrice);
        Assert.False(r.LookAheadHold);
    }

    [Fact] public void Authority_On_AppliesLevers()
    {
        var r = DecisionComposer.Compose(Input(auth: AiAuthority.On, env: Env(), levers: new AiLevers { Strategy = "HOLD", ForecastTrust = 1.0 }));
        Assert.NotNull(r.LeverResult);
        Assert.True(r.LeverApplied);
        Assert.Equal(r.LeverResult!.Hold, r.LookAheadHold);
        Assert.Equal(r.LeverResult.ExportPrice, r.SafeExportPrice);
    }

    [Fact] public void Authority_WithoutEnvelope_SkipsLevers()
        => Assert.Null(DecisionComposer.Compose(Input(auth: AiAuthority.On, env: null)).LeverResult);

    [Fact] public void Hold_TurnsDischargeIntoSelfConsume()
    {
        var r = DecisionComposer.Compose(Input(ai: Ai(mode: "DISCHARGE"), hold: true));
        Assert.Equal("SELF CONSUME", r.Decision.Mode);
        Assert.Contains(r.Overrides, o => o.StartsWith("mode DISCHARGE"));
    }

    [Fact] public void Order_PowerLimitBeforeClamp_ModeBeforeGridBuy_GridBuyBeforeGuard_GuardBeforeHotWater()
    {
        var buy = new GridBuyPlan(true, 0.05, 90, 1, "cheap");
        var r = DecisionComposer.Compose(Input(ai: Ai(mode: "DISCHARGE", lim: 500, exp: 0.30), hold: true, grid: buy, importState: "0.04", hwOk: true));
        int Idx(string prefix) => r.Overrides.FindIndex(o => o.StartsWith(prefix));
        Assert.True(Idx("export_price") >= 0);
        Assert.True(Idx("export_power_limit") < Idx("mode DISCHARGE"));
        Assert.True(Idx("mode DISCHARGE") < Idx("grid buy"));
        Assert.True(Idx("grid buy") < Idx("hot_water"));
        Assert.Equal("CHARGE", r.Decision.Mode);
        Assert.Equal("Full", r.HotWaterOption);
    }

    [Fact] public void GridBuy_LiftsExportWith055_ThenImportGuardNotNeeded()
    {
        var buy = new GridBuyPlan(true, 0.20, 90, 1, "cheap");
        var r = DecisionComposer.Compose(Input(ai: Ai(exp: 0.22), suggested: 0.22, importState: "0.10", grid: buy));
        Assert.Equal(0.255, r.SafeExportPrice);
        Assert.Equal(0.20, r.SafeImportPrice);
        Assert.Contains(r.Overrides, o => o.Contains("kept $0.05 above"));
    }

    [Fact] public void GridBuy_CancelledWhenMaxExportTooLow()
    {
        var buy = new GridBuyPlan(true, 0.20, 90, 1, "cheap");
        var r = DecisionComposer.Compose(Input(suggested: 0.22, grid: buy) with { MaxExportPrice = 0.22 });
        Assert.Contains(r.Overrides, o => o.StartsWith("grid buy cancelled"));
        Assert.NotEqual("CHARGE", r.Decision.Mode);
    }

    [Fact] public void FinalGuard_LowersImportWith10Margin()
    {
        var r = DecisionComposer.Compose(Input(ai: Ai(imp: 0.25), suggested: 0.28));
        Assert.Equal(0.18, r.SafeImportPrice);
        Assert.Contains(r.Overrides, o => o.Contains("must stay $0.05 below export_price"));
    }

    [Fact] public void ImportPolicy_ChargeAboveThresholdBecomesSelfConsume()
    {
        var r = DecisionComposer.Compose(Input(ai: Ai(mode: "CHARGE", imp: 0.05), importState: "0.30"));
        Assert.Equal("SELF CONSUME", r.Decision.Mode);
        Assert.Equal(60, r.SafeImportStopSoc);
    }

    [Fact] public void ImportPolicy_ChargeStopRaisedToMinStop()
    {
        var r = DecisionComposer.Compose(Input(ai: Ai(mode: "CHARGE", imp: 0.05, impStop: 40), importState: "0.01"));
        Assert.Equal(55, r.SafeImportStopSoc);
    }

    [Fact] public void HotWater_FullWhenOk_MinimalWhenNotOk()
    {
        var on = DecisionComposer.Compose(Input(hwOk: true, hw: "Off"));
        Assert.Equal("Full", on.HotWaterOption);
        Assert.Equal("Full", on.HotWaterAction);
        var off = DecisionComposer.Compose(Input(hwOk: false, hw: "Full"));
        Assert.Equal("Minimal", off.HotWaterOption);
        var same = DecisionComposer.Compose(Input(hwOk: true, hw: "Full"));
        Assert.Null(same.HotWaterAction);
    }

    [Fact] public void Clamp_AppliesLimitsAndNotesThem()
    {
        var r = DecisionComposer.Compose(Input(ai: Ai(imp: 5.0, impStop: 10), suggested: 0.22));
        Assert.True(r.SafeImportPrice <= 0.25);
        Assert.Contains(r.Overrides, o => o.StartsWith("import_price") && o.EndsWith("(limit)"));
    }

    [Fact] public void Deterministic()
    {
        var a = DecisionComposer.Compose(Input(env: Env()));
        var b = DecisionComposer.Compose(Input(env: Env()));
        Assert.Equal(a.Overrides, b.Overrides);
        Assert.Equal(a.Decision, b.Decision);
    }
}
