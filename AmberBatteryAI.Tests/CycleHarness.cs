using System.Net;
using System.Text;
using System.Text.Json;
using AmberBatteryAI.Models;
using AmberBatteryAI.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmberBatteryAI.Tests;

/// <summary>A clock that stays at one instant. Local time is the machine's, so the chosen instant is local noon on every machine.</summary>
internal sealed class FixedClock(DateTimeOffset utcNow) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => utcNow.ToUniversalTime();
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Local;
}

internal sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

/// <summary>
/// Home Assistant and the AI endpoint in one fake. GET api/states/{id} answers from <see cref="States"/> (404 when unknown,
/// as Home Assistant does); every POST is recorded; the AI endpoint answers with <see cref="AiDecision"/>.
/// </summary>
internal sealed class FakeHaHandler : HttpMessageHandler
{
    public Dictionary<string, (string State, object? Attributes)> States { get; } = new();
    public List<(string Path, string Body)> Posts { get; } = new();
    public Dictionary<string, object?> AiDecision { get; set; } = new();
    public HttpStatusCode AiStatus { get; set; } = HttpStatusCode.OK;
    public string? AiRawBody { get; set; }
    public int AiCalls { get; private set; }

    public void Set(string entity, string state, object? attributes = null) => States[entity] = (state, attributes);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string path = request.RequestUri!.AbsolutePath.TrimStart('/');
        string body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);

        if (request.RequestUri.Host == "ai.test")
        {
            AiCalls++;
            Posts.Add(("ai:" + path, body));
            string content = AiRawBody ?? JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = JsonSerializer.Serialize(AiDecision) } } } });
            return Json(AiStatus, content);
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("api/states/"))
        {
            string entity = path["api/states/".Length..];
            return States.TryGetValue(entity, out var s)
                ? Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { entity_id = entity, state = s.State, attributes = s.Attributes ?? new { } }))
                : Json(HttpStatusCode.NotFound, "{\"message\":\"Entity not found.\"}");
        }

        if (request.Method == HttpMethod.Post)
        {
            Posts.Add((path, body));
            return Json(HttpStatusCode.OK, "{\"service_response\":{}}");
        }

        return Json(HttpStatusCode.NotFound, "{}");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public Dictionary<string, double> NumberWrites()
    {
        var result = new Dictionary<string, double>();
        foreach (var (path, body) in Posts.Where(p => p.Path == "api/services/input_number/set_value"))
        {
            using var doc = JsonDocument.Parse(body);
            result[doc.RootElement.GetProperty("entity_id").GetString()!] = doc.RootElement.GetProperty("value").GetDouble();
        }

        return result;
    }

    public string? SelectWrite(string entity)
    {
        string? option = null;
        foreach (var (path, body) in Posts.Where(p => p.Path == "api/services/input_select/select_option"))
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.GetProperty("entity_id").GetString() == entity) option = doc.RootElement.GetProperty("option").GetString();
        }

        return option;
    }

    public bool WroteAnySetpoint => Posts.Any(p => p.Path.StartsWith("api/services/input_number/") || p.Path.StartsWith("api/services/input_select/"));
}

/// <summary>What one optimizer cycle did, as seen from outside: the Home Assistant writes and the decision log entry.</summary>
internal sealed record CycleResult(FakeHaHandler Ha, DecisionLogEntry Entry, AppliedDecision? Snapshot)
{
    public Dictionary<string, double> Numbers => Ha.NumberWrites();
    public double Export_Price => Numbers["input_number.export_price"];
    public double ExportStopSoc => Numbers["input_number.export_stop_soc"];
    public double ExportPowerLimit => Numbers["input_number.export_power_limit"];
    public double ImportPrice => Numbers["input_number.import_price"];
    public double ImportStopSoc => Numbers["input_number.import_stop_soc"];
    public double ImportPowerLimit => Numbers["input_number.import_power_limit"];
    public string? HotWater => Ha.SelectWrite("input_select.hot_water_mode");
}

/// <summary>
/// Runs the real <see cref="BatteryOptimizerWorker"/> for exactly one cycle against <see cref="FakeHaHandler"/> with a fixed clock
/// and a private data folder. Nothing touches the network or the real data folder.
/// </summary>
internal static class CycleHarness
{
    /// <summary>Today at the given local hour, as a UTC instant.</summary>
    public static DateTimeOffset LocalToday(double hour)
    {
        var local = DateTime.Today.AddHours(hour);   // today, so the history service's retention pruning (real clock) keeps the log
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    public static object[] AmberForecast(DateTimeOffset from, int slots, Func<int, double> price) =>
        Enumerable.Range(1, slots).Select(i => (object)new { time = from.AddMinutes(30 * i).ToString("o"), value = price(i) }).ToArray();

    public static object[] SolcastSlots(DateTimeOffset from, double fromHour, double toHour, double kw, int dayOffset = 0)
    {
        var day = from.ToLocalTime().Date.AddDays(dayOffset);
        var list = new List<object>();
        for (var t = day.AddHours(fromHour); t < day.AddHours(toHour); t = t.AddMinutes(30))
            list.Add(new { period_start = new DateTimeOffset(t, TimeZoneInfo.Local.GetUtcOffset(t)).ToString("o"), pv_estimate = kw });
        return list.ToArray();
    }

    /// <summary>A typical noon: on grid, 80% SOC, healthy feed-in forecast, good solar left.</summary>
    public static FakeHaHandler NormalDay(DateTimeOffset now, double soc = 80, double liveFeedIn = 0.10, double liveImport = 0.20)
    {
        var ha = new FakeHaHandler();
        ha.Set("sensor.la_electrical_battery_soc", soc.ToString("0.#"));
        ha.Set("sensor.la_electrical_battery_power", "0", new { unit_of_measurement = "W" });
        ha.Set("sensor.la_sigenstor1_home_power", "800", new { unit_of_measurement = "W" });
        ha.Set("sensor.la_sigenstor_1_grid_status", "On grid");
        ha.Set("sensor.la_hot_water_tank_temperature_2", "55", new { unit_of_measurement = "°C" });
        ha.Set("input_select.hot_water_mode", "Minimal");
        ha.Set("sensor.amber_express_home_general_price", liveImport.ToString("0.###"), new { forecast = AmberForecast(now, 24, _ => liveImport) });
        ha.Set("sensor.amber_express_home_feed_in_price", liveFeedIn.ToString("0.###"), new { forecast = AmberForecast(now, 24, i => i is >= 10 and <= 14 ? 0.30 : liveFeedIn) });
        ha.Set("sensor.solcast_pv_forecast_forecast_today", "30", new { detailedForecast = SolcastSlots(now, 6, 18, 3) });
        ha.Set("sensor.solcast_pv_forecast_forecast_tomorrow", "30", new { detailedForecast = SolcastSlots(now, 7, 17, 4, 1) });
        ha.Set("sensor.solcast_pv_forecast_forecast_remaining_today", "40");
        ha.AiDecision = new Dictionary<string, object?>
        {
            ["mode"] = "SELF CONSUME",
            ["export_price"] = 0.50,
            ["export_stop_soc"] = 60,
            ["export_power_limit"] = 3000,
            ["import_price"] = 0.05,
            ["import_stop_soc"] = 80,
            ["import_power_limit"] = 3000,
            ["hot_water"] = "MINIMAL",
            ["reasoning"] = "test"
        };
        return ha;
    }

    public static async Task<CycleResult> RunAsync(FakeHaHandler ha, DateTimeOffset now, Dictionary<string, string?>? extra = null, string? customPrompt = null)
    {
        string dir = Path.Combine(Path.GetTempPath(), "amber-golden-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new Dictionary<string, string?>
            {
                ["HomeAssistant:Token"] = "token",
                ["HomeAssistant:BaseUrl"] = "http://ha.test/",
                ["HomeAssistant:BatteryCapacityKwh"] = "40",
                ["AiProvider:Endpoint"] = "https://ai.test/v1/chat/completions",
                ["AiProvider:ApiKey"] = "key",
                ["AiProvider:Model"] = "test-model",
                ["Optimizer:AiAuthority"] = "off",
                ["Optimizer:IntervalMinutes"] = "30",
                ["Projection:Enabled"] = "false"
            };
            if (extra is not null) foreach (var (k, v) in extra) settings[k] = v;
            IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

            var factory = new FakeHttpClientFactory(ha);
            var storage = new PromptStorageService(NullLogger<PromptStorageService>.Instance, dir);
            var state = new OptimizerState(storage);
            if (customPrompt is not null) state.SetCustomPrompt(customPrompt);
            var history = new DecisionHistoryService(storage, config, NullLogger<DecisionHistoryService>.Instance);
            var reader = new TelemetryReader(factory, config, NullLogger<TelemetryReader>.Instance);
            var telemetryHistory = new TelemetryHistoryService(storage, history, config, NullLogger<TelemetryHistoryService>.Instance);
            var projection = new DayProjectionService(telemetryHistory, new ProjectionStore(storage, config, NullLogger<ProjectionStore>.Instance), config, NullLogger<DayProjectionService>.Instance);
            var evGrab = new EvGrabService(storage, config, NullLogger<EvGrabService>.Instance);

            var sink = new DecisionSink(history, factory, config, NullLogger<DecisionSink>.Instance);
            var cycle = new OptimizationCycle(factory, config, state, history, reader, telemetryHistory, projection, evGrab, sink,
                NullLogger<OptimizationCycle>.Instance, new FixedClock(now),
                new OpenAiCompatibleClient(factory, config, NullLogger<OpenAiCompatibleClient>.Instance, TimeProvider.System));
            var worker = new BatteryOptimizerWorker(cycle, sink, state, config, NullLogger<BatteryOptimizerWorker>.Instance, new FixedClock(now));

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await worker.StartAsync(cts.Token);
            while (state.GetSnapshot().NextRunUtc is null)
            {
                if (cts.IsCancellationRequested) throw new TimeoutException("The optimizer cycle did not finish.");
                await Task.Delay(10);
            }

            await worker.StopAsync(CancellationToken.None);

            var files = Directory.GetFiles(dir, "decisions-*.jsonl");
            if (files.Length == 0)
                throw new InvalidOperationException("No decision log was written. Folder holds: " + string.Join(", ", Directory.GetFiles(dir).Select(Path.GetFileName)));
            var line = File.ReadAllLines(files[0]).Last(l => l.Length > 0);
            var entry = JsonSerializer.Deserialize<DecisionLogEntry>(line)!;
            return new CycleResult(ha, entry, state.GetSnapshot().Decision);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
