using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

public class PromptRendererTests
{
    private static PromptModel Model(string? custom = null, AiAuthority auth = AiAuthority.Off, string? midday = null, string peak = "", string ctx = "", GridBuyPrompt? grid = null) => new()
    {
        CustomPrompt = custom, ForecastHours = 12, Now = new DateTimeOffset(2025, 1, 15, 17, 30, 0, TimeSpan.FromHours(11)), Soc = "55", KwhBudgetSummary = "budget",
        BatteryPower = "bp", HomePower = "hp", GridStatus = "On grid", GeneralSummary = "gen", FeedInSummary = "fi", WeatherSummary = "wx", SolarSummary = "sol", HotWaterTemp = "55 C",
        FloorKwh = "10", SurplusKwh = "2", BestWindow = "win", SuggestedExportPrice = "0.300", SuggestedExportPowerLimit = "3000", HotWaterFull = "NO", ExportStartSoc = "45",
        ImportMinStopSoc = "35", ExportPriceHysteresis = "0.02", EffectiveSellFloor = "0.280", ConserveSoc = "30", MiddayText = midday, PeakText = peak, Authority = auth, AiContext = ctx, GridBuy = grid
    };

    [Fact] public void Custom_ReplacesEveryPlaceholder()
    {
        string text = string.Join("|", PromptRenderer.Placeholders(Model()).Select(p => p.Key));
        string r = PromptRenderer.Render(Model(text));
        Assert.DoesNotContain("{{", r.Split("OUTPUT:")[0]);
        Assert.Contains("2025-01-15 17:30 +11:00", r);
        Assert.Contains("12|2025", r);
    }

    [Fact] public void Placeholders_HaveUniqueKeys()
        => Assert.Equal(24, PromptRenderer.Placeholders(Model()).Select(p => p.Key).Distinct().Count());

    [Fact] public void Custom_PeakAndMiddayPlaceholdersFallBackToNotApplicable()
    {
        string r = PromptRenderer.Render(Model("{{peakPrepStatus}} / {{middayExportStatus}}"));
        Assert.StartsWith("not applicable (peak prep is off) / not applicable (no midday export penalty)", r);
        string on = PromptRenderer.Render(Model("{{peakPrepStatus}} / {{middayExportStatus}}", peak: "P", midday: "M"));
        Assert.StartsWith("P / M", on);
    }

    [Fact] public void Custom_DoesNotGetTheDefaultOnlyAppendedLines()
    {
        string r = PromptRenderer.Render(Model("hello", peak: "P", midday: "M"));
        Assert.DoesNotContain("- peak_prep_status =", r);
        Assert.DoesNotContain("- midday_export_status =", r);
    }

    [Fact] public void Default_AppendsMiddayThenPeak()
    {
        string r = PromptRenderer.Render(Model(midday: "M", peak: "P"));
        Assert.True(r.IndexOf("- midday_export_status = M") < r.IndexOf("- peak_prep_status = P"));
        Assert.Contains("You are a quantitative wholesale", r);
        Assert.Contains("- Current Local Time: 2025-01-15 17:30 +11:00", r);
    }

    [Fact] public void BlankCustomPromptUsesDefault()
        => Assert.Contains("You are a quantitative wholesale", PromptRenderer.Render(Model("   ")));

    [Fact] public void Authority_Off_HasNoLeversOrContext()
    {
        string r = PromptRenderer.Render(Model(auth: AiAuthority.Off, ctx: "CTX"));
        Assert.EndsWith(PromptRenderer.OutputInstructions, r);
        Assert.DoesNotContain("LEVERS:", r);
    }

    [Fact] public void Authority_ShadowAndOn_AddContextThenOutputThenLevers()
    {
        foreach (var a in new[] { AiAuthority.Shadow, AiAuthority.On })
        {
            string r = PromptRenderer.Render(Model(auth: a, ctx: "CTX"));
            Assert.True(r.IndexOf("CTX") < r.IndexOf("OUTPUT:"));
            Assert.True(r.IndexOf("OUTPUT:") < r.IndexOf("LEVERS:"));
            Assert.EndsWith(PromptRenderer.LeverInstructions, r);
        }
        Assert.DoesNotContain("CTX", PromptRenderer.Render(Model(auth: AiAuthority.On, ctx: "")));
    }

    [Fact] public void GridBuy_ParagraphIsLast()
    {
        string buy = PromptRenderer.Render(Model(grid: new GridBuyPrompt(0.1, 0.15, true, "cheap")));
        Assert.EndsWith("cheap price $0.1, stretch price $0.15. Now: BUY - cheap.", buy);
        string no = PromptRenderer.Render(Model(auth: AiAuthority.On, grid: new GridBuyPrompt(0, 0.15, false, "dear")));
        Assert.EndsWith("Now: no buying - dear.", no);
        Assert.DoesNotContain("GRID BUYING", PromptRenderer.Render(Model()));
    }

    [Fact] public void HomeLoadText_AddsCarChargingAndStatus_T4()
    {
        var car = new EvStatus(45, 80, EvPriority.MustCharge, "Must Charge", 81, true);
        Assert.StartsWith("800 W (includes car charging 3.7 kW) (car SOC 45%", PromptRenderer.HomeLoadText("800 W", 3700, car));
        Assert.Equal("800 W", PromptRenderer.HomeLoadText("800 W", 200, new EvStatus(null, null, EvPriority.NiceToHave, "x", 81)));
        Assert.Equal("800 W (car not plugged in: no car need counted)", PromptRenderer.HomeLoadText("800 W", null, new EvStatus(null, null, EvPriority.NiceToHave, "x", 81, false)));
    }
}
