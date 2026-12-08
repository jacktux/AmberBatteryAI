using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using AmberBatteryAI.Services;

namespace AmberBatteryAI.Tests;

public class AutomationDeployerTests
{
    sealed class FakeApi : IHaAutomationApi
    {
        public Dictionary<string, JsonNode> Configs = new();
        public Dictionary<string, string?> Aliases = new();
        public HashSet<string> Entities = new();
        public List<string> Saved = new(), CreatedHelpers = new();
        public List<AutomationDeployer.HelperSpec> CreatedSpecs = new();
        public int Reloads;
        public Task<JsonNode?> GetAutomationConfigAsync(string id, CancellationToken ct) => Task.FromResult(Configs.GetValueOrDefault(id)?.DeepClone());
        public Task SaveAutomationConfigAsync(string id, JsonNode config, CancellationToken ct) { Saved.Add(id); Configs[id] = config.DeepClone(); return Task.CompletedTask; }
        public Task ReloadAutomationsAsync(CancellationToken ct) { Reloads++; return Task.CompletedTask; }
        public Task<IReadOnlyDictionary<string, string?>> GetAutomationAliasesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyDictionary<string, string?>>(Aliases);
        public Task<bool> EntityExistsAsync(string entityId, CancellationToken ct) => Task.FromResult(Entities.Contains(entityId));
        public Task CreateHelperAsync(AutomationDeployer.HelperSpec helper, CancellationToken ct) { CreatedHelpers.Add(helper.EntityId); CreatedSpecs.Add(helper); return Task.CompletedTask; }
    }

    const string Yaml = "alias: Test\ntriggers:\n  - trigger: state\n    entity_id: sensor.la_electrical_battery_soc\n    for: '00:10:00'\nactions:\n  - action: input_number.set_value\n    target:\n      entity_id: input_number.force_car_saved_current\n    data:\n      value: 20\n";

    static Task<AutomationDeployer.Result> Run(FakeApi api, IDictionary<string, string> state, string yaml = Yaml, Dictionary<string, string>? map = null) =>
        AutomationDeployer.RunAsync(api, [("Force car grid charge.yaml", yaml)], map ?? new(), state, NullLogger.Instance, default);

    [Fact]
    public void IdIsDeterministicAndPrefixed() =>
        Assert.Equal("amber_battery_ai_force_car_grid_charge", AutomationDeployer.AutomationId("Force car grid charge.yaml"));

    [Fact]
    public void YamlScalarsKeepTheirTypes()
    {
        var json = AutomationDeployer.ToAutomationJson("\uFEFFid: x\nalias: A\nn: 20\nf: 0.5\nb: true\nq: '20'\nt: '00:10:00'\n", "amber_battery_ai_a");
        Assert.Equal("x", (string?)json["id"]);
        Assert.Equal("amber_battery_ai_a", (string?)AutomationDeployer.ToAutomationJson("alias: A\n", "amber_battery_ai_a")["id"]);
        Assert.Equal(20, (long)json["n"]!);
        Assert.Equal(0.5, (double)json["f"]!);
        Assert.True((bool)json["b"]!);
        Assert.Equal("20", (string?)json["q"]);
        Assert.Equal("00:10:00", (string?)json["t"]);
    }

    [Fact]
    public void EntityMapReplacesWholeIdsOnly()
    {
        var map = new Dictionary<string, string> { ["sensor.a"] = "sensor.b" };
        Assert.Equal("x: sensor.b, sensor.ab, my_sensor.a, sensor.b", AutomationDeployer.ApplyEntityMap("x: sensor.a, sensor.ab, my_sensor.a, sensor.a", map));
    }

    [Fact]
    public void BuildEntityMapUsesOptionsThenOverrides()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HomeAssistant:BatterySocEntity"] = "sensor.my_soc",
            ["HomeAssistant:GeneralPriceEntity"] = "sensor.amber_express_home_general_price", // same as bundled: no replacement
        }).Build();
        var overrides = AutomationDeployer.ParseOverrides("number.a=number.b, bad, sensor.la_electrical_battery_soc=sensor.other", out var invalid);
        var map = AutomationDeployer.BuildEntityMap(config, overrides);
        Assert.Equal(["bad"], invalid);
        Assert.Equal("number.b", map["number.a"]);
        Assert.Equal("sensor.other", map["sensor.la_electrical_battery_soc"]);
        Assert.DoesNotContain("sensor.amber_express_home_general_price", map.Keys);
    }

    [Fact]
    public void ReferencedHelpersIgnoreServices() =>
        Assert.Equal(["input_number.force_car_saved_current"], AutomationDeployer.ReferencedHelpers(Yaml));

    [Fact]
    public async Task CreatesThenLeavesUnchangedAndReloadsOnce()
    {
        var api = new FakeApi(); var state = new Dictionary<string, string>();
        var first = await Run(api, state);
        Assert.Equal(1, first.Created); Assert.Equal(1, api.Reloads);
        Assert.Equal(["input_number.force_car_saved_current"], api.CreatedHelpers);

        var second = await Run(api, state);
        Assert.Equal(1, second.Unchanged); Assert.Single(api.Saved); Assert.Equal(1, api.Reloads);
    }

    [Fact]
    public async Task UpdatesWhenBundledVersionChanges_ButKeepsLocalEdits()
    {
        var api = new FakeApi(); var state = new Dictionary<string, string>();
        await Run(api, state);

        api.Configs["amber_battery_ai_force_car_grid_charge"]["alias"] = "Edited by user";
        var kept = await Run(api, state);
        Assert.Equal(1, kept.Skipped); Assert.Single(api.Saved);

        var updated = await Run(api, state, Yaml.Replace("value: 20", "value: 25"));
        Assert.Equal(1, updated.Updated); Assert.Equal(2, api.Saved.Count);
    }

    [Fact]
    public async Task AdoptsExistingAutomationWhenFileCarriesItsId()
    {
        var api = new FakeApi { Aliases = { ["Test"] = "1793841682133" } };
        api.Configs["1793841682133"] = new JsonObject { ["id"] = "1793841682133", ["alias"] = "Test", ["actions"] = new JsonArray() };
        var result = await Run(api, new Dictionary<string, string>(), "id: '1793841682133'\n" + Yaml);
        Assert.Equal(1, result.Updated); Assert.Equal(["1793841682133"], api.Saved);
    }

    [Fact]
    public async Task DoesNotDuplicateAnUnmanagedAutomationWithTheSameName()
    {
        var api = new FakeApi { Aliases = { ["Test"] = "1700000000000" } };
        var result = await Run(api, new Dictionary<string, string>());
        Assert.Equal(1, result.Skipped); Assert.Empty(api.Saved); Assert.Equal(0, api.Reloads);
    }

    [Fact]
    public async Task ReportsUnknownMissingHelpers_AndKeepsGoingAfterBadFile()
    {
        var api = new FakeApi();
        var yaml = Yaml.Replace("input_number.force_car_saved_current", "input_number.export_price");
        var result = await AutomationDeployer.RunAsync(api, [("Bad.yaml", ": : ["), ("Good.yaml", yaml)], new Dictionary<string, string>(), new Dictionary<string, string>(), NullLogger.Instance, default);
        Assert.Equal(1, result.Failed); Assert.Equal(1, result.Created);
        Assert.Equal(["input_number.export_price"], result.MissingHelpers);
        Assert.Empty(api.CreatedHelpers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PvOverrideHelperIsCreatedOnlyWhenMissing(bool exists)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "AmberBatteryAI", "Home Assistant"))) dir = dir.Parent;
        var yaml = File.ReadAllText(Path.Combine(dir!.FullName, "AmberBatteryAI", "Home Assistant", "Automations", "Limit PV export at zero or negative feed-in.yaml"));
        var api = new FakeApi();
        const string helper = "input_boolean.pv_export_limit_override";
        if (exists) api.Entities.Add(helper);
        var result = await Run(api, new Dictionary<string, string>(), yaml);
        Assert.DoesNotContain(helper, result.MissingHelpers);
        if (exists)
            Assert.DoesNotContain(helper, api.CreatedHelpers);
        else
        {
            var spec = Assert.Single(api.CreatedSpecs, s => s.EntityId == helper);
            Assert.Equal("PV export limit override", (string?)spec.Settings["name"]);
            Assert.Equal("mdi:solar-power", (string?)spec.Settings["icon"]);
            Assert.False(spec.Settings.ContainsKey("initial"));
            Assert.Contains(helper, result.CreatedHelpers);
        }
    }

    [Fact]
    public void EveryBundledAutomationConverts()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "AmberBatteryAI", "Home Assistant"))) dir = dir.Parent;
        var files = Directory.GetFiles(Path.Combine(dir!.FullName, "AmberBatteryAI", "Home Assistant", "Automations"), "*.yaml");
        Assert.NotEmpty(files);
        foreach (var f in files)
        {
            var json = AutomationDeployer.ToAutomationJson(File.ReadAllText(f), AutomationDeployer.AutomationId(f));
            Assert.False(string.IsNullOrEmpty((string?)json["alias"]), f);
            Assert.NotNull(json["triggers"]); Assert.NotNull(json["actions"]);
        }
        Assert.Equal(files.Length, files.Select(f => (string?)AutomationDeployer.ToAutomationJson(File.ReadAllText(f), AutomationDeployer.AutomationId(f))["id"]).Distinct().Count());
    }
}
