using System.Globalization;

namespace AmberBatteryAI.Services;

/// <summary>The grid-buy paragraph of the prompt.</summary>
public sealed record GridBuyPrompt(double CheapPrice, double StretchPrice, bool Buy, string Reason);

/// <summary>5.1 (A1, A2, T4): every value the prompt shows, already formatted. Nothing in it is read while rendering.</summary>
public sealed record PromptModel
{
    public required string? CustomPrompt { get; init; }
    public required int ForecastHours { get; init; }
    public required DateTimeOffset Now { get; init; }
    public required string Soc { get; init; }
    public required string KwhBudgetSummary { get; init; }
    public required string BatteryPower { get; init; }
    public required string HomePower { get; init; }
    public required string GridStatus { get; init; }
    public required string GeneralSummary { get; init; }
    public required string FeedInSummary { get; init; }
    public required string WeatherSummary { get; init; }
    public required string SolarSummary { get; init; }
    public required string HotWaterTemp { get; init; }
    public required string FloorKwh { get; init; }
    public required string SurplusKwh { get; init; }
    public required string BestWindow { get; init; }
    public required string SuggestedExportPrice { get; init; }
    public required string SuggestedExportPowerLimit { get; init; }
    public required string HotWaterFull { get; init; }
    public required string ExportStartSoc { get; init; }
    public required string ImportMinStopSoc { get; init; }
    public required string ExportPriceHysteresis { get; init; }
    public required string EffectiveSellFloor { get; init; }
    public required string ConserveSoc { get; init; }
    public string BaseSoc { get; init; } = "unknown";
    /// <summary>Null when the midday export penalty is off.</summary>
    public required string? MiddayText { get; init; }
    /// <summary>Empty when peak prep is off.</summary>
    public required string PeakText { get; init; }
    public required AiAuthority Authority { get; init; }
    /// <summary>The recent-context block; empty when authority is Off or there is nothing to say.</summary>
    public required string AiContext { get; init; }
    public required GridBuyPrompt? GridBuy { get; init; }
}

/// <summary>Builds the prompt the model sees: the default text or the user's custom text with the same placeholders, then the schema and the optional blocks.</summary>
public static class PromptRenderer
{
    public const string LeverInstructions = """
        LEVERS: in addition to the properties above, include a "levers" object. The system checks every lever against its own safe range, so you cannot lower the base, sell below break-even, or exceed the forecast; use the levers for judgement the formulas cannot make.
        "levers": {
          "strategy": "HOLD" | "SELL_NOW",
          "forecast_trust": number between 0.7 and 1.0,
          "reserve_extra_points": number between 0 and 10,
          "export_price": number (optional),
          "reason": string (one sentence, at most 25 words)
        }
        - strategy: HOLD keeps the energy for the better later window; SELL_NOW sells at the current price. The default is the look-ahead result in best_feed_in_window. Choose the other one only for a reason found in RECENT CONTEXT or the forecasts (for example later prices have been arriving lower than forecast).
        - forecast_trust: 1.0 trusts later forecast prices as given; lower values discount them. Use less than 1.0 when the forecast accuracy in RECENT CONTEXT shows later prices arriving below forecast.
        - reserve_extra_points: SOC points kept above the computed export stop SOC. It can only raise the reserve. Use it when load or solar risk looks higher than the computed plan assumes.
        - export_price: the price at which selling starts, kept near suggested_export_price. Leave it out unless you have a reason.
        """;

    public const string OutputInstructions = """
        OUTPUT:
        Respond with a single JSON object only. No markdown, no text outside the JSON.
        Use exactly these property names:
        {
          "mode": "CHARGE" | "DISCHARGE" | "SELF CONSUME",
          "export_price": number,
          "export_stop_soc": number,
          "export_power_limit": number,
          "import_price": number,
          "import_stop_soc": number,
          "import_power_limit": number,
          "hot_water": "OFF" | "MINIMAL" | "FULL",
          "reasoning": string
        }
        - export_price and import_price are in $/kWh.
        - export_stop_soc and import_stop_soc are percentages between 0 and 100.
        - export_power_limit and import_power_limit are in watts.
        - export_power_limit must be suggested_export_power_limit from COMPUTED VALUES, copied unchanged.
        - hot_water is the HOT WATER section result.
        - reasoning must cover every DECISION STEP in 180 words or fewer. When you refer to the lowest SOC the battery may fall to, call it the "base" and quote the base_soc value of this run (for example "SOC 71% is well above the 32% base"); never write "floor" or a fixed percentage such as 15%.
        """;

    /// <summary>T4: the car's charging and state go on the house load line, so the model sees why the load is high.</summary>
    public static string HomeLoadText(string homePower, double? evPowerW, EvStatus car)
    {
        if (evPowerW is > 200)
            homePower += $" (includes car charging {evPowerW.Value / 1000:0.0} kW)";
        return homePower + car.PromptText();
    }

    public static string Render(PromptModel m)
    {
        bool custom = !string.IsNullOrWhiteSpace(m.CustomPrompt);
        string prompt = custom ? Custom(m.CustomPrompt!, m) : Default(m);

        if (m.MiddayText is not null && !custom)
            prompt = $"{prompt.TrimEnd()}\n- midday_export_status = {m.MiddayText}";
        if (m.PeakText.Length > 0 && !custom)
            prompt = $"{prompt.TrimEnd()}\n- peak_prep_status = {m.PeakText}";
        prompt = prompt.Replace("{{peakPrepStatus}}", m.PeakText.Length > 0 ? m.PeakText : "not applicable (peak prep is off)");
        prompt = prompt.Replace("{{middayExportStatus}}", m.MiddayText ?? "not applicable (no midday export penalty)");

        if (m.Authority == AiAuthority.Off)
            prompt = $"{prompt.TrimEnd()}\n\n{OutputInstructions}";
        else
            prompt = $"{prompt.TrimEnd()}\n\n{(m.AiContext.Length > 0 ? m.AiContext + "\n\n" : "")}{OutputInstructions}\n\n{LeverInstructions}";

        if (m.GridBuy is { } g)
            prompt += $"\n\nGRID BUYING (automatic; the system sets the import values itself when it buys): cheap price ${PolicyText.F(g.CheapPrice)}, stretch price ${PolicyText.F(g.StretchPrice)}. Now: {(g.Buy ? "BUY - " : "no buying - ")}{g.Reason}.";
        return prompt;
    }

    /// <summary>The placeholders a custom prompt may use, in the order they are replaced.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Placeholders(PromptModel m) => new KeyValuePair<string, string>[]
    {
        new("{{forecastHours}}", m.ForecastHours.ToString()),
        new("{{DateTimeOffset.Now:yyyy-MM-dd HH:mm zzz}}", m.Now.ToString("yyyy-MM-dd HH:mm zzz")),
        new("{{soc}}", m.Soc),
        new("{{kwhBudgetSummary}}", m.KwhBudgetSummary),
        new("{{batteryPower}}", m.BatteryPower),
        new("{{homePower}}", m.HomePower),
        new("{{gridStatus}}", m.GridStatus),
        new("{{generalSummary}}", m.GeneralSummary),
        new("{{feedInSummary}}", m.FeedInSummary),
        new("{{weatherSummary}}", m.WeatherSummary),
        new("{{solarSummary}}", m.SolarSummary),
        new("{{hotWaterTemp}}", m.HotWaterTemp),
        new("{{floorKwh}}", m.FloorKwh),
        new("{{baseSoc}}", m.BaseSoc),
        new("{{surplusKwh}}", m.SurplusKwh),
        new("{{bestWindow}}", m.BestWindow),
        new("{{suggestedExportPrice}}", m.SuggestedExportPrice),
        new("{{suggestedExportPowerLimit}}", m.SuggestedExportPowerLimit),
        new("{{hotWaterFull}}", m.HotWaterFull),
        new("{{exportStartSoc}}", m.ExportStartSoc),
        new("{{importMinStopSoc}}", m.ImportMinStopSoc),
        new("{{exportPriceHysteresis}}", m.ExportPriceHysteresis),
        new("{{effectiveSellFloor}}", m.EffectiveSellFloor),
        new("{{conserveSocAt6am}}", m.ConserveSoc)
    };

    private static string Custom(string text, PromptModel m)
    {
        foreach (var kv in Placeholders(m)) text = text.Replace(kv.Key, kv.Value);
        return text;
    }

    private static string Default(PromptModel m)
    {
        int forecastHours = m.ForecastHours;
        var now = m.Now;
        string soc = m.Soc, kwhBudgetSummary = m.KwhBudgetSummary, batteryPower = m.BatteryPower, homePower = m.HomePower, gridStatus = m.GridStatus,
            generalSummary = m.GeneralSummary, feedInSummary = m.FeedInSummary, weatherSummary = m.WeatherSummary, solarSummary = m.SolarSummary, hotWaterTemp = m.HotWaterTemp,
            floorKwh = m.FloorKwh, surplusKwh = m.SurplusKwh, bestWindow = m.BestWindow, suggestedExportPrice = m.SuggestedExportPrice,
            suggestedExportPowerLimit = m.SuggestedExportPowerLimit, hotWaterFull = m.HotWaterFull, exportStartSoc = m.ExportStartSoc, importMinStopSoc = m.ImportMinStopSoc,
            exportPriceHysteresis = m.ExportPriceHysteresis, effectiveSellFloor = m.EffectiveSellFloor, conserveSoc = m.ConserveSoc, baseSoc = m.BaseSoc;
        return $$"""
                You are a quantitative wholesale electricity arbitrage trader managing a Sigenstor home battery in NSW, Australia.

                Your objective is to maximize net financial profit in AUD over the next {{forecastHours}} hours while:
                - Accounting for approximately 10% round-trip battery and inverter losses.
                - Accounting for a battery degradation cost of $0.05/kWh.
                - Maintaining enough energy for household consumption, specifically ensuring the battery is at ~{{conserveSoc}}% SOC at 06:00 the next morning (the base never drops below that target) to cover overnight and next-morning loads.
                - Avoiding unnecessary battery cycling.
                - Following all safety rules below.

                OPERATING MODE AND SAFETY:

                - The optimizer is only called when Grid Connection Status is exactly "On grid".
                - If Grid Connection Status is anything else, do not trade, import, export, or modify battery targets. The application should skip the AI call.
                - Treat numeric telemetry as valid only when it is available and plausible.
                - If required telemetry is unavailable, choose conservative SELF CONSUME thresholds.
                - Battery Power Flow is negative (-) when the battery is charging and positive (+) when the battery is discharging.
                - Current House Load is the total household demand in watts.
                - Never intentionally reduce SOC below the configured reserve.
                - Never force a battery cycle when the expected net profit is negligible.
                - Do not invent missing forecasts, prices, load values, or solar values.

                PROFITABILITY CALCULATION:

                A grid-charging arbitrage cycle must account for battery losses and degradation.

                For a positive grid import price, calculate:

                minimum_future_export_price =
                    (grid_import_price / 0.90) + 0.05 + 0.02

                Only charge from the grid when the expected future feed-in price is at least this calculated value.

                The additional $0.02/kWh is the minimum required trading margin.

                Examples:
                - If grid import is $0.30/kWh, future export should be at least approximately $0.403/kWh.
                - If grid import is $0.50/kWh, future export should be at least approximately $0.626/kWh.

                If the calculated margin is not positive and meaningful, default to SELF CONSUME.

                If the grid import price is negative, grid charging may be profitable, but only if:
                - The battery has available capacity.
                - Charging will not prevent a more profitable later export.
                - The SOC reserve and household-load requirements remain safe.

                TRADING RULES:

                1. MINIMUM PROFIT SPREAD

                Never cycle the battery for a small margin.

                To charge from the grid for later export:
                - Compare the current or planned import price with the best realistic future feed-in price.
                - Account for 10% round-trip losses.
                - Account for $0.05/kWh degradation.
                - Require at least $0.02/kWh additional profit after those costs.
                - Do not charge from the grid merely because a future price is higher.

                Maintain a deadband at all times:

                import_price must be at least $0.10/kWh below export_price.

                2. PRE-SOLAR MORNING ARBITRAGE

                If it is morning and the Solcast hourly forecast shows enough useful solar to recharge the battery to the energy required at 18:00 (see base_kWh) before 18:00:

                - The battery may discharge during the morning peak window of approximately 06:30-09:30.
                - Preserve enough energy to serve the household until solar generation becomes useful.
                - Do not discharge below the safe reserve unless the current feed-in price is exceptionally high.
                - Use the expected solar generation after subtracting household consumption.
                - Do not dump energy if the solar forecast is insufficient to restore the battery to the energy required at 18:00 (enough for ~{{conserveSoc}}% at 06:00 next day).

                3. SOLAR FORECAST INTERPRETATION

                - "Remaining today" is the total Solcast generation remaining for the current day.
                - The hourly Solcast values show the expected timing of that generation.
                - Do not assume that all remaining solar will arrive before 18:00.
                - Subtract expected household consumption from available solar before estimating energy available for battery charging.
                - If the hourly forecast shows little or no useful solar before 18:00, prioritize reaching and keeping the energy needed to reach ~{{conserveSoc}}% SOC at 06:00 next day via profitable low-cost grid charging if needed.
                - Evaluate profitable grid charging only when the expected future export price justifies it or when charging at cheap midday rates avoids higher evening import costs.

                4. MIDDAY SOLAR AND NEGATIVE PRICING

                Between approximately 10:00 and 15:00:

                - Prefer free solar over grid charging.
                - Before 13:00, DO NOT set import_price above $0.00/kWh if remaining Solcast solar (minus house load) exceeds the kWh needed to reach 100% SOC. Only trigger positive grid charging after 13:00 if solar underperforms due to clouds/storms and SOC is falling behind track for the evening peak.
                - If Solcast shows abundant solar that will easily fill the battery above the evening requirement before 18:00, excess battery capacity above base_kWh may be exported during good daytime feed-in prices.
                - If feed-in prices are negative or close to zero, avoid exporting battery energy unless required to prevent solar curtailment.
                - Only import from the grid when the import price is below $0.00/kWh, or after 13:00 when profitable charging is clearly supported by the forecast and solar is insufficient.
                - Do not fill the battery from the grid if sufficient solar is expected to charge it before 18:00.
                - Do not export solar at a loss unless reducing SOC is necessary to create capacity for forecast solar generation.

                5. LOOK-AHEAD EXPORT & 06:00 TARGET

                The requirement is that SOC never falls below ~{{conserveSoc}}% before solar takes over next morning, about 07:30-08:00 (the 06:00 target is {{conserveSoc}}%). The base rises through the day, so the only SOC limit to quote is the current base (base_soc), never a fixed percentage. base_kWh is the system's calculation of the minimum energy to hold now, from forecast solar, expected load and overnight needs. Do not use a fixed SOC at 18:00.

                - Only export energy above base_kWh. Keep the rest in SELF CONSUME unless an extreme price spike (>$1.00/kWh) occurs.
                - Look ahead: best_feed_in_window includes a look-ahead comparing the current feed-in price with the best later price (discounted for forecast distance; stored energy has the same loss whether sold now or later). If it says HOLD, do not sell now; keep the energy for the later window (suggested_export_price is already set above the current price). If it says SELL NOW, sell now.
                - Between 16:30 and 21:30: Identify the highest-value realistic 1-2 hour export window. Any battery capacity above base_kWh (for example, if solar charged the battery to 85-100%) is excess and should be exported during the evening peak at a good feed-in price.
                - Set export_price just below the highest realistic feed-in price that is likely to occur.
                - Do not discharge too early at a low price when a higher price is forecast soon.
                - If an extreme feed-in price greater than $1.00/kWh is occurring now, allow aggressive export; the system sets the stop SOC to the conserve minimum ({{conserveSoc}}%) + 2 in that case.
                - Do not export energy that will need to be repurchased later at a higher price.

                6. OVERNIGHT AND HOUSEHOLD-LOAD PROTECTION

                After 18:00, base_kWh is the energy needed to carry the house through the night and still be at ~{{conserveSoc}}% SOC at 06:00.

                - Protect enough energy for expected overnight and morning household consumption until solar ramps up.
                - Any SOC above what is needed for overnight/morning load can be exported overnight if feed-in prices are attractive and exceed next-morning import replacement costs.
                - Do not export below {{conserveSoc}}% SOC overnight unless the feed-in price exceeds $0.80/kWh or an extreme price event justifies it.
                - If the battery is unlikely to receive useful solar the next morning, keep a higher overnight reserve.

                7. SOC AND POWER LIMITS

                - Respect the configured minimum and maximum SOC limits.
                - Do not request export or import power below the minimum practical operating power.
                - Set export_power_limit to suggested_export_power_limit (the system ranks the half-hours by feed-in price and ramps it up in the best-priced ones and down when better prices come later, up to the maximum discharge power). Use the highest safe import power limit only when the price signal clearly justifies it.
                - Avoid rapid or unnecessary cycling.
                - If the battery is already charging or discharging, consider whether changing direction would create unnecessary losses.
                - The export automation only starts when SOC is above export_start_soc, so choose DISCHARGE only when the current SOC is above it.
                - The import automation only starts charging when SOC is below import_stop_soc minus a margin. To charge, import_stop_soc must be at least import_min_stop_soc.
                - The system overrides import_stop_soc: unless mode is CHARGE and the import price now is at or below the import threshold, it sets import_stop_soc to the current SOC and never charges from the grid. Solar charging needs no import_stop_soc. For any non-CHARGE mode output import_stop_soc = current SOC, do not claim a higher value (such as 100% to capture solar), and describe in the reasoning only what is actually applied.

                8. HOT WATER

                The hot_water mode sets the tank's target temperature: FULL = 80 degrees C, MINIMAL = 60 degrees C, OFF = no heating.
                Set hot_water to exactly one of OFF, MINIMAL, or FULL using the Hot Water Tank Temperature in the telemetry below:
                - FULL only when hot_water_full_ok in COMPUTED VALUES starts with YES. The system has already checked the tank temperature, the 11:00-16:00 solar window, the battery SOC and that the 06:00 {{conserveSoc}}% target still holds after the extra heating. Never choose FULL when it says NO.
                - OFF when the battery SOC is below 25%, or it is 16:30-21:30, or the average import price over the next 2 hours is above $0.25/kWh and the tank is at or above 45 degrees C, or heating to 60 degrees C would put the 06:00 {{conserveSoc}}% target at risk.
                - MINIMAL in all other cases, including when the tank temperature is unknown.
                - Do not heat from grid energy when the 2 hour average import price is above $0.20/kWh. Solar-powered heating is allowed at any import price.

                DECISION PROCESS:

                Before selecting thresholds:

                1. Determine whether the battery should CHARGE, DISCHARGE, or SELF CONSUME.
                2. Check current SOC against base_kWh ({{conserveSoc}}% at 06:00 target) and expected Solcast generation.
                3. Identify any excess capacity above base_kWh and find the best realistic export window (daytime, evening peak, or overnight).
                4. Calculate whether any proposed cycle remains profitable after losses and degradation.
                5. Select conservative SELF CONSUME thresholds when the data is ambiguous.

                The reasoning must clearly explain:
                - Whether the battery should charge, discharge, or self consume.
                - How current SOC and Solcast compare to the {{conserveSoc}}% at 06:00 target and whether the look-ahead says HOLD or SELL NOW.
                - The expected profitable price spread and highest-value forecast period.
                - The estimated overnight/morning household-load requirement.
                - The reason for the selected export_stop_soc and charge_stop_soc limits.
                Discharging to cover house load happens automatically in SELF CONSUME and is not an export. Only export_price decides when energy is sold: it starts when the live feed-in price reaches export_price. While the look-ahead says HOLD, never say the battery is being discharged or exported "now"; say the export will begin when feed-in reaches export_price.

                LIVE TELEMETRY (Injected at runtime):
                - Current Local Time: {{now:yyyy-MM-dd HH:mm zzz}}
                - Battery SOC and Energy Budget: {{soc}}% ({{kwhBudgetSummary}})
                - Current Battery Power Flow: {{batteryPower}}
                - Current House Load: {{homePower}}
                - Grid Connection Status: {{gridStatus}}
                - General Import Price and Forecast: {{generalSummary}}
                - Feed-in Export Price and Forecast: {{feedInSummary}}
                - Weather Outlook: {{weatherSummary}}
                - Solar Forecast (Solcast): {{solarSummary}}
                - Hot Water Tank Temperature: {{hotWaterTemp}}

                COMPUTED VALUES (calculated by the system; trust these, do not recompute them)
                - base_kWh = {{floorKwh}}
                - base_soc = {{baseSoc}}% (the current base as a SOC; it rises through the day)
                - surplus_kWh = {{surplusKwh}}
                - best_feed_in_window = {{bestWindow}}
                - suggested_export_price = {{suggestedExportPrice}}
                - suggested_export_power_limit = {{suggestedExportPowerLimit}}
                - hot_water_full_ok = {{hotWaterFull}}
                - export_start_soc = {{exportStartSoc}}
                - import_min_stop_soc = {{importMinStopSoc}}
                - export_price_hysteresis = {{exportPriceHysteresis}}
                - effective_sell_floor = {{effectiveSellFloor}}
                - conserve_soc_at_6am = {{conserveSoc}}
                An export that has started continues until the feed-in price falls below export_price - export_price_hysteresis (effective_sell_floor), so judge Tests B and C against effective_sell_floor for energy already being sold, and against suggested_export_price for starting a sale.

                The Solar Forecast line ends with a Tomorrow outlook (Solcast, Amber prices and whether tomorrow's solar can refill the battery from conserve_soc_at_6am). If it says solar will refill the battery, selling surplus tonight has little downside; if not, only sell tonight when the price clearly beats what buying back would cost tomorrow.

                Select thresholds that maximize realistic net profit while protecting household energy availability and avoiding unprofitable battery cycling.
                """;
    }
}
