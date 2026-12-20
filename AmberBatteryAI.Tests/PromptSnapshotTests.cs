using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using AmberBatteryAI.Services;
using Xunit;

namespace AmberBatteryAI.Tests;

/// <summary>
/// 5.1: the rendered prompt is pinned to stored snapshots, taken before PromptRenderer replaced the positional builders.
/// A missing snapshot is written and the test fails once so it can be reviewed. Dates are masked because the harness runs on today's date.
/// </summary>
public class PromptSnapshotTests
{
    private static string Dir([CallerFilePath] string? p = null) => Path.Combine(Path.GetDirectoryName(p)!, "PromptSnapshots");

    private static string Mask(string s) => Regex.Replace(MaskDates(s), @"Current Local Time: .*", "Current Local Time: NOW");

    private static string MaskDates(string s) =>
        Regex.Replace(s.Replace("\r\n", "\n"), @"\d{4}-\d{2}-\d{2}", "DATE");

    private static readonly string AllPlaceholders = string.Join("\n", new[]
    {
        "hours={{forecastHours}}", "now={{DateTimeOffset.Now:yyyy-MM-dd HH:mm zzz}}", "soc={{soc}}", "budget={{kwhBudgetSummary}}", "bat={{batteryPower}}", "home={{homePower}}",
        "grid={{gridStatus}}", "general={{generalSummary}}", "feedin={{feedInSummary}}", "weather={{weatherSummary}}", "solar={{solarSummary}}", "hw={{hotWaterTemp}}",
        "floor={{floorKwh}}", "surplus={{surplusKwh}}", "window={{bestWindow}}", "price={{suggestedExportPrice}}", "limit={{suggestedExportPowerLimit}}", "hwfull={{hotWaterFull}}",
        "start={{exportStartSoc}}", "minstop={{importMinStopSoc}}", "hyst={{exportPriceHysteresis}}", "sellfloor={{effectiveSellFloor}}", "conserve={{conserveSocAt6am}}",
        "unchanged={{conserveSoc}}", "peak={{peakPrepStatus}}", "midday={{middayExportStatus}}", "  trailing spaces and newline   "
    }) + "\n\n";

    private static async Task Check(string name, string authority, Dictionary<string, string?>? extra = null, string? custom = null, Action<FakeHaHandler>? setup = null)
    {
        var now = CycleHarness.LocalToday(12);
        var ha = CycleHarness.NormalDay(now);
        setup?.Invoke(ha);
        var cfg = new Dictionary<string, string?> { ["Optimizer:AiAuthority"] = authority };
        if (extra is not null) foreach (var (k, v) in extra) cfg[k] = v;
        var r = await CycleHarness.RunAsync(ha, now, cfg, custom);
        string actual = Mask(r.Entry.Prompt ?? "");
        Assert.NotEmpty(actual);

        Directory.CreateDirectory(Dir());
        string file = Path.Combine(Dir(), name + ".txt");
        if (!File.Exists(file))
        {
            File.WriteAllText(file, actual, new System.Text.UTF8Encoding(false));
            Assert.Fail("Snapshot created: " + file);
        }
        Assert.Equal(File.ReadAllText(file).Replace("\r\n", "\n"), actual);
    }

    private static void Ev(FakeHaHandler ha)
    {
        var e = EntityMap.From(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        ha.Set(e.EvSocEntity, "45");
        ha.Set(e.EvChargeLimitEntity, "80");
        ha.Set(e.EvPriorityEntity, "Must Charge");
        ha.Set(e.EvPluggedInEntity, "on");
    }

    private static readonly Dictionary<string, string?> Grid = new() { ["Optimizer:CheapImportPrice"] = "0.10", ["Optimizer:StretchImportPrice"] = "0.15" };
    private static readonly Dictionary<string, string?> Peak = new() { ["Optimizer:PeakPrepEnabled"] = "true", ["Optimizer:PeakPaceEnabled"] = "true" };
    private static readonly Dictionary<string, string?> Midday = new() { ["Optimizer:MiddayExportPenalty"] = "0.05" };

    private static Dictionary<string, string?> Merge(params Dictionary<string, string?>[] all)
    {
        var d = new Dictionary<string, string?>();
        foreach (var a in all) foreach (var (k, v) in a) d[k] = v;
        return d;
    }

    [Fact] public Task Default_Off() => Check("default-off", "off");
    [Fact] public Task Default_Shadow() => Check("default-shadow", "shadow");
    [Fact] public Task Default_On() => Check("default-on", "on");
    [Fact] public Task Default_Ev() => Check("default-ev", "off", setup: Ev);
    [Fact] public Task Default_GridBuy() => Check("default-grid", "off", Grid);
    [Fact] public Task Default_PeakAndMidday() => Check("default-peak-midday", "off", Merge(Peak, Midday));
    [Fact] public Task Default_Everything_On() => Check("default-all-on", "on", Merge(Grid, Peak, Midday), setup: Ev);

    [Fact] public Task Custom_Off() => Check("custom-off", "off", custom: AllPlaceholders);
    [Fact] public Task Custom_Shadow() => Check("custom-shadow", "shadow", custom: AllPlaceholders);
    [Fact] public Task Custom_On() => Check("custom-on", "on", custom: AllPlaceholders);
    [Fact] public Task Custom_Ev() => Check("custom-ev", "off", custom: AllPlaceholders, setup: Ev);
    [Fact] public Task Custom_Everything_On() => Check("custom-all-on", "on", Merge(Grid, Peak, Midday), AllPlaceholders, Ev);
    [Fact] public Task Custom_NoPlaceholders() => Check("custom-plain", "off", custom: "Just be careful.");
}
