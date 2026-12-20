using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;

namespace AmberBatteryAI.Services;

/// <summary>Everything the deployer needs from Home Assistant, so it can be tested without a server.</summary>
public interface IHaAutomationApi
{
    Task<JsonNode?> GetAutomationConfigAsync(string id, CancellationToken ct);
    Task SaveAutomationConfigAsync(string id, JsonNode config, CancellationToken ct);
    Task ReloadAutomationsAsync(CancellationToken ct);
    /// <summary>Alias (friendly name) to config id of every automation that exists, id null when unknown.</summary>
    Task<IReadOnlyDictionary<string, string?>> GetAutomationAliasesAsync(CancellationToken ct);
    Task<bool> EntityExistsAsync(string entityId, CancellationToken ct);
    Task CreateHelperAsync(AutomationDeployer.HelperSpec helper, CancellationToken ct);
}

/// <summary>
/// Pushes the bundled Home Assistant automations (AmberBatteryAI/Home Assistant/Automations) to Home Assistant.
/// Only the IDs in the bundled files (or the add-on's own ID prefix for files without one) are ever created or changed. Pure parts are static and tested.
/// </summary>
public static class AutomationDeployer
{
    public const string IdPrefix = "amber_battery_ai_";

    public sealed record HelperSpec(string EntityId, JsonObject Settings)
    {
        public string Domain => EntityId[..EntityId.IndexOf('.')];
        public string ObjectId => EntityId[(EntityId.IndexOf('.') + 1)..];
    }

    /// <summary>Helpers the bundled automations need and whose settings do not depend on the user's setup.</summary>
    public static readonly IReadOnlyList<HelperSpec> KnownHelpers =
    [
        new("input_boolean.force_car_grid_charge", new JsonObject { ["name"] = "Force car grid charge" }),
        new("input_boolean.hot_water_reached_80_today", new JsonObject { ["name"] = "Hot water reached 80 today" }),
        new("input_boolean.pv_export_limit_override", new JsonObject { ["name"] = "PV export limit override", ["icon"] = "mdi:solar-power" }),
        new("input_number.force_car_saved_current", new JsonObject
        {
            ["name"] = "Force car saved current", ["min"] = 0, ["max"] = 32, ["step"] = 1, ["mode"] = "box", ["unit_of_measurement"] = "A",
        }),
        new("input_text.force_car_saved_phase", new JsonObject { ["name"] = "Force car saved phase", ["min"] = 0, ["max"] = 255 }),
    ];

    /// <summary>Entity IDs used by the bundled automations that have an add-on option, keyed to its configuration key.</summary>
    public static readonly IReadOnlyDictionary<string, string> OptionBackedEntities = new Dictionary<string, string>
    {
        ["sensor.la_electrical_battery_soc"] = "HomeAssistant:BatterySocEntity",
        ["sensor.amber_express_home_general_price"] = "HomeAssistant:GeneralPriceEntity",
        ["sensor.amber_express_home_feed_in_price"] = "HomeAssistant:FeedInPriceEntity",
        ["sensor.la_electrical_grid_power"] = "HomeAssistant:GridPowerEntity",
        ["sensor.la_sigenstor1_solar_power"] = "HomeAssistant:SolarPowerEntity",
        ["sensor.la_hot_water_tank_temperature_2"] = "HomeAssistant:HotWaterTankTempEntity",
        ["input_select.hot_water_mode"] = "HomeAssistant:HotWaterModeEntity",
        ["input_select.ev_charge_priority"] = "HomeAssistant:EvPriorityEntity",
        ["sensor.garage_ev3_ev_battery_level"] = "HomeAssistant:EvSocEntity",
        ["number.garage_ev3_ac_charging_limit"] = "HomeAssistant:EvChargeLimitEntity",
        ["input_number.export_price"] = "HomeAssistant:ExportPriceEntity",
        ["input_number.export_stop_soc"] = "HomeAssistant:ExportStopSocEntity",
        ["input_number.export_power_limit"] = "HomeAssistant:ExportPowerLimitEntity",
        ["input_number.import_price"] = "HomeAssistant:ImportPriceEntity",
        ["input_number.import_stop_soc"] = "HomeAssistant:ImportStopSocEntity",
        ["input_number.import_power_limit"] = "HomeAssistant:ImportPowerLimitEntity",
    };

    static readonly Regex EntityPattern = new(@"^[a-z_]+\.[a-z0-9_]+$", RegexOptions.Compiled);
    static readonly Regex HelperRefPattern = new(@"(?<![A-Za-z0-9_.])(?:input_boolean|input_number|input_text|input_select|input_datetime|input_button)\.[a-z0-9_]+(?![A-Za-z0-9_])", RegexOptions.Compiled);
    // Service names that look like entity IDs, e.g. input_number.set_value.
    static readonly HashSet<string> ServiceNames = ["set_value", "set_options", "select_option", "select_first", "select_last", "select_next", "select_previous",
        "turn_on", "turn_off", "toggle", "reload", "increment", "decrement", "set_datetime", "press"];

    public static string AutomationId(string fileName)
    {
        var slug = Regex.Replace(Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant(), "[^a-z0-9]+", "_").Trim('_');
        return IdPrefix + slug;
    }

    /// <summary>Parses "old.entity=new.entity" pairs separated by commas, semicolons or new lines.</summary>
    public static Dictionary<string, string> ParseOverrides(string? text, out List<string> invalid)
    {
        invalid = [];
        var map = new Dictionary<string, string>();
        foreach (var part in (text ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = part.Split('=', 2, StringSplitOptions.TrimEntries);
            if (kv.Length == 2 && EntityPattern.IsMatch(kv[0]) && EntityPattern.IsMatch(kv[1])) map[kv[0]] = kv[1];
            else invalid.Add(part);
        }
        return map;
    }

    /// <summary>Option-backed entity IDs first, explicit overrides on top. Identity mappings are dropped.</summary>
    public static Dictionary<string, string> BuildEntityMap(IConfiguration config, IReadOnlyDictionary<string, string> overrides)
    {
        var map = new Dictionary<string, string>();
        foreach (var (bundled, key) in OptionBackedEntities)
        {
            var configured = config[key]?.Trim();
            if (!string.IsNullOrEmpty(configured) && EntityPattern.IsMatch(configured)) map[bundled] = configured;
        }
        foreach (var (from, to) in overrides) map[from] = to;
        foreach (var k in map.Where(kv => kv.Key == kv.Value).Select(kv => kv.Key).ToList()) map.Remove(k);
        return map;
    }

    /// <summary>Replaces whole entity IDs (not parts of longer names) in the YAML text.</summary>
    public static string ApplyEntityMap(string yaml, IReadOnlyDictionary<string, string> map)
    {
        if (map.Count == 0) return yaml;
        var pattern = new Regex(@"(?<![A-Za-z0-9_.])(" + string.Join("|", map.Keys.OrderByDescending(k => k.Length).Select(Regex.Escape)) + @")(?![A-Za-z0-9_])");
        return pattern.Replace(yaml, m => map[m.Groups[1].Value]);
    }

    /// <summary>Helper entity IDs the YAML refers to (service calls such as input_number.set_value are ignored).</summary>
    public static IReadOnlyList<string> ReferencedHelpers(string yaml) =>
        HelperRefPattern.Matches(yaml).Select(m => m.Value)
            .Where(v => !ServiceNames.Contains(v[(v.IndexOf('.') + 1)..])).Distinct().OrderBy(v => v, StringComparer.Ordinal).ToList();

    /// <summary>YAML to the JSON the HA config API takes. Plain scalars become bool/number/null, quoted ones stay strings.</summary>
    public static JsonObject ToAutomationJson(string yaml, string fallbackId)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml.TrimStart('\uFEFF')));
        if (stream.Documents.Count != 1 || ToJson(stream.Documents[0].RootNode) is not JsonObject obj)
            throw new InvalidDataException("automation YAML must be a single mapping");
        // The file's own id wins so existing automations are adopted; the prefixed fallback is for files without one.
        var fileId = obj["id"]?.ToString();
        var result = new JsonObject { ["id"] = string.IsNullOrWhiteSpace(fileId) ? fallbackId : fileId };
        foreach (var (k, v) in obj.ToList())
        {
            obj.Remove(k);
            if (k != "id") result[k] = v;
        }
        return result;
    }

    static JsonNode? ToJson(YamlNode node) => node switch
    {
        YamlMappingNode m => ToObject(m),
        YamlSequenceNode s => ToArray(s),
        YamlScalarNode sc => Scalar(sc),
        _ => throw new InvalidDataException("unsupported YAML node"),
    };

    static JsonObject ToObject(YamlMappingNode m)
    {
        var o = new JsonObject();
        foreach (var c in m.Children) o[((YamlScalarNode)c.Key).Value ?? ""] = ToJson(c.Value);
        return o;
    }

    static JsonArray ToArray(YamlSequenceNode s)
    {
        var a = new JsonArray();
        foreach (var c in s.Children) a.Add(ToJson(c));
        return a;
    }

    static JsonNode? Scalar(YamlScalarNode node)
    {
        var v = node.Value;
        if (node.Style != YamlDotNet.Core.ScalarStyle.Plain || v is null) return v is null ? null : JsonValue.Create(v);
        if (v is "" or "~" or "null" or "Null" or "NULL") return null;
        if (v is "true" or "True" or "TRUE") return JsonValue.Create(true);
        if (v is "false" or "False" or "FALSE") return JsonValue.Create(false);
        if (Regex.IsMatch(v, @"^[-+]?(0|[1-9][0-9]*)$") && long.TryParse(v, out var l)) return JsonValue.Create(l);
        if (Regex.IsMatch(v, @"^[-+]?(\d+\.\d*|\.\d+|\d+)([eE][-+]?\d+)?$") &&
            double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) return JsonValue.Create(d);
        return JsonValue.Create(v);
    }

    /// <summary>Key-order-independent comparison that ignores the id and treats 20 and 20.0 as equal.</summary>
    public static bool SameConfig(JsonNode? a, JsonNode? b) => Canonical(a, true) == Canonical(b, true);

    public static string Hash(JsonNode config) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(config, true))))[..16];

    static string Canonical(JsonNode? node, bool top) => node switch
    {
        null => "null",
        JsonObject o => "{" + string.Join(",", o.Where(kv => !(top && kv.Key == "id")).OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => JsonSerializer.Serialize(kv.Key) + ":" + Canonical(kv.Value, false))) + "}",
        JsonArray arr => "[" + string.Join(",", arr.Select(n => Canonical(n, false))) + "]",
        JsonValue v when v.TryGetValue<double>(out var d) => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        JsonValue v => v.ToJsonString(),
        _ => node.ToJsonString(),
    };

    public enum Action { Create, Update, Unchanged, SkipLocallyEdited, SkipAliasExists }

    /// <summary>
    /// Decides what to do with one automation. <paramref name="deployedHash"/> is the hash this add-on last pushed
    /// (null when unknown); an unknown or different value means the bundled file changed or was never pushed.
    /// </summary>
    public static Action Decide(JsonNode desired, string? deployedHash, JsonNode? existing, string? aliasOwnerId, string id)
    {
        if (existing is null)
            return aliasOwnerId is not null && aliasOwnerId != id ? Action.SkipAliasExists : Action.Create;
        if (SameConfig(desired, existing)) return Action.Unchanged;
        return deployedHash == Hash(desired) ? Action.SkipLocallyEdited : Action.Update;
    }

    public sealed record Result(int Created, int Updated, int Unchanged, int Skipped, int Failed, IReadOnlyList<string> MissingHelpers, IReadOnlyList<string> CreatedHelpers);

    public static async Task<Result> RunAsync(
        IHaAutomationApi api, IReadOnlyList<(string FileName, string Yaml)> files, IReadOnlyDictionary<string, string> entityMap,
        IDictionary<string, string> state, ILogger logger, CancellationToken ct)
    {
        int created = 0, updated = 0, unchanged = 0, skipped = 0, failed = 0;
        var prepared = new List<(string Id, string FileName, string Yaml, JsonObject Json)>();
        foreach (var (file, raw) in files)
        {
            try
            {
                var yaml = ApplyEntityMap(raw, entityMap);
                var json = ToAutomationJson(yaml, AutomationId(file));
                prepared.Add((json["id"]!.GetValue<string>(), file, yaml, json));
            }
            catch (Exception ex)
            {
                failed++;
                logger.LogWarning(ex, "Automation deploy: could not read {File}; skipped.", file);
            }
        }

        var helpers = new List<string>();
        var createdHelpers = new List<string>();
        var missing = new List<string>();
        foreach (var h in prepared.SelectMany(p => ReferencedHelpers(p.Yaml)).Distinct().OrderBy(h => h, StringComparer.Ordinal)) helpers.Add(h);
        foreach (var helper in helpers)
        {
            try
            {
                if (await api.EntityExistsAsync(helper, ct)) continue;
                var spec = KnownHelpers.FirstOrDefault(k => k.EntityId == helper);
                if (spec is null) { missing.Add(helper); continue; }
                await api.CreateHelperAsync(spec, ct);
                createdHelpers.Add(helper);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                missing.Add(helper);
                logger.LogWarning(ex, "Automation deploy: could not check or create helper {Helper}.", helper);
            }
        }
        if (createdHelpers.Count > 0) logger.LogInformation("Automation deploy: created helpers {Helpers}.", string.Join(", ", createdHelpers));
        if (missing.Count > 0)
            logger.LogWarning("Automation deploy: these helpers are used by the automations but do not exist and must be created in Home Assistant (Settings > Devices & services > Helpers): {Helpers}",
                string.Join(", ", missing));

        IReadOnlyDictionary<string, string?> aliases = new Dictionary<string, string?>();
        try { aliases = await api.GetAutomationAliasesAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Automation deploy: could not list existing automations."); }

        foreach (var (id, file, _, json) in prepared)
        {
            try
            {
                var existing = await api.GetAutomationConfigAsync(id, ct);
                state.TryGetValue(id, out var deployedHash);
                aliases.TryGetValue(json["alias"]?.GetValue<string>() ?? "", out var aliasOwner);
                var action = Decide(json, deployedHash, existing, aliasOwner, id);
                switch (action)
                {
                    case Action.Create:
                    case Action.Update:
                        await api.SaveAutomationConfigAsync(id, json, ct);
                        state[id] = Hash(json);
                        if (action == Action.Create) created++; else updated++;
                        logger.LogInformation("Automation deploy: {Action} {Id} from {File}.", action == Action.Create ? "created" : "updated", id, file);
                        break;
                    case Action.Unchanged:
                        state[id] = Hash(json);
                        unchanged++;
                        break;
                    case Action.SkipLocallyEdited:
                        skipped++;
                        logger.LogInformation("Automation deploy: {Id} was edited in Home Assistant and the bundled version has not changed since it was deployed; left as is.", id);
                        break;
                    case Action.SkipAliasExists:
                        skipped++;
                        logger.LogWarning("Automation deploy: an automation named \"{Alias}\" already exists (id {Owner}) and is not managed by this add-on; not creating {Id} to avoid a duplicate. Delete or rename it to let the add-on manage this automation.",
                            json["alias"], aliasOwner, id);
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                logger.LogWarning(ex, "Automation deploy: failed for {Id}.", id);
            }
        }

        if (created + updated > 0)
        {
            try { await api.ReloadAutomationsAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { failed++; logger.LogWarning(ex, "Automation deploy: automation.reload failed."); }
        }

        logger.LogInformation("Automation deploy finished: {Created} created, {Updated} updated, {Unchanged} unchanged, {Skipped} skipped, {Failed} failed.",
            created, updated, unchanged, skipped, failed);
        return new Result(created, updated, unchanged, skipped, failed, missing, createdHelpers);
    }
}
