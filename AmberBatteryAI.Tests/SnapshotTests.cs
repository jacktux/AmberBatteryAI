using AmberBatteryAI.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmberBatteryAI.Tests;

public class SnapshotTests
{
    private static readonly DateTimeOffset Now = CycleHarness.LocalToday(10);

    private static IConfiguration Config(Dictionary<string, string?>? extra = null)
    {
        var d = new Dictionary<string, string?> { ["HomeAssistant:BaseUrl"] = "http://ha.test/", ["HomeAssistant:Token"] = "t" };
        if (extra is not null) foreach (var kv in extra) d[kv.Key] = kv.Value;
        return new ConfigurationBuilder().AddInMemoryCollection(d).Build();
    }

    private static (SnapshotSource Source, IHomeAssistantClient Ha, IConfiguration Config) Make(FakeHaHandler h, Dictionary<string, string?>? extra = null)
    {
        var cfg = Config(extra);
        var ha = new HomeAssistantClient(new HttpClient(h, disposeHandler: false) { BaseAddress = new Uri("http://ha.test/") }, NullLogger.Instance);
        string dir = Path.Combine(Path.GetTempPath(), "snap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var storage = new PromptStorageService(NullLogger<PromptStorageService>.Instance, dir);
        var history = new DecisionHistoryService(storage, cfg, NullLogger<DecisionHistoryService>.Instance);
        var th = new TelemetryHistoryService(storage, history, cfg, NullLogger<TelemetryHistoryService>.Instance);
        var reader = new TelemetryReader(new FakeHttpClientFactory(h), cfg, NullLogger<TelemetryReader>.Instance);
        var ev = new EvGrabService(storage, cfg, NullLogger<EvGrabService>.Instance);
        return (new SnapshotSource(cfg, reader, th, ev, new FixedClock(Now), NullLogger.Instance), ha, cfg);
    }

    [Fact]
    public async Task ANormalDayBuildsAFullSnapshot()
    {
        var h = CycleHarness.NormalDay(Now, soc: 80);
        var (src, ha, cfg) = Make(h);
        var e = EntityMap.From(cfg);
        h.Set(e.GridStatusEntity, "On grid");

        var snap = await src.ReadAsync(ha, CancellationToken.None);

        Assert.Equal(80, snap.SocPercent);
        Assert.True(snap.OnGrid);
        Assert.Equal(Now, snap.Now);
        Assert.Equal(40.0, snap.Settings.BatteryCapacityKwh);
        Assert.Equal(12, snap.Settings.ForecastHours);
    }

    [Theory]
    [InlineData("Off grid")]
    [InlineData("unavailable")]
    [InlineData("")]
    public async Task AnythingButOnGridFailsTheGridGate(string status)
    {
        var h = CycleHarness.NormalDay(Now);
        var (src, ha, cfg) = Make(h);
        h.Set(EntityMap.From(cfg).GridStatusEntity, status);

        Assert.False((await src.ReadAsync(ha, CancellationToken.None)).OnGrid);
    }

    [Fact]
    public async Task AnUnavailableSocGivesANullTypedValueAndKeepsTheText()
    {
        var h = CycleHarness.NormalDay(Now);
        var (src, ha, cfg) = Make(h);
        h.Set(EntityMap.From(cfg).BatterySocEntity, "unavailable");

        var snap = await src.ReadAsync(ha, CancellationToken.None);

        Assert.Null(snap.SocPercent);
        Assert.Equal("unavailable", snap.Soc);
    }

    [Fact]
    public void SocIsParsedWithTheInvariantCulture()
    {
        var old = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Assert.Equal(55.5, SnapshotSource.ParseInvariant("55.5"));
            Assert.Null(SnapshotSource.ParseInvariant("abc"));
            Assert.Null(SnapshotSource.ParseInvariant(null));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = old; }
    }

    [Fact]
    public async Task MasterSwitchIsOffOnlyWhenTheHelperSaysOff()
    {
        var h = new FakeHaHandler();
        var (src, ha, cfg) = Make(h);
        string sw = EntityMap.From(cfg).MasterSwitchEntity;

        Assert.False(await src.IsMasterSwitchOffAsync(ha, CancellationToken.None));   // missing helper counts as on
        h.Set(sw, "on");
        Assert.False(await src.IsMasterSwitchOffAsync(ha, CancellationToken.None));
        h.Set(sw, " OFF ");
        Assert.True(await src.IsMasterSwitchOffAsync(ha, CancellationToken.None));
    }

    [Fact]
    public async Task InputsCarryTheHelperFallbacksWhenHelpersAreMissing()
    {
        var h = CycleHarness.NormalDay(Now);
        var (src, ha, cfg) = Make(h, new() { ["Optimizer:CheapImportPrice"] = "0.07", ["Optimizer:ForceChargeTargetSoc"] = "85" });
        var snap = await src.ReadAsync(ha, CancellationToken.None);

        var inputs = await src.ReadInputsAsync(snap, ha, CancellationToken.None);

        Assert.Equal(0.07, inputs.Helpers.CheapImportPrice);
        Assert.Equal(0, inputs.Helpers.StretchImportPrice);
        Assert.Equal(85, inputs.Helpers.ForceTarget);
        Assert.False(inputs.Helpers.ForceOn);
        Assert.Equal(0.02, inputs.Helpers.ExportPriceHysteresis);
        Assert.False(inputs.HotWaterIsFull);
    }

    [Fact]
    public async Task ForceChargeAndFullHotWaterAreReadFromTheirEntities()
    {
        var h = CycleHarness.NormalDay(Now);
        var (src, ha, cfg) = Make(h);
        var e = EntityMap.From(cfg);
        h.Set(e.ForceChargeEntity, "on");
        h.Set(e.HotWaterModeEntity, "Full");

        var inputs = await src.ReadInputsAsync(await src.ReadAsync(ha, CancellationToken.None), ha, CancellationToken.None);

        Assert.True(inputs.Helpers.ForceOn);
        Assert.True(inputs.HotWaterIsFull);
    }

    [Fact]
    public async Task AMissingPriceEntityDegradesToAnEmptyImportPriceNotACrash()
    {
        var h = CycleHarness.NormalDay(Now);
        var (src, ha, cfg) = Make(h);
        h.Set(EntityMap.From(cfg).GeneralPriceEntity, "unavailable");

        var inputs = await src.ReadInputsAsync(await src.ReadAsync(ha, CancellationToken.None), ha, CancellationToken.None);

        Assert.Equal("unavailable", inputs.CurrentImportState);
        Assert.Null(inputs.ImportPrice);
    }

    [Fact]
    public void LoadModelClampsTheOptionsAndPlannerSettingsResolveOnce()
    {
        var cfg = Config(new() { ["Optimizer:AverageLoadKw"] = "9", ["Optimizer:MorningLoadKw"] = "-2", ["Optimizer:SolarConfidence"] = "5", ["Optimizer:MorningSolarStartHour"] = "3" });
        var load = LoadModel.Resolve(cfg, () => [], Now);
        var settings = PlannerSettings.From(cfg);

        Assert.Equal(3.0, load.AvgLoadKw);
        Assert.Equal(0, load.MorningLoadKw);
        Assert.Equal("", load.MeasuredText);
        Assert.Equal(1.0, settings.SolarConfidence);
        Assert.Equal(5, settings.SolarConfidenceRaw);
        Assert.Equal(6, settings.MorningSolarStartHour);
        Assert.Equal(1.0, settings.DaytimeLoadKw);
        Assert.Equal(0.6, PlannerSettings.From(Config()).SolarConfidence);
    }
}
