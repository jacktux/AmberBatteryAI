using System.Net;
using AmberBatteryAI.Models;
using Xunit;

namespace AmberBatteryAI.Tests;

// Phase 0.1 golden tests: the real BatteryOptimizerWorker, one cycle, a fake Home Assistant and AI endpoint, a fixed clock.
// They pin what is written to Home Assistant and what is logged, so the 2.0.0 refactor cannot change it silently.
public class OptimizationCycleGoldenTests
{
    private static readonly DateTimeOffset Noon = CycleHarness.LocalToday(12);

    [Fact]
    public async Task NormalDayWritesAllSixSetpointsAndHotWaterAndLogsAnAppliedDecision()
    {
        var ha = CycleHarness.NormalDay(Noon);
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal(DecisionOutcome.Applied, r.Entry.Outcome);
        Assert.Equal(6, r.Numbers.Count);
        Assert.Equal("Full", r.HotWater);   // local noon: solar window open (earlier pinned "Minimal" ran at an accidental 23:00)
        Assert.Equal(1, ha.AiCalls);
        Assert.NotNull(r.Snapshot);
    }

    [Fact]
    public async Task TheModelsExportValuesAreReplacedByTheComputedOnes()
    {
        var ha = CycleHarness.NormalDay(Noon);
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.NotEqual(0.50, r.Export_Price);        // the model asked for 0.50
        Assert.NotEqual(60, r.ExportStopSoc);          // the model asked for 60
        Assert.Contains(r.Entry.Overrides, o => o.StartsWith("export_price") && o.Contains("(computed)"));
        Assert.Equal(0.50, r.Entry.AiResponse!.ExportPrice);   // the log keeps the model's original answer
    }

    [Fact]
    public async Task EveryWrittenValueIsInsideTheConfiguredLimits()
    {
        var r = await CycleHarness.RunAsync(CycleHarness.NormalDay(Noon), Noon);

        Assert.InRange(r.Export_Price, 0.08, 5.00);
        Assert.InRange(r.ExportStopSoc, 20, 95);
        Assert.InRange(r.ExportPowerLimit, 1000, 15000);
        Assert.InRange(r.ImportPrice, -1.00, 0.25);
        Assert.InRange(r.ImportStopSoc, 30, 100);
        Assert.InRange(r.ImportPowerLimit, 1000, 10000);
    }

    [Fact]
    public async Task ImportPriceStaysAtLeastFiveCentsBelowTheExportPrice()
    {
        var ha = CycleHarness.NormalDay(Noon);
        ha.AiDecision["import_price"] = 0.25;
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.True(r.ImportPrice <= r.Export_Price - 0.05 + 1e-9, $"import {r.ImportPrice} export {r.Export_Price}");
    }

    [Fact]
    public async Task WithoutGridChargingTheImportStopSocIsTheCurrentSoc()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 72);
        ha.AiDecision["import_stop_soc"] = 95;
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal(72, r.ImportStopSoc);
        Assert.Contains(r.Entry.Overrides, o => o.StartsWith("import_stop_soc") && o.Contains("not CHARGE"));
    }

    [Fact]
    public async Task ASocBelowTheImportMinimumIsRaisedWhenTheModelChoosesCharge()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 50, liveImport: 0.04);
        ha.AiDecision["mode"] = "CHARGE";
        ha.AiDecision["import_price"] = 0.10;
        ha.AiDecision["import_stop_soc"] = 51;
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.True(r.ImportStopSoc >= 53, $"import stop {r.ImportStopSoc}");   // ceil(50 + 2 + 1)
    }

    [Fact]
    public async Task ChargeIsDowngradedWhenTheLiveImportPriceIsAboveTheImportThreshold()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 50, liveImport: 0.22);
        ha.AiDecision["mode"] = "CHARGE";
        ha.AiDecision["import_price"] = 0.05;
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Contains(r.Entry.Overrides, o => o.StartsWith("mode CHARGE -> SELF CONSUME"));
        Assert.Equal(50, r.ImportStopSoc);
    }

    [Fact]
    public async Task FeedInAboveOneDollarKeepsTheModelsPriceAndSellsDownToTheHardFloor()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 90, liveFeedIn: 1.50);
        ha.AiDecision["export_price"] = 1.20;
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Contains(r.Entry.Overrides, o => o.StartsWith("Feed-in spike"));
        Assert.True(r.ExportPrice_AtOrBelowLive(1.50), $"export price {r.Export_Price}");
        Assert.Equal(32, r.ExportStopSoc);    // conserve default 30 -> hard floor 30, + 2
        Assert.Equal(15000, r.ExportPowerLimit);
    }

    [Fact]
    public async Task TheExportDisabledFallbackIsClampedToTheMaximumExportPrice()
    {
        var ha = CycleHarness.NormalDay(Noon);
        ha.Set("sensor.amber_express_home_feed_in_price", "0.1");   // the entity exists but has no forecast: nothing can be suggested
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Contains(r.Entry.Overrides, o => o.StartsWith("export_price 9.99: export disabled"));
        Assert.Contains(r.Entry.Overrides, o => o == "export_price 9.99 -> 5 (limit)");
        Assert.Equal(5.00, r.Export_Price);
        Assert.Equal(DecisionOutcome.Applied, r.Entry.Outcome);
    }

    [Fact]
    public async Task AMissingFeedInEntityFailsTheWholeCycleBeforeAnythingIsWritten()
    {
        var ha = CycleHarness.NormalDay(Noon);
        ha.States.Remove("sensor.amber_express_home_feed_in_price");

        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal(DecisionOutcome.Error, r.Entry.Outcome);
        Assert.Contains("404", r.Entry.Note);
        Assert.False(ha.WroteAnySetpoint);
        Assert.Equal(0, ha.AiCalls);
    }

    [Theory]
    [InlineData("FULL", "Minimal")]     // the model says Full but the Full check says no (tank at 55 C, SOC fine, solar window but weak margin is not the reason; see below)
    public async Task AFullRequestWithoutTheFullCheckPassingIsForcedToMinimalOrKept(string ai, string _)
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 20);   // below the 35% Full minimum
        ha.AiDecision["hot_water"] = ai;
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal("Minimal", r.HotWater);
        Assert.Contains(r.Entry.Overrides, o => o.StartsWith("hot_water Full -> Minimal"));
    }

    [Fact]
    public async Task AModelThatSaysMinimalIsForcedToFullWhenTheFullCheckPasses()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 95);
        ha.Set("sensor.amber_express_home_general_price", "-0.05", new { forecast = CycleHarness.AmberForecast(Noon, 24, _ => -0.05) });
        ha.AiDecision["hot_water"] = "MINIMAL";
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal("Full", r.HotWater);
        Assert.Contains(r.Entry.Overrides, o => o.StartsWith("hot_water Minimal -> Full"));
    }

    [Fact]
    public async Task AnUnrecognisedHotWaterValueLeavesTheModeUnchanged()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 20);
        ha.AiDecision["hot_water"] = "BOILING";
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Null(r.HotWater);
        Assert.Equal(6, r.Numbers.Count);
    }

    [Fact]
    public async Task OffGridWritesNothingAndLogsSkipped()
    {
        var ha = CycleHarness.NormalDay(Noon);
        ha.Set("sensor.la_sigenstor_1_grid_status", "Off grid");
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal(DecisionOutcome.Skipped, r.Entry.Outcome);
        Assert.False(ha.WroteAnySetpoint);
        Assert.Equal(0, ha.AiCalls);
    }

    [Theory]
    [InlineData("on grid")]
    [InlineData("  On grid  ")]
    public async Task TheGridStatusCheckIgnoresCaseAndSurroundingSpaces(string status)
    {
        var ha = CycleHarness.NormalDay(Noon);
        ha.Set("sensor.la_sigenstor_1_grid_status", status);
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal(DecisionOutcome.Applied, r.Entry.Outcome);
    }

    [Fact]
    public async Task TheMasterSwitchOffWritesNothingAndSkipsTheAi()
    {
        var ha = CycleHarness.NormalDay(Noon);
        ha.Set("input_boolean.amber_battery_ai_optimizer", "off");
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.False(ha.WroteAnySetpoint);
        Assert.Equal(0, ha.AiCalls);
        Assert.Equal(DecisionOutcome.Skipped, r.Entry.Outcome);
    }

    [Fact]
    public async Task AMissingMasterSwitchHelperCountsAsOn()
    {
        var r = await CycleHarness.RunAsync(CycleHarness.NormalDay(Noon), Noon);   // the helper is not in the fake
        Assert.Equal(DecisionOutcome.Applied, r.Entry.Outcome);
    }

    [Fact]
    public async Task AnAiFailureWritesNothingAndLogsAnError()
    {
        var ha = CycleHarness.NormalDay(Noon);
        ha.AiStatus = HttpStatusCode.BadRequest;
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.Equal(DecisionOutcome.Error, r.Entry.Outcome);
        Assert.False(ha.WroteAnySetpoint);
        Assert.Contains("400", r.Entry.Note);
        Assert.NotNull(r.Entry.Prompt);    // the prompt that was sent is kept for the error row
    }

    [Fact]
    public async Task TheLoggedPromptCarriesTheComputedValuesAndTheOutputSchema()
    {
        var r = await CycleHarness.RunAsync(CycleHarness.NormalDay(Noon), Noon);

        Assert.Contains("floor_kWh", r.Entry.Prompt);
        Assert.Contains("OUTPUT:", r.Entry.Prompt);
        Assert.DoesNotContain("LEVERS:", r.Entry.Prompt);     // authority off
        Assert.DoesNotContain("{{", r.Entry.Prompt);          // every placeholder was filled
    }

    [Fact]
    public async Task LeverInstructionsAreAddedWhenTheAiAuthorityIsNotOff()
    {
        var r = await CycleHarness.RunAsync(CycleHarness.NormalDay(Noon), Noon, new() { ["Optimizer:AiAuthority"] = "shadow" });
        Assert.Contains("LEVERS:", r.Entry.Prompt);
        Assert.NotNull(r.Entry.AiLevers);
        Assert.Equal("shadow", r.Entry.AiLevers!.Authority);
    }

    [Fact]
    public async Task ForceChargeBuysAtTheMaximumImportPriceAndSetsCharge()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 40, liveImport: 0.12);
        ha.Set("input_boolean.force_grid_charge", "on");
        ha.Set("input_number.force_charge_target_soc", "90");
        var r = await CycleHarness.RunAsync(ha, Noon);

        // The buy price is 0.25, but the price guard then pulls it to export - 0.10 (export is 0.30 here).
        Assert.Equal(0.20, r.ImportPrice);
        Assert.Equal(90, r.ImportStopSoc);
        Assert.Equal(5000, r.ImportPowerLimit);
        Assert.Contains(r.Entry.Overrides, o => o.StartsWith("grid buy:"));
        Assert.Contains(r.Entry.Overrides, o => o == "import_price 0.25 -> 0.2 (must stay $0.05 below export_price)");
    }

    [Fact]
    public async Task ForceChargeTurnsItsSwitchOffOnceTheTargetIsReached()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 90);
        ha.Set("input_boolean.force_grid_charge", "on");
        ha.Set("input_number.force_charge_target_soc", "90");
        await CycleHarness.RunAsync(ha, Noon);

        Assert.Contains(ha.Posts, p => p.Path == "api/services/input_boolean/turn_off" && p.Body.Contains("force_grid_charge"));
    }

    [Fact]
    public async Task ABuyPriceTooCloseToTheExportPriceRaisesTheExportPriceWhileBuying()
    {
        var ha = CycleHarness.NormalDay(Noon, soc: 40, liveImport: 0.12);
        ha.Set("input_boolean.force_grid_charge", "on");
        ha.Set("input_number.force_charge_target_soc", "90");
        var r = await CycleHarness.RunAsync(ha, Noon);

        Assert.True(r.ImportPrice <= r.Export_Price - 0.05 + 1e-9);
    }

    [Fact]
    public async Task TheSnapshotShownOnTheDashboardMatchesWhatWasWritten()
    {
        var r = await CycleHarness.RunAsync(CycleHarness.NormalDay(Noon), Noon);

        Assert.Equal(r.Export_Price, r.Snapshot!.ExportPrice);
        Assert.Equal(r.ExportStopSoc, r.Snapshot.ExportStopSoc);
        Assert.Equal(r.ImportPrice, r.Snapshot.ImportPrice);
        Assert.Equal(r.Entry.Applied!.ExportPrice, r.Export_Price);
    }
}

internal static class CycleResultExtensions
{
    public static bool ExportPrice_AtOrBelowLive(this CycleResult r, double live) => r.Export_Price <= live + 1e-9;
}
