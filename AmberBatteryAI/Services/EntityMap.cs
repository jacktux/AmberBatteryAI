using Microsoft.Extensions.Configuration;

namespace AmberBatteryAI.Services;

/// <summary>
/// Every Home Assistant entity id the add-on reads or writes, resolved once from <c>HomeAssistant:*</c>.
/// A key that is absent falls back to the default below; a key set to an empty string stays empty (callers treat that as "not configured").
/// The defaults here are the single source of truth and must match run.sh and config.yaml (see ConfigDriftTests).
/// </summary>
public sealed record EntityMap
{
    public string BatterySocEntity { get; init; } = "sensor.la_electrical_battery_soc";
    public string BatteryPowerEntity { get; init; } = "sensor.la_electrical_battery_power";
    public string GridPowerEntity { get; init; } = "sensor.la_sigenstor1_grid_power";
    public string HomePowerEntity { get; init; } = "sensor.la_sigenstor1_home_power";
    public string SolarPowerEntity { get; init; } = "sensor.la_sigenstor1_solar_power";
    public string GridStatusEntity { get; init; } = "sensor.la_sigenstor_1_grid_status";
    public string FeedInPriceEntity { get; init; } = "sensor.amber_express_home_feed_in_price";
    public string GeneralPriceEntity { get; init; } = "sensor.amber_express_home_general_price";
    public string SolarForecastEntity { get; init; } = "sensor.solcast_pv_forecast_forecast_today";
    public string SolarForecastRemainingEntity { get; init; } = "sensor.solcast_pv_forecast_forecast_remaining_today";
    public string SolarForecastTomorrowEntity { get; init; } = "sensor.solcast_pv_forecast_forecast_tomorrow";
    public string WeatherEntity { get; init; } = "weather.welby_hourly";
    public string HotWaterTankTempEntity { get; init; } = "sensor.la_hot_water_tank_temperature_2";
    public string HotWaterModeEntity { get; init; } = "input_select.hot_water_mode";
    public string MasterSwitchEntity { get; init; } = "input_boolean.amber_battery_ai_optimizer";
    public string DecisionSensorEntity { get; init; } = "sensor.battery_ai_decision";
    public string ForceChargeEntity { get; init; } = "input_boolean.force_grid_charge";
    public string ForceChargeTargetEntity { get; init; } = "input_number.force_charge_target_soc";
    public string CheapImportPriceEntity { get; init; } = "input_number.cheap_import_price";
    public string StretchImportPriceEntity { get; init; } = "input_number.stretch_import_price";
    public string ConserveAt6amEntity { get; init; } = "input_number.battery_conserve_at_6am";
    public string ExportSocHysteresisEntity { get; init; } = "input_number.export_soc_hysteresis";
    public string ImportSocHysteresisEntity { get; init; } = "input_number.import_soc_hysteresis";
    public string ExportPriceHysteresisEntity { get; init; } = "input_number.export_price_hysteresis";
    public string ImportPriceHysteresisEntity { get; init; } = "input_number.import_price_hysteresis";
    public string EvPowerEntity { get; init; } = "sensor.wattpilot_charging_power";
    public string EvGrabThresholdEntity { get; init; } = "input_number.ev_solar_grab_threshold";
    public string EvSocEntity { get; init; } = "sensor.garage_ev3_ev_battery_level";
    public string EvChargeLimitEntity { get; init; } = "number.garage_ev3_ac_charging_limit";
    public string EvPriorityEntity { get; init; } = "input_select.ev_charge_priority";
    public string EvPluggedInEntity { get; init; } = "binary_sensor.garage_ev3_ev_battery_plug";
    public string ExportPriceEntity { get; init; } = "input_number.export_price";
    public string ExportStopSocEntity { get; init; } = "input_number.export_stop_soc";
    public string ExportPowerLimitEntity { get; init; } = "input_number.export_power_limit";
    public string ImportPriceEntity { get; init; } = "input_number.import_price";
    public string ImportStopSocEntity { get; init; } = "input_number.import_stop_soc";
    public string ImportPowerLimitEntity { get; init; } = "input_number.import_power_limit";

    /// <summary>The built-in defaults, keyed by the <c>HomeAssistant:</c> setting name.</summary>
    public static IReadOnlyDictionary<string, string> Defaults { get; } = Properties(new EntityMap());

    public static EntityMap From(IConfiguration config)
    {
        var d = new EntityMap();
        string E(string key, string fallback) => config["HomeAssistant:" + key] ?? fallback;
        return new EntityMap
        {
            BatterySocEntity = E(nameof(BatterySocEntity), d.BatterySocEntity),
            BatteryPowerEntity = E(nameof(BatteryPowerEntity), d.BatteryPowerEntity),
            GridPowerEntity = E(nameof(GridPowerEntity), d.GridPowerEntity),
            HomePowerEntity = E(nameof(HomePowerEntity), d.HomePowerEntity),
            SolarPowerEntity = E(nameof(SolarPowerEntity), d.SolarPowerEntity),
            GridStatusEntity = E(nameof(GridStatusEntity), d.GridStatusEntity),
            FeedInPriceEntity = E(nameof(FeedInPriceEntity), d.FeedInPriceEntity),
            GeneralPriceEntity = E(nameof(GeneralPriceEntity), d.GeneralPriceEntity),
            SolarForecastEntity = E(nameof(SolarForecastEntity), d.SolarForecastEntity),
            SolarForecastRemainingEntity = E(nameof(SolarForecastRemainingEntity), d.SolarForecastRemainingEntity),
            SolarForecastTomorrowEntity = E(nameof(SolarForecastTomorrowEntity), d.SolarForecastTomorrowEntity),
            WeatherEntity = E(nameof(WeatherEntity), d.WeatherEntity),
            HotWaterTankTempEntity = E(nameof(HotWaterTankTempEntity), d.HotWaterTankTempEntity),
            HotWaterModeEntity = E(nameof(HotWaterModeEntity), d.HotWaterModeEntity),
            MasterSwitchEntity = E(nameof(MasterSwitchEntity), d.MasterSwitchEntity),
            DecisionSensorEntity = E(nameof(DecisionSensorEntity), d.DecisionSensorEntity),
            ForceChargeEntity = E(nameof(ForceChargeEntity), d.ForceChargeEntity),
            ForceChargeTargetEntity = E(nameof(ForceChargeTargetEntity), d.ForceChargeTargetEntity),
            CheapImportPriceEntity = E(nameof(CheapImportPriceEntity), d.CheapImportPriceEntity),
            StretchImportPriceEntity = E(nameof(StretchImportPriceEntity), d.StretchImportPriceEntity),
            ConserveAt6amEntity = E(nameof(ConserveAt6amEntity), d.ConserveAt6amEntity),
            ExportSocHysteresisEntity = E(nameof(ExportSocHysteresisEntity), d.ExportSocHysteresisEntity),
            ImportSocHysteresisEntity = E(nameof(ImportSocHysteresisEntity), d.ImportSocHysteresisEntity),
            ExportPriceHysteresisEntity = E(nameof(ExportPriceHysteresisEntity), d.ExportPriceHysteresisEntity),
            ImportPriceHysteresisEntity = E(nameof(ImportPriceHysteresisEntity), d.ImportPriceHysteresisEntity),
            EvPowerEntity = E(nameof(EvPowerEntity), d.EvPowerEntity),
            EvGrabThresholdEntity = E(nameof(EvGrabThresholdEntity), d.EvGrabThresholdEntity),
            EvSocEntity = E(nameof(EvSocEntity), d.EvSocEntity),
            EvChargeLimitEntity = E(nameof(EvChargeLimitEntity), d.EvChargeLimitEntity),
            EvPriorityEntity = E(nameof(EvPriorityEntity), d.EvPriorityEntity),
            EvPluggedInEntity = E(nameof(EvPluggedInEntity), d.EvPluggedInEntity),
            ExportPriceEntity = E(nameof(ExportPriceEntity), d.ExportPriceEntity),
            ExportStopSocEntity = E(nameof(ExportStopSocEntity), d.ExportStopSocEntity),
            ExportPowerLimitEntity = E(nameof(ExportPowerLimitEntity), d.ExportPowerLimitEntity),
            ImportPriceEntity = E(nameof(ImportPriceEntity), d.ImportPriceEntity),
            ImportStopSocEntity = E(nameof(ImportStopSocEntity), d.ImportStopSocEntity),
            ImportPowerLimitEntity = E(nameof(ImportPowerLimitEntity), d.ImportPowerLimitEntity)
        };
    }

    private static IReadOnlyDictionary<string, string> Properties(EntityMap map) =>
        typeof(EntityMap).GetProperties().Where(p => p.PropertyType == typeof(string) && p.Name.EndsWith("Entity"))
            .ToDictionary(p => p.Name, p => (string)p.GetValue(map)!);
}
