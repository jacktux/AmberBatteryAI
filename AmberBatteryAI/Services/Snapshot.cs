using System.Globalization;
using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

/// <summary>Tuning resolved once per cycle from the options (F3). The two constants used to be private to the worker.</summary>
public sealed record PlannerSettings(
    double BatteryCapacityKwh,
    int ForecastHours,
    double SolarConfidenceRaw,
    double SolarConfidence,
    double DaytimeLoadKw,
    double MorningSolarStartHour)
{
    public const double DefaultSolarConfidence = 0.6;
    public const double DefaultDaytimeLoadKw = 1.0;

    public static PlannerSettings From(IConfiguration config) => new(
        config.GetValue("HomeAssistant:BatteryCapacityKwh", 40.0),
        config.GetValue("Optimizer:ForecastHours", 12),
        // The hot water check uses the option as given; the planners use it clamped.
        config.GetValue("Optimizer:SolarConfidence", DefaultSolarConfidence),
        Math.Clamp(config.GetValue("Optimizer:SolarConfidence", DefaultSolarConfidence), 0.1, 1.0),
        DefaultDaytimeLoadKw,
        Math.Clamp(config.GetValue("Optimizer:MorningSolarStartHour", SocPlanner.DefaultMorningSolarStartHour), 6, 10));
}

/// <summary>The overnight and morning load the planners use (F7): the options, or the measured load when LoadAutoEnabled is on.</summary>
public sealed record LoadModel(double AvgLoadKw, double MorningLoadKw, string MeasuredText)
{
    public static LoadModel Resolve(IConfiguration config, Func<IEnumerable<TelemetrySample>> history, DateTimeOffset now)
    {
        double avg = Math.Clamp(config.GetValue("Optimizer:AverageLoadKw", 0.9), 0.3, 3.0);
        double morning = Math.Clamp(config.GetValue("Optimizer:MorningLoadKw", 1.5), 0, 5);
        string text = "";
        if (config.GetValue("Optimizer:LoadAutoEnabled", false))
        {
            var measured = MeasuredLoad.Compute(history(), now, config.GetValue("Telemetry:SampleIntervalMinutes", 5));
            text = measured.Text(avg, morning);
            if (measured.OvernightKw is double night) avg = Math.Clamp(night, 0.3, 3.0);
            if (measured.MorningKw is double morn) morning = Math.Clamp(morn, 0, 5);
        }
        return new LoadModel(avg, morning, text);
    }
}

/// <summary>Helper values read from Home Assistant, each with its fallback already applied.</summary>
public sealed record HelperValues(
    double ExportSocHysteresis,
    double ImportSocHysteresis,
    double ExportPriceHysteresis,
    double ImportPriceHysteresis,
    double CheapImportPrice,
    double StretchImportPrice,
    bool ForceOn,
    double ForceTarget);

/// <summary>What the cycle reads before it knows the grid is up: the clock, the battery and the live sample.</summary>
public sealed record Snapshot
{
    public required DateTimeOffset Now { get; init; }
    public required double ConservePercent { get; init; }
    public required PlannerSettings Settings { get; init; }
    public required string Soc { get; init; }
    public required double? SocPercent { get; init; }
    public required string BatteryPower { get; init; }
    public required string HomePower { get; init; }
    public required string HotWaterTemp { get; init; }
    public required string GridStatus { get; init; }
    public required TelemetrySample Telemetry { get; init; }

    public bool OnGrid => string.Equals(GridStatus.Trim(), "On grid", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The rest of the inputs, read only when the cycle goes ahead.</summary>
public sealed record SnapshotInputs
{
    public required PriceSeries General { get; init; }
    public required PriceSeries FeedIn { get; init; }
    public required SolcastForecast Solcast { get; init; }
    public required string CurrentImportState { get; init; }
    public required double? ImportPrice { get; init; }
    public required LoadModel Load { get; init; }
    public required ForecastBiasReport? ForecastBias { get; init; }
    public required EvStatus Car { get; init; }
    public required bool HotWaterIsFull { get; init; }
    public required HelperValues Helpers { get; init; }
}

/// <summary>Reads every cycle input. Decisions are computed from the result and never read Home Assistant themselves.</summary>
public sealed class SnapshotSource(IConfiguration config, TelemetryReader telemetry, TelemetryHistoryService telemetryHistory, EvGrabService evGrab, TimeProvider clock, ILogger logger)
{
    public const double DefaultExportPriceHysteresis = 0.02;

    private EntityMap Entities => EntityMap.From(config);

    public static double? ParseInvariant(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;

    /// <summary>A missing or unreadable master switch counts as on.</summary>
    public async Task<bool> IsMasterSwitchOffAsync(IHomeAssistantClient ha, CancellationToken ct)
    {
        string entityId = Entities.MasterSwitchEntity;
        try
        {
            return string.Equals((await ha.GetStateAsync(entityId, ct)).Trim(), "off", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read master switch {Entity}; treating it as on.", entityId);
            return false;
        }
    }

    public async Task<Snapshot> ReadAsync(IHomeAssistantClient ha, CancellationToken ct)
    {
        var e = Entities;
        double conserve = SocPlanner.ClampMorningTarget(await ha.ReadHelperNumberAsync(e.ConserveAt6amEntity, SocPlanner.MorningTargetPercent, ct));
        string soc = await ha.GetStateAsync(e.BatterySocEntity, ct);
        var batteryPower = await ha.GetStateWithUnitAsync(e.BatteryPowerEntity, ct);
        var homePower = await ha.GetStateWithUnitAsync(e.HomePowerEntity, ct);
        var hotWaterTemp = await ha.GetStateWithUnitAsync(e.HotWaterTankTempEntity, ct);
        string grid = await ha.GetStateAsync(e.GridStatusEntity, ct);
        var sample = await telemetry.ReadSampleAsync(ha, ct);

        return new Snapshot
        {
            Now = clock.GetLocalNow(),
            ConservePercent = conserve,
            Settings = PlannerSettings.From(config),
            Soc = soc,
            SocPercent = ParseInvariant(soc),
            BatteryPower = batteryPower,
            HomePower = homePower,
            HotWaterTemp = hotWaterTemp,
            GridStatus = grid,
            Telemetry = sample
        };
    }

    public async Task<SnapshotInputs> ReadInputsAsync(Snapshot snap, IHomeAssistantClient ha, CancellationToken ct)
    {
        var e = Entities;
        IAmberAdapter amber = new AmberAdapter(ha);
        var general = await amber.ReadAsync(e.GeneralPriceEntity, ct);
        var feedIn = await amber.ReadAsync(e.FeedInPriceEntity, ct);
        var solcast = await new SolcastAdapter(ha).ReadAsync(e.SolarForecastEntity, e.SolarForecastRemainingEntity, e.SolarForecastTomorrowEntity, ct);

        string importState;
        try { importState = await ha.GetStateAsync(e.GeneralPriceEntity, ct); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read current import price for the hot water check.");
            importState = "unknown";
        }

        var load = LoadModel.Resolve(config, () => telemetryHistory.Read(9), snap.Now);
        var bias = config.GetValue("Optimizer:ForecastBiasAdjustEnabled", false) ? telemetryHistory.ReadBias() : null;
        var car = await evGrab.ReadStatusAsync(ha, ct);

        bool full = false;
        try { full = string.Equals((await ha.GetStateAsync(e.HotWaterModeEntity, ct)).Trim(), "Full", StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { logger.LogDebug(ex, "Could not read {Entity}; hot water counts as not Full.", e.HotWaterModeEntity); }

        double exportSoc = await ha.ReadHelperNumberAsync(e.ExportSocHysteresisEntity, SocPlanner.DefaultHysteresis, ct);
        double importSoc = await ha.ReadHelperNumberAsync(e.ImportSocHysteresisEntity, SocPlanner.DefaultHysteresis, ct);
        double exportPrice = await ha.ReadHelperNumberAsync(e.ExportPriceHysteresisEntity, DefaultExportPriceHysteresis, ct);
        double importPrice = await ha.ReadHelperNumberAsync(e.ImportPriceHysteresisEntity, 0, ct);
        double cheap = await ha.ReadHelperNumberAsync(e.CheapImportPriceEntity, config.GetValue("Optimizer:CheapImportPrice", 0.0), ct);
        double stretch = await ha.ReadHelperNumberAsync(e.StretchImportPriceEntity, config.GetValue("Optimizer:StretchImportPrice", 0.0), ct);

        bool forceOn = false;
        try { forceOn = string.Equals((await ha.GetStateAsync(e.ForceChargeEntity, ct)).Trim(), "on", StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { logger.LogDebug(ex, "Could not read {Entity}; force grid charge counts as off.", e.ForceChargeEntity); }
        double forceTarget = await ha.ReadHelperNumberAsync(e.ForceChargeTargetEntity, config.GetValue("Optimizer:ForceChargeTargetSoc", 90.0), ct);

        return new SnapshotInputs
        {
            General = general,
            FeedIn = feedIn,
            Solcast = solcast,
            CurrentImportState = importState,
            ImportPrice = ParseInvariant(importState),
            Load = load,
            ForecastBias = bias,
            Car = car,
            HotWaterIsFull = full,
            Helpers = new HelperValues(exportSoc, importSoc, exportPrice, importPrice, cheap, stretch, forceOn, forceTarget)
        };
    }
}
