using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class DecisionPolicyTests
{
    [Fact] public void ModePolicy_HoldRewritesOnlyDischarge()
    {
        Assert.Equal(("SELF CONSUME", "mode DISCHARGE -> SELF CONSUME (look-ahead says HOLD for a better later window)"), ModePolicy.ApplyHold(" discharge ", true));
        Assert.Equal(("DISCHARGE", null), ModePolicy.ApplyHold("DISCHARGE", false));
        Assert.Equal(("CHARGE", null), ModePolicy.ApplyHold("CHARGE", true));
        Assert.Equal((null, null), ModePolicy.ApplyHold(null, true));
    }

    private static readonly SafetyClamp.Limits L = new(0.08, 5, 20, 95, 5000, -1, 0.25, 30, 100, 10000);

    [Fact] public void SafetyClamp_ClampsRoundsAndNotes()
    {
        var (s, notes) = SafetyClamp.Apply(new SafetyClamp.Values(0.01, 99, 100, 9, 10, 99999), L);
        Assert.Equal(new SafetyClamp.Values(0.08, 95, 1000, 0.25, 30, 10000), s);
        Assert.Equal(6, notes.Count);
        Assert.All(notes, n => Assert.EndsWith("(limit)", n));
    }

    [Fact] public void SafetyClamp_InsideLimitsIsSilent()
    {
        var (s, notes) = SafetyClamp.Apply(new SafetyClamp.Values(0.30, 50, 3000, 0.05, 80, 5000), L);
        Assert.Empty(notes);
        Assert.Equal(0.30, s.ExportPrice);
    }

    [Fact] public void SafetyClamp_ToleranceAvoidsRoundingNoise()
    {
        var (_, notes) = SafetyClamp.Apply(new SafetyClamp.Values(0.3001, 50.3, 3000.4, 0.052, 80.4, 5000.4), L);
        Assert.Empty(notes);
    }

    [Fact] public void SafetyClamp_ExportWattsNeverBelow1000()
        => Assert.Equal(1000, SafetyClamp.Apply(new SafetyClamp.Values(0.3, 50, 100, 0.05, 80, 5000), L with { MaxExportWatts = 200 }).Safe.ExportLimit);

    [Fact] public void ImportPolicy_ChargeAboveThresholdBecomesSelfConsume()
    {
        var r = ImportPolicy.Apply("CHARGE", 0.05, 90, 0.30, 60, 30, 100, 55, 5);
        Assert.Equal("SELF CONSUME", r.Mode);
        Assert.Equal(60, r.ImportStopSoc);
        Assert.Single(r.Notes);
    }

    [Fact] public void ImportPolicy_ChargeBelowThresholdKeepsStop()
    {
        var r = ImportPolicy.Apply("CHARGE", 0.30, 90, 0.10, 60, 30, 100, 55, 5);
        Assert.Equal("CHARGE", r.Mode);
        Assert.Equal(90, r.ImportStopSoc);
        Assert.Empty(r.Notes);
    }

    [Fact] public void ImportPolicy_UnknownImportPriceKeepsCharge()
        => Assert.Equal("CHARGE", ImportPolicy.Apply("CHARGE", 0.05, 90, null, 60, 30, 100, 55, 5).Mode);

    [Fact] public void ImportPolicy_NotChargeIdlesAtSoc_ClampedToLimits()
    {
        Assert.Equal(60, ImportPolicy.Apply("SELF CONSUME", 0.05, 90, 0.30, 60, 30, 100, 55, 5).ImportStopSoc);
        Assert.Equal(30, ImportPolicy.Apply("SELF CONSUME", 0.05, 90, 0.30, 10, 30, 100, 55, 5).ImportStopSoc);
        Assert.Empty(ImportPolicy.Apply("SELF CONSUME", 0.05, 60, 0.30, 60, 30, 100, 55, 5).Notes);
    }

    [Fact] public void ImportPolicy_ChargeStopRaisedToMinStop_G5()
    {
        var r = ImportPolicy.Apply("CHARGE", 0.30, 40, 0.01, 60, 30, 100, 55, 5);
        Assert.Equal(55, r.ImportStopSoc);
        Assert.Contains("charging starts only below", r.Notes[0]);
        Assert.Equal(100, ImportPolicy.Apply("CHARGE", 0.30, 40, 0.01, 60, 30, 100, 120, 5).ImportStopSoc);
        Assert.Equal(55, ImportPolicy.Apply("CHARGE", 0.30, 55, 0.01, 60, 30, 100, 55, 5).ImportStopSoc);
    }

    [Fact] public void HotWaterPolicy_AllBranches()
    {
        Assert.Equal(new HotWaterPolicy.Result("Full", "Full", "hot_water Off -> Full (d)"), HotWaterPolicy.Apply("Off", true, "d"));
        Assert.Equal("hot_water unset -> Full (d)", HotWaterPolicy.Apply(null, true, "d").Note);
        Assert.Equal(new HotWaterPolicy.Result("Minimal", "Minimal", "hot_water Full -> Minimal (d)"), HotWaterPolicy.Apply("Full", false, "d"));
        Assert.Equal(new HotWaterPolicy.Result("Full", null, null), HotWaterPolicy.Apply("Full", true, "d"));
        Assert.Equal(new HotWaterPolicy.Result("Off", null, null), HotWaterPolicy.Apply("Off", false, "d"));
        Assert.Equal(new HotWaterPolicy.Result(null, null, null), HotWaterPolicy.Apply(null, false, "d"));
    }
}

public class DecisionFormatterTests
{
    private static LeverEnvelope Env(bool hold = true) => new(0.25, 0.20, 0.20, hold, 0.30, 0.28, 0.35, 0.02, 2000, 5000);

    [Fact] public void LeverLog_SpikeAndNoData()
    {
        var spike = LeverLogFormatter.Build(AiAuthority.On, null, null, false, true, Env(), 40, 0.3, 50, 3000);
        Assert.Equal("Feed-in spike: levers not used.", spike.Summary);
        Assert.Equal("on", spike.Authority);
        var none = LeverLogFormatter.Build(AiAuthority.Shadow, null, null, false, false, null, 40, 0.3, 50, 3000);
        Assert.Equal("No look-ahead data: levers not used.", none.Summary);
        Assert.Equal("shadow", none.Authority);
        Assert.Equal("no look-ahead data: levers not used", Assert.Single(none.Notes));
    }

    private static LeverResult Result(bool differs, bool hold = false) => new(hold, 0.21, 3, 2000, differs, new List<string>());

    [Fact] public void LeverLog_AppliedDiffers_AndAgrees()
    {
        var asked = new AiLevers { Strategy = "SELL_NOW", Reason = " go " };
        var d = LeverLogFormatter.Build(AiAuthority.On, asked, Result(true), true, false, Env(), 40, 0.3, 50, 3000);
        Assert.StartsWith("AI levers applied: SELL_NOW, export from $0.21 to 43%", d.Summary);
        Assert.EndsWith("Reason: go", d.Summary);
        Assert.True(d.Applied);
        Assert.Equal(43, d.ExportStopSoc);
        Assert.Equal(2000, d.ExportPowerLimit);
        Assert.Equal("HOLD", d.CodeStrategy);
        var agree = LeverLogFormatter.Build(AiAuthority.On, null, Result(false, true), true, false, Env(), 40, 0.3, 50, 3000);
        Assert.StartsWith("AI levers agree with the look-ahead (HOLD).", agree.Summary);
    }

    [Fact] public void LeverLog_ShadowAndKept()
    {
        var sh = LeverLogFormatter.Build(AiAuthority.Shadow, null, Result(true), false, false, Env(), 40, 0.3, 50, 3000);
        Assert.StartsWith("Shadow: AI chose SELL_NOW", sh.Summary);
        Assert.Contains("applied HOLD, $0.3 to 50%", sh.Summary);
        var shAgree = LeverLogFormatter.Build(AiAuthority.Shadow, null, Result(false, true), false, false, Env(), 40, 0.3, 50, 3000);
        Assert.StartsWith("Shadow: AI agrees", shAgree.Summary);
        var kept = LeverLogFormatter.Build(AiAuthority.On, new AiLevers { Strategy = "sell now" }, Result(false, true), true, false, Env(), 40, 0.3, 50, 3000);
        Assert.StartsWith("AI asked for SELL_NOW but the system kept HOLD ($0.2).", kept.Summary);
    }

    [Fact] public void LeverLog_NotesAndLimitFallback()
    {
        var r = new LeverResult(true, 0.2, 0, null, false, new List<string> { "a", "b" });
        var d = LeverLogFormatter.Build(AiAuthority.On, null, r, true, false, Env(), 40, 0.3, 50, 3000);
        Assert.EndsWith(" (a; b)", d.Summary);
        Assert.Equal(3000, d.ExportPowerLimit);
    }

    [Fact] public void AppliedNote_Variants()
    {
        Assert.Equal("why\n\n[System] Applied: CHARGE. Export starts only when feed-in reaches $0.3.", AppliedNote.Append("why  ", "CHARGE", 0.3, 40, 60, "unknown", false));
        Assert.Contains("so the export automation is exporting", AppliedNote.Append("r", "DISCHARGE", 0.3, 40, 60, "0.35", false));
        Assert.Contains("Not exporting: feed-in $0.2 is below the export price $0.3. The battery only", AppliedNote.Append("r", "SELF CONSUME", 0.3, 40, 60, "0.2", false));
        Assert.Contains("(look-ahead HOLD for a better later window)", AppliedNote.Append("r", "SELF CONSUME", 0.3, 40, 60, "0.2", true));
        Assert.Contains("SOC 35% is not above the export start SOC 40%", AppliedNote.Append("r", "SELF CONSUME", 0.3, 40, 35, "0.35", false));
    }

    [Fact] public void AppliedNote_EmptyReasoningIsJustTheNote()
    {
        Assert.EndsWith("Current base: 37.4% SOC.", AppliedNote.Append(null, "X", 0.3, 40, 60, "bad", false, 37.43));
        Assert.StartsWith("Applied: X.", AppliedNote.Append(null, "X", 0.3, 40, 60, "bad", false));
        Assert.StartsWith("Applied: X.", AppliedNote.Append("  ", "X", 0.3, 40, 60, "bad", false));
    }
}
