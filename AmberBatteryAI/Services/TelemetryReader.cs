using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

/// <summary>
/// Reads the extra telemetry that is logged next to every decision and by the periodic sampler:
/// grid and solar power, the current Amber prices, the forecast and the setpoints that are active in Home Assistant.
/// Every read degrades to null when an entity is missing, so a wrong entity ID never stops the control loop.
/// </summary>
public class TelemetryReader(IHttpClientFactory httpClientFactory, IConfiguration config, ILogger<TelemetryReader> logger)
{
    private EntityMap Entities => EntityMap.From(config);
    public const string ExportPriceHelper = "input_number.export_price";
    public const string ExportStopSocHelper = "input_number.export_stop_soc";
    public const string ExportPowerLimitHelper = "input_number.export_power_limit";
    public const string ImportPriceHelper = "input_number.import_price";
    public const string ImportStopSocHelper = "input_number.import_stop_soc";
    public const string ImportPowerLimitHelper = "input_number.import_power_limit";

    public string FeedInEntity => Entities.FeedInPriceEntity;

    /// <summary>The Home Assistant seam over a client from <see cref="CreateClient"/>.</summary>
    public IHomeAssistantClient Wrap(HttpClient http) => new HomeAssistantClient(http, logger);

    public HttpClient CreateClient()
    {
        var client = httpClientFactory.CreateClient();
        string baseUrl = config["HomeAssistant:BaseUrl"] ?? "http://supervisor/core";
        if (!baseUrl.EndsWith('/')) baseUrl += "/";

        string token = config["HomeAssistant:Token"] ?? throw new InvalidOperationException("HomeAssistant:Token is missing.");
        client.BaseAddress = new Uri(baseUrl);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }

    public async Task<TelemetrySample> ReadSampleAsync(IHomeAssistantClient client, CancellationToken ct)
    {
        double? gridRaw = await ReadWattsAsync(client, Entities.GridPowerEntity, ct);
        var (gridImport, gridExport) = TelemetryMath.SplitGrid(gridRaw, config.GetValue("HomeAssistant:GridPowerPositiveIsImport", true));

        return new TelemetrySample
        {
            Timestamp = DateTimeOffset.Now,
            SocPercent = await ReadNumberAsync(client, Entities.BatterySocEntity, ct),
            BatteryPowerW = await ReadWattsAsync(client, Entities.BatteryPowerEntity, ct),
            HomePowerW = await ReadWattsAsync(client, Entities.HomePowerEntity, ct),
            EvPowerW = string.IsNullOrWhiteSpace(Entities.EvPowerEntity) ? null : await ReadWattsAsync(client, Entities.EvPowerEntity, ct),
            SolarPowerW = await ReadWattsAsync(client, Entities.SolarPowerEntity, ct),
            GridPowerW = gridRaw,
            GridImportW = gridImport,
            GridExportW = gridExport,
            ImportPrice = await ReadNumberAsync(client, Entities.GeneralPriceEntity, ct),
            FeedInPrice = await ReadNumberAsync(client, FeedInEntity, ct)
        };
    }

    public async Task<ActiveSetpoints> ReadSetpointsAsync(IHomeAssistantClient client, CancellationToken ct) => new()
    {
        ExportPrice = await ReadNumberAsync(client, Entities.ExportPriceEntity, ct),
        ExportStopSoc = await ReadNumberAsync(client, Entities.ExportStopSocEntity, ct),
        ExportPowerLimit = await ReadNumberAsync(client, Entities.ExportPowerLimitEntity, ct),
        ImportPrice = await ReadNumberAsync(client, Entities.ImportPriceEntity, ct),
        ImportStopSoc = await ReadNumberAsync(client, Entities.ImportStopSocEntity, ct),
        ImportPowerLimit = await ReadNumberAsync(client, Entities.ImportPowerLimitEntity, ct),
        HotWater = await ReadTextAsync(client, Entities.HotWaterModeEntity, ct)
    };

    /// <summary>The car charger power in watts, or null when the entity is unset or unavailable.</summary>
    public async Task<double?> ReadEvPowerWAsync(IHomeAssistantClient client, CancellationToken ct)
    {
        string? entity = Entities.EvPowerEntity;
        return string.IsNullOrWhiteSpace(entity) ? null : await ReadWattsAsync(client, entity, ct);
    }

    public async Task<List<ForecastPoint>?> ReadFeedInForecastAsync(IHomeAssistantClient client, int hoursAhead, CancellationToken ct)
    {
        try
        {
            var series = await new AmberAdapter(client).ReadAsync(FeedInEntity, ct);
            return series.Points(DateTimeOffset.Now, hoursAhead);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the feed-in forecast for the decision log.");
            return null;
        }
    }

    private async Task<double?> ReadNumberAsync(IHomeAssistantClient client, string? entityId, CancellationToken ct) =>
        (await ReadStateAsync(client, entityId, ct))?.Value;

    private async Task<string?> ReadTextAsync(IHomeAssistantClient client, string? entityId, CancellationToken ct) =>
        (await ReadStateAsync(client, entityId, ct))?.Text;

    /// <summary>Power in watts, converting from kW when the entity says so.</summary>
    private async Task<double?> ReadWattsAsync(IHomeAssistantClient client, string? entityId, CancellationToken ct)
    {
        var state = await ReadStateAsync(client, entityId, ct);
        if (state?.Value is not double value) return null;
        return string.Equals(state.Unit, "kW", StringComparison.OrdinalIgnoreCase) ? value * 1000 : value;
    }

    private record EntityState(string Text, double? Value, string? Unit);

    private async Task<EntityState?> ReadStateAsync(IHomeAssistantClient client, string? entityId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(entityId)) return null;

        try
        {
            var json = await client.GetStateJsonAsync(entityId, ct);
            string text = HaPayload.State(json) ?? "";
            if (text is "" or "unknown" or "unavailable") return null;

            string? unit = HaPayload.Unit(json);
            double? value = double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) && double.IsFinite(parsed)
                ? parsed
                : null;
            return new EntityState(text, value, unit);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Could not read {Entity}; logging it as null.", entityId);
            return null;
        }
    }
}
