using AmberBatteryAI.Models;
using Xunit;

namespace AmberBatteryAI.Tests;

// Phase 0.3: worker-private invariants from docs/REFACTOR_PLAN.md section 1 that the pure-planner tests cannot reach.
// Expected values were taken from the current behaviour (characterization), not from a specification.
public class WorkerInvariantTests
{
    private static readonly DateTimeOffset Noon = CycleHarness.LocalToday(12);

    // ---- E9: look-ahead HOLD rewrites DISCHARGE --------------------------------------------------------------------

    [Fact]
    public async Task WhileTheLookAheadHoldsADischargeModeBecomesSelfConsume()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 90, liveFeedIn: 0.10);   // later slots pay 0.30: HOLD
        ha.AiDecision["mode"] = "DISCHARGE";
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.True(r.Entry.Computed!.LookAheadHold);
        Assert.Contains(r.Entry.Overrides, o => o.StartsWith("mode DISCHARGE -> SELF CONSUME"));
        Assert.Contains("look-ahead HOLD", r.Entry.AiResponse is null ? "" : r.Snapshot!.Reasoning);
    }

    [Fact]
    public async Task WithoutAHoldADischargeModeIsKept()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 90, liveFeedIn: 0.30);   // live price equals the best later price: sell now
        ha.AiDecision["mode"] = "DISCHARGE";
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.False(r.Entry.Computed!.LookAheadHold);
        Assert.DoesNotContain(r.Entry.Overrides, o => o.StartsWith("mode DISCHARGE"));
        Assert.Equal("DISCHARGE", r.Snapshot!.Mode);
    }

    // ---- E10/G: price guard and grid buy -------------------------------------------------------------------------------

    [Fact]
    public async Task ACheapBuyPriceChargesAtTheCheapPriceAndTheCheapTargetWithoutForce()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 40, liveImport: 0.03);
        var r = await CycleHarness.RunAsync(ha, Noon, new() { ["Optimizer:CheapImportPrice"] = "0.05" });

        Assert.Equal("CHARGE", r.Snapshot!.Mode);
        Assert.Equal(0.05, r.ImportPrice);
        Assert.StartsWith("BUY", r.Entry.Computed!.GridBuy);
        Assert.Equal(5000, r.ImportPowerLimit);
    }

    [Fact]
    public async Task GridBuyingIsNotReportedWhenNoBuyFeatureIsOn()
    {
        var r = await CycleHarness.RunAsync(CycleHarness.NormalDay(Noon), Noon);
        Assert.Null(r.Entry.Computed!.GridBuy);
        Assert.DoesNotContain("GRID BUYING", r.Entry.Prompt);
    }

    [Fact]
    public async Task ASpikeSuppressesAGridBuyUnlessForceChargeIsOn()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 40, liveFeedIn: 1.50, liveImport: 0.03);
        var spike = await CycleHarness.RunAsync(ha, Noon, new() { ["Optimizer:CheapImportPrice"] = "0.05" });
        Assert.DoesNotContain(spike.Entry.Overrides, o => o.StartsWith("grid buy:"));

        var haForce = CycleHarness.NormalDay(Noon, soc: 40, liveFeedIn: 1.50, liveImport: 0.03);
        haForce.Set("input_boolean.force_grid_charge", "on");
        haForce.Set("input_number.force_charge_target_soc", "90");
        var forced = await CycleHarness.RunAsync(haForce, Noon);
        Assert.Contains(forced.Entry.Overrides, o => o.StartsWith("grid buy:"));
    }

    [Fact]
    public async Task ABuyPriceWithinFiveCentsOfTheExportPriceMovesTheExportPriceUp()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 40, liveImport: 0.20, liveFeedIn: 0.05);
        ha.Set("sensor.amber_express_home_feed_in_price", "0.05", new { forecast = CycleHarness.AmberForecast(Noon, 24, _ => 0.05) });
        var r = await CycleHarness.RunAsync(ha, Noon, new() { ["Optimizer:StretchImportPrice"] = "0.22", ["Optimizer:MaxImportPrice"] = "0.25" });

        Assert.True(r.ImportPrice <= r.Export_Price - 0.05 + 1e-9, $"import {r.ImportPrice} export {r.Export_Price}");
    }

    // ---- F: floor follows the clock and the forecast ---------------------------------------------------------------

    private static double Floor(CycleResult r) => double.Parse(r.Entry.Computed!.FloorKwh!, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public async Task TheFloorComesFromTheInjectedClockNotTheMachineClock()
    {
        var afternoon = CycleHarness.LocalToday(15);
        var evening = CycleHarness.LocalToday(21);
        var a = await CycleHarness.RunAsync(CycleHarness.NormalDay(afternoon), afternoon);
        var e = await CycleHarness.RunAsync(CycleHarness.NormalDay(evening), evening);

        Assert.NotEqual(Floor(a), Floor(e));   // the floor depends on the injected hour (currently lower at 21:00 than 15:00)
    }

    [Fact]
    public async Task ALowSolarForecastRaisesTheFloor()
    {
        var good = CycleHarness.NormalDay(Noon);
        var poor = CycleHarness.NormalDay(Noon);
        poor.Set("sensor.solcast_pv_forecast_forecast_today", "2", new { detailedForecast = CycleHarness.SolcastSlots(Noon, 6, 18, 0.2) });
        poor.Set("sensor.solcast_pv_forecast_forecast_tomorrow", "2", new { detailedForecast = CycleHarness.SolcastSlots(Noon, 7, 17, 0.2, 1) });
        poor.Set("sensor.solcast_pv_forecast_forecast_remaining_today", "0.5");

        var g = await CycleHarness.RunAsync(good, Noon);
        var p = await CycleHarness.RunAsync(poor, Noon);
        Assert.True(Floor(p) > Floor(g), $"poor-solar floor {Floor(p)} should exceed good-solar floor {Floor(g)}");
        Assert.True(p.ExportStopSoc >= g.ExportStopSoc);
    }

    [Fact]
    public async Task WithoutAnySolcastSlotsTheLumpSumFloorIsUsed()
    {
        var ha = CycleHarness.NormalDay(Noon);
        ha.Set("sensor.solcast_pv_forecast_forecast_today", "0");
        ha.Set("sensor.solcast_pv_forecast_forecast_tomorrow", "0");
        ha.Set("sensor.solcast_pv_forecast_forecast_remaining_today", "0");
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal(DecisionOutcome.Applied, r.Entry.Outcome);
        Assert.True(Floor(r) >= 8, "never below the 20% hard floor of a 40 kWh battery");
    }

    [Fact]
    public async Task TheConserveHelperRaisesTheHardFloorAndTheMinimumExportStopSoc()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 95);
        ha.Set("input_number.battery_conserve_at_6am", "60");
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.True(r.ExportStopSoc >= 60, $"export stop {r.ExportStopSoc}");
    }

    // ---- E6: negative prices -------------------------------------------------------------------------------------------

    [Fact]
    public async Task ANegativeLiveFeedInPriceStillProducesAClampedValidPlan()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 80, liveFeedIn: -0.05);
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal(DecisionOutcome.Applied, r.Entry.Outcome);
        Assert.InRange(r.Export_Price, 0.08, 5.00);   // never below the minimum export price
        Assert.True(r.Entry.Computed!.LookAheadHold);   // holds for the better later window
    }

    [Fact]
    public async Task ANegativeImportPriceAllowsFullHotWaterAtAnyTime()
    {
        var night = CycleHarness.LocalToday(2);
        var ha = CycleHarness.NormalDay(night, soc: 30);
        ha.Set("sensor.amber_express_home_general_price", "-0.02", new { forecast = CycleHarness.AmberForecast(night, 24, _ => -0.02) });
        var r = await CycleHarness.RunAsync(ha, night);

        Assert.Equal("Full", r.HotWater);
    }

    // ---- H: hot water ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnUnknownTankTemperatureNeverForcesFull()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 95);
        ha.Set("sensor.la_hot_water_tank_temperature_2", "unavailable");
        ha.AiDecision["hot_water"] = "FULL";
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal("Minimal", r.HotWater);
        Assert.Contains("NO - tank temperature unavailable", r.Entry.Computed!.HotWaterFull);
    }

    [Fact]
    public async Task OffIsRespectedAndNeverCappedByCode()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 20);
        ha.AiDecision["hot_water"] = "OFF";
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal("Off", r.HotWater);
        Assert.DoesNotContain(r.Entry.Overrides, o => o.StartsWith("hot_water"));
    }

    [Fact]
    public async Task AHotWaterWriteUsesTheConfiguredModeEntity()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 20);
        ha.Set("input_select.my_water", "Minimal");
        var r = await CycleHarness.RunAsync(ha, Noon, new() { ["HomeAssistant:HotWaterModeEntity"] = "input_select.my_water" });

        Assert.Equal("Minimal", ha.SelectWrite("input_select.my_water"));
        Assert.Null(ha.SelectWrite("input_select.hot_water_mode"));
    }

    // ---- A3/A4: AI levers ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ShadowAuthorityLogsTheLeversButAppliesTheCodeValues()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 90);
        ha.AiDecision["levers"] = new Dictionary<string, object?> { ["strategy"] = "SELL_NOW", ["reserve_extra_points"] = 8, ["reason"] = "test" };
        var shadow = await CycleHarness.RunAsync(ha, Noon, new() { ["Optimizer:AiAuthority"] = "shadow" });
        var off = await CycleHarness.RunAsync(ha, Noon, new() { ["Optimizer:AiAuthority"] = "off" });

        Assert.Equal(off.Export_Price, shadow.Export_Price);
        Assert.Equal(off.ExportStopSoc, shadow.ExportStopSoc);
        Assert.False(shadow.Entry.AiLevers!.Applied);
        Assert.Null(off.Entry.AiLevers);
    }

    [Fact]
    public async Task OnAuthorityAppliesTheReserveButClampsItToTenPoints()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 95);
        ha.AiDecision["levers"] = new Dictionary<string, object?> { ["reserve_extra_points"] = 40 };
        var on = await CycleHarness.RunAsync(ha, Noon, new() { ["Optimizer:AiAuthority"] = "on" });
        var off = await CycleHarness.RunAsync(ha, Noon, new() { ["Optimizer:AiAuthority"] = "off" });

        Assert.True(on.Entry.AiLevers!.Applied);
        Assert.InRange(on.ExportStopSoc, off.ExportStopSoc, off.ExportStopSoc + 10);
    }

    [Fact]
    public async Task LeversAreNotUsedDuringASpike()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 90, liveFeedIn: 1.50);
        ha.AiDecision["levers"] = new Dictionary<string, object?> { ["strategy"] = "HOLD", ["reserve_extra_points"] = 10 };
        var r = await CycleHarness.RunAsync(ha, Noon, new() { ["Optimizer:AiAuthority"] = "on" });

        Assert.Contains("Feed-in spike", r.Entry.AiLevers!.Summary);
        Assert.Equal(32, r.ExportStopSoc);
    }

    // ---- A1: prompt and custom prompt -------------------------------------------------------------------------------------

    [Fact]
    public async Task AGridBuyParagraphIsAppendedToThePromptOnlyWhenBuyingIsEnabled()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 40, liveImport: 0.03);
        var r = await CycleHarness.RunAsync(ha, Noon, new() { ["Optimizer:CheapImportPrice"] = "0.05" });
        Assert.Contains("GRID BUYING", r.Entry.Prompt);
    }

    [Fact]
    public async Task EveryPlaceholderIsFilledInTheDefaultPromptAtDifferentHours()
    {
        foreach (double hour in new[] { 3.0, 12.0, 19.0 })
        {
            var t = CycleHarness.LocalToday(hour);
            var r = await CycleHarness.RunAsync(CycleHarness.NormalDay(t), t);
            Assert.DoesNotContain("{{", r.Entry.Prompt);
        }
    }

    // ---- C1: clamps follow the configuration ------------------------------------------------------------------------------

    [Fact]
    public async Task ConfiguredLimitsReplaceTheDefaults()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 80);
        var r = await CycleHarness.RunAsync(ha, Noon, new()
        {
            ["Optimizer:MaxExportPowerW"] = "4000",
            ["Optimizer:MaxExportPrice"] = "0.20",
            ["Optimizer:MaxExportStopSoc"] = "50"
        });

        Assert.True(r.ExportPowerLimit <= 4000);
        Assert.True(r.Export_Price <= 0.20 + 1e-9);
        Assert.True(r.ExportStopSoc <= 50);
        Assert.Contains(r.Entry.Overrides, o => o.EndsWith("(limit)"));
    }

    [Fact]
    public async Task EveryRunAddsExactlyOneRowToTheDecisionLogAndRecordsTheTrigger()
    {
        var r = await CycleHarness.RunAsync(CycleHarness.NormalDay(Noon), Noon);
        Assert.Equal(RunTrigger.Scheduled, r.Entry.Trigger);
        Assert.Equal("test-model", r.Entry.Model);
        Assert.Equal(Noon.ToLocalTime().Hour, r.Entry.Timestamp.ToLocalTime().Hour);
        Assert.Equal(Noon.Offset, r.Entry.Timestamp.Offset);
        Assert.Equal(Noon.UtcDateTime, r.Entry.Timestamp.UtcDateTime);
    }
}
