using System.Net.Http.Headers;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using AmberBatteryAI.Models;

namespace AmberBatteryAI.Services;

public class BatteryOptimizerWorker(
    IHttpClientFactory httpClientFactory,
    IConfiguration config,
    OptimizerState state,
    DecisionHistoryService history,
    TelemetryReader telemetry,
    TelemetryHistoryService telemetryHistory,
    DayProjectionService projection,
    EvGrabService evGrab,
    ILogger<BatteryOptimizerWorker> logger,
    TimeProvider clock,
    IAiAdvisor ai) : BackgroundService
{
    private EntityMap Entities => EntityMap.From(config);
    private DateTime LocalNow => DateTime.SpecifyKind(clock.GetLocalNow().DateTime, DateTimeKind.Local);

    private const string DefaultAiModel = OpenAiCompatibleClient.DefaultModel;

    // The run in progress, kept so a failure part-way through can still be logged with its context.
    private DecisionLogEntry? _pending;

    private string BuildAiContext()
    {
        try
        {
            return AiContext.Build(clock.GetLocalNow(), history.Read(2), telemetryHistory.BuildDailyPnl(2), telemetryHistory.ReadBias(), telemetryHistory.Read(7));
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not build the recent context for the AI.");
            return "";
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        int intervalMinutes = config.GetValue("Optimizer:IntervalMinutes", 30);

        while (!stoppingToken.IsCancellationRequested)
        {
            state.SetRunning(true);
            try
            {
                logger.LogInformation("Starting AI battery optimization cycle...");
                await RunOptimizationCycleAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Error during optimization cycle.");
                state.RecordError(ex.Message);

                if (!stoppingToken.IsCancellationRequested)
                {
                    var failed = (_pending ?? new DecisionLogEntry { Timestamp = clock.GetLocalNow() }) with
                    {
                        Outcome = DecisionOutcome.Error,
                        Note = ex.Message
                    };
                    await RecordDecisionAsync(failed, stoppingToken);
                }
            }
            finally
            {
                state.SetRunning(false);
            }

            var nextRun = clock.GetUtcNow().AddMinutes(intervalMinutes);
            state.SetNextRun(nextRun);

            try
            {
                var delayToken = state.GetDelayToken(stoppingToken);
                await Task.Delay(TimeSpan.FromMinutes(intervalMinutes), delayToken);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogInformation("Immediate optimization run triggered from dashboard.");
            }
        }
    }

    private async Task RecordDecisionAsync(DecisionLogEntry entry, CancellationToken ct)
    {
        history.Append(entry);

        try
        {
            string entityId = Entities.DecisionSensorEntity;
            using var publishCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            publishCts.CancelAfter(TimeSpan.FromSeconds(15));
            await DecisionPublisher.PublishAsync(CreateHaClient(), entityId, entry, publishCts.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not publish the AI decision to Home Assistant history.");
        }
    }

    private async Task<bool> IsMasterSwitchOffAsync(HttpClient client, string entityId, CancellationToken ct)
    {
        try
        {
            return string.Equals((await new HomeAssistantClient(client, logger).GetStateAsync(entityId, ct)).Trim(), "off", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read master switch {Entity}; treating it as on.", entityId);
            return false;
        }
    }

    private const double DefaultExportPriceHysteresis = 0.02;

    // "1.2 kW" or "850 W" as watts; null when unavailable.
    private static double? ParseWatts(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Trim().Split(' ');
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v)) return null;
        return parts.Length > 1 && parts[1].Equals("kW", StringComparison.OrdinalIgnoreCase) ? v * 1000 : v;
    }

    private static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private async Task RunOptimizationCycleAsync(CancellationToken ct)
    {
        var (trigger, triggerReason) = state.ConsumeTrigger();
        var entry = new DecisionLogEntry { Timestamp = clock.GetLocalNow(), Model = config["AiProvider:Model"] ?? DefaultAiModel, Trigger = trigger, TriggerReason = triggerReason };
        _pending = entry;

        var haClient = CreateHaClient();
            IHomeAssistantClient ha = new HomeAssistantClient(haClient, logger);

        // Master switch: when the helper is off nothing is read, decided or written. A missing helper counts as on.
        string masterSwitchEntity = Entities.MasterSwitchEntity;
        var source = new SnapshotSource(config, telemetry, telemetryHistory, evGrab, clock, logger);
        if (await source.IsMasterSwitchOffAsync(ha, ct))
        {
            logger.LogInformation("Skipping optimization: {Entity} is off.", masterSwitchEntity);
            await evGrab.RestoreAsync(ha, ct);
            history.Append(entry with { Outcome = DecisionOutcome.Skipped, Note = $"{masterSwitchEntity} is off; optimizer idle, settings left unchanged." });
            return;
        }

        var snap = await source.ReadAsync(ha, ct);
        double conservePercent = snap.ConservePercent;
        int forecastHours = snap.Settings.ForecastHours;

        string socEntity = Entities.BatterySocEntity;
        string batteryPowerEntity = Entities.BatteryPowerEntity;
        string homePowerEntity = Entities.HomePowerEntity;
        string gridStatusEntity = Entities.GridStatusEntity;
        double batteryCapacityKwh = snap.Settings.BatteryCapacityKwh;

        string generalEntity = Entities.GeneralPriceEntity;
        string feedInEntity = Entities.FeedInPriceEntity;
        string weatherEntity = Entities.WeatherEntity;
        string solarEntity = Entities.SolarForecastEntity;
        string remainingSolarEntity = Entities.SolarForecastRemainingEntity;
        string hotWaterTankEntity = Entities.HotWaterTankTempEntity;
        string hotWaterModeEntity = Entities.HotWaterModeEntity;

        var soc = snap.Soc;
        var batteryPower = snap.BatteryPower;
        var homePower = snap.HomePower;
        var hotWaterTemp = snap.HotWaterTemp;
        var gridStatus = snap.GridStatus;
        state.SetGridStatus(gridStatus);
        var telemetrySample = snap.Telemetry;

        if (!snap.OnGrid)
        {
            logger.LogInformation(
                "Skipping AI optimization because grid status is {GridStatus}.",
                gridStatus);

            await RecordDecisionAsync(entry with
            {
                Outcome = DecisionOutcome.Skipped,
                Note = $"Grid status is '{gridStatus}', not 'On grid'; settings left unchanged.",
                Telemetry = telemetrySample,
                Inputs = new DecisionInputs
                {
                    Soc = soc,
                    BatteryPower = batteryPower,
                    HomePower = homePower,
                    HotWaterTemp = hotWaterTemp,
                    GridStatus = gridStatus
                }
            }, ct);
            return;
        }

        var inputs = await source.ReadInputsAsync(snap, ha, ct);
        var generalSeries = inputs.General;
        var feedInSeries = inputs.FeedIn;
        var generalSummary = generalSeries.Compact(clock.GetUtcNow(), forecastHours);
        var feedInSummary = feedInSeries.Compact(clock.GetUtcNow(), forecastHours);
        var weatherSummary = await GetCompactWeatherAsync(haClient, weatherEntity, forecastHours, logger, ct);

        var solcast = inputs.Solcast;
        if ((solcast.TodayError ?? solcast.RemainingError) is { } solcastError)
            logger.LogWarning(solcastError, "Failed to fetch Solcast forecast for {ForecastEntity} / {RemainingEntity}", solarEntity, remainingSolarEntity);
        string solarSummary = solcast.Compact(clock.GetUtcNow(), forecastHours);

        string kwhBudgetSummary = "Unknown";
        if (double.TryParse(soc, NumberStyles.Float, CultureInfo.InvariantCulture, out double socPct))
        {
            double storedKwh = Math.Round((socPct / 100.0) * batteryCapacityKwh, 2);
            double neededToFullKwh = Math.Round(batteryCapacityKwh - storedKwh, 2);
            double hardFloorPct = SocPlanner.EffectiveHardFloorPercent(conservePercent);
            double reserve20Kwh = Math.Round(batteryCapacityKwh * hardFloorPct / 100, 2);
            double usableAboveReserveKwh = Math.Max(0, Math.Round(storedKwh - reserve20Kwh, 2));

            kwhBudgetSummary = $"{storedKwh} kWh stored of {batteryCapacityKwh} kWh total ({usableAboveReserveKwh} kWh usable above {SocPlanner.N(hardFloorPct)}% floor; {neededToFullKwh} kWh needed to reach 100%)";
        }

        double avgLoadKw = inputs.Load.AvgLoadKw;
        double remainingSolarKwh = solcast.RemainingKwh;
        if (solcast.RemainingError is { } remainingError)
            logger.LogWarning(remainingError, "Could not read remaining solar for floor calculation; assuming 0 kWh.");

        string currentImportState = inputs.CurrentImportState;

        double solarConfidence = snap.Settings.SolarConfidence;
        if (solcast.TodayError is not null)
            logger.LogWarning(solcast.TodayError, "Could not read the hourly solar forecast; using the lump-sum floor.");
        // Tomorrow's forecast tells when solar takes over from the battery in the morning; without it a default hour is used.
        if (solcast.TomorrowError is not null)
            logger.LogInformation("Could not read {Entity}; the morning solar start uses the default hour.", Entities.SolarForecastTomorrowEntity);
        var solarSlots = solcast.AllSlots();
        double morningSolarStartHour = Math.Clamp(config.GetValue("Optimizer:MorningSolarStartHour", SocPlanner.DefaultMorningSolarStartHour), 6, 10);
        double morningLoadKw = inputs.Load.MorningLoadKw;
        string measuredLoadText = inputs.Load.MeasuredText;
        double stopMarginPoints = Math.Clamp(config.GetValue("Optimizer:ExportStopMarginPoints", 2.0), 0, 10);
        var forecastBias = inputs.ForecastBias;

        var tomorrowFeedIn = OutlookPoints(feedInSeries);
        var tomorrowImport = OutlookPoints(generalSeries);
        var tomorrowOutlook = TomorrowOutlook.Build(LocalNow, solarSlots, tomorrowFeedIn, tomorrowImport, DaytimeLoadKw, batteryCapacityKwh, conservePercent, solarConfidence);
        solarSummary += " | " + tomorrowOutlook.Text;

        var car = inputs.Car;
        var solarDelivery = config.GetValue("Optimizer:HotWaterSolarScaling", true)
            ? SolarDelivery.Compute(telemetryHistory.Read(1), solarSlots, LocalNow)
            : new SolarDelivery.Result(1, 0, 0, false);
        bool hotWaterIsFull = inputs.HotWaterIsFull;
        double maxExportWatts = config.GetValue("Optimizer:MaxExportPowerW", ExportPricePlanner.DefaultMaxExportWatts);
        double exportPowerKw = maxExportWatts / 1000.0;

        // The export and import automations use a gap between their start and stop SOC; the add-on reads those gaps.
        double exportSocHysteresis = inputs.Helpers.ExportSocHysteresis;
        double importSocHysteresis = inputs.Helpers.ImportSocHysteresis;

        double exportPriceHysteresis = inputs.Helpers.ExportPriceHysteresis;
        double importPriceHysteresis = inputs.Helpers.ImportPriceHysteresis;
        // The cheap and stretch buy prices: the add-on options, or helpers of the same name when they exist (no restart needed to change them).
        double cheapImportPrice = inputs.Helpers.CheapImportPrice;
        double stretchImportPrice = inputs.Helpers.StretchImportPrice;
        double? homeLoadWatts = telemetrySample.HomePowerW ?? ParseWatts(homePower);
        homePower = PromptRenderer.HomeLoadText(homePower, telemetrySample.EvPowerW, car);

        var peakSettings = PeakPrep.Settings.From(config);
        var peak = PeakPrep.Find(LocalNow, peakSettings, tomorrowFeedIn, forecastBias);
        var laterCutoff = RefillHorizon.Cutoff(LocalNow, tomorrowOutlook.SolarKwh > 0, solarSlots, avgLoadKw, DaytimeLoadKw, solarConfidence, morningSolarStartHour, morningLoadKw);
        // What tomorrow's solar cannot replace stays in the battery; everything else above the floor can be sold tonight.
        // Energy bought recently is not sold below its break-even price: keep it above the floor while the live price is lower.
        bool noLossSell = config.GetValue("Optimizer:NoLossSellEnabled", true);
        var boughtEnergy = noLossSell ? BoughtEnergy.Compute(telemetryHistory.Read(2), clock.GetLocalNow(), config.GetValue("Optimizer:NoLossSellHours", 8.0)) : null;
        var midday = MiddayExport.From(config);
        var middayStatus = MiddayExport.Assess(midday.Enabled ? telemetryHistory.BuildMiddayExportKwh(midday) : 0, midday, clock.GetLocalNow());
        var reserveInput = new ReserveInput(config.GetValue("Optimizer:RefillKeepEnabled", false), laterCutoff is not null,
            tomorrowOutlook.RoomKwh, tomorrowOutlook.NetSolarKwh, noLossSell, boughtEnergy, telemetrySample.FeedInPrice, ExportPricePlanner.ExtremeSpikeDollars);
        IReadOnlyList<ExportPricePlanner.Slot> feedInSlots;
        try { feedInSlots = feedInSeries.PlannerSlots(clock.GetUtcNow(), forecastHours).Select(s => new ExportPricePlanner.Slot(s.Time, s.Value)).ToList(); }
        catch { feedInSlots = null!; }
        double? buyNowPrice = SnapshotSource.ParseInvariant(currentImportState);
        bool lookAheadBuy = config.GetValue("Optimizer:LookAheadBuyEnabled", false);
        double maxImportPriceOpt = config.GetValue("Optimizer:MaxImportPrice", 0.25);
        double maxImportStopOpt = config.GetValue("Optimizer:MaxImportStopSoc", 100.0);
        double gridBuyPowerKw = config.GetValue("Optimizer:GridBuyPowerWatts", 5000.0) / 1000.0;
        double lookTolerance = config.GetValue("Optimizer:LookAheadBuyTolerance", 0.01);
        string forceEntity = Entities.ForceChargeEntity;
        bool forceOn = inputs.Helpers.ForceOn;

        var cycle = CyclePlanner.Plan(new CyclePlanInput
        {
            LocalNow = LocalNow, Now = clock.GetUtcNow(), LocalNowOffset = clock.GetLocalNow(), SocPercent = snap.SocPercent, CapacityKwh = batteryCapacityKwh,
            ConservePercent = conservePercent, Settings = snap.Settings, AvgLoadKw = avgLoadKw, MorningLoadKw = morningLoadKw, RemainingSolarKwh = remainingSolarKwh, SolarSlots = solarSlots,
            TankC = HotWaterInput.ParseTank(hotWaterTemp), ImportPrice = buyNowPrice,
            CarDraw = config.GetValue("Ev:HotWaterGuard", true) ? new HotWaterPlanner.CarDraw((telemetrySample.EvPowerW ?? 0) / 1000.0, car.NeedKwh, car.Plugged, car.Priority, config.GetValue("Ev:AssumedChargeKw", 3.7)) : null,
            Delivery = solarDelivery, HotWaterAlreadyFull = hotWaterIsFull,
            HotWaterKwhPerDegC = config.GetValue("Optimizer:HotWaterKwhPerDegC", 0.12), HotWaterMinSoc = config.GetValue("Optimizer:HotWaterFullMinSoc", 35.0), HotWaterMarginKwh = config.GetValue("Optimizer:HotWaterFullMarginKwh", 3.0),
            Reserve = reserveInput,
            FeedInSlots = feedInSlots, LiveFeedIn = feedInSeries.LivePrice, ExportPowerKw = exportPowerKw, ExportPriceHysteresis = exportPriceHysteresis, HomeLoadWatts = homeLoadWatts,
            MaxExportWatts = maxExportWatts, CoverHours = Math.Max(0.5, config.GetValue("Optimizer:IntervalMinutes", 30) / 60.0), Midday = midday, MiddayPenaltyActive = middayStatus.PenaltyActive,
            Peak = peak, LaterCutoff = laterCutoff, Bias = forecastBias, StopMarginPoints = stopMarginPoints,
            MinExportStopSoc = config.GetValue("Optimizer:MinExportStopSoc", 20.0), MaxExportStopSoc = config.GetValue("Optimizer:MaxExportStopSoc", 95.0),
            LookAheadBuyEnabled = lookAheadBuy, BuyPrices = tomorrowImport, CheapImportPrice = cheapImportPrice, StretchImportPrice = stretchImportPrice, MaxImportPrice = maxImportPriceOpt,
            MaxImportStopSoc = maxImportStopOpt, ImportSocHysteresis = importSocHysteresis, Car = car, EvPowerW = telemetrySample.EvPowerW, GridBuyPowerKw = gridBuyPowerKw,
            LookAheadTolerance = lookTolerance, PeakSettings = peakSettings, ForceOn = forceOn, ForceTarget = inputs.Helpers.ForceTarget,
            PreviousNextBuyWindow = state.NextBuyWindow, Zone = TimeZoneInfo.Local
        });
        var hotWaterFull = cycle.HotWater;
        var reservePlan = cycle.Reserve;
        var solarBudget = cycle.Solar;
        var floorResult = cycle.Floor;
        var exportStop = cycle.ExportStop;
        var gridDecision = cycle.GridBuy;
        var (floorKwh, surplusKwh, bestWindow, suggestedExportPrice, suggestedExportPowerLimit, lookAheadHold, leverEnvelope) =
            (cycle.Export.FloorKwh, cycle.Export.SurplusKwh, cycle.Export.BestWindow, cycle.Export.SuggestedPrice, cycle.Export.SuggestedPowerLimit, cycle.Export.Hold, cycle.Export.Envelope);
        double refillReserveKwh = reservePlan.TotalKwh;
        string keepNote = reservePlan.Note;        string exportPriceHysteresisText = F(exportPriceHysteresis);
        string effectiveSellFloorText = double.TryParse(suggestedExportPrice, NumberStyles.Float, CultureInfo.InvariantCulture, out double sugForFloor)
            ? ExportPricePlanner.EffectiveSellFloor(sugForFloor, exportPriceHysteresis).ToString("0.000", CultureInfo.InvariantCulture)
            : "unknown";

        bool floorParsed = floorResult.Known && floorResult.UsableForPlanning;
        double floorKwhValue = floorResult.Kwh ?? 0;
        double floorSoc = floorResult.FloorSoc;

        double plannedExportStopSoc = exportStop.Planned;
        string exportStartSocText = floorParsed
            ? SocPlanner.N(SocPlanner.ExportStartSoc(plannedExportStopSoc, exportSocHysteresis))
            : "unknown";
        double? importMinStopSoc = double.TryParse(soc, NumberStyles.Float, CultureInfo.InvariantCulture, out double socNow)
            ? SocPlanner.ImportMinStopSoc(socNow, importSocHysteresis)
            : null;
        string importMinStopSocText = importMinStopSoc is null ? "unknown" : SocPlanner.N(importMinStopSoc.Value);

        var gridBuyPlan = gridDecision.Plan;
        bool forceBuying = gridDecision.ForceBuying;
        if (gridDecision.NextWindowChanged) state.SetNextBuyWindow(gridDecision.NextWindow);
        string peakReason = gridDecision.PeakReason;
        string peakText = peakSettings.Enabled ? PeakPrep.StatusText(peakSettings, peak, LocalNow) + (peakReason.Length > 0 ? " | " + peakReason : "") : "";

        if (gridDecision.TurnOffForceSwitch)
        {
            // The target is reached: turn the switch off so a later dip does not charge again unasked.
            try { await ha.CallServiceAsync("input_boolean", "turn_off", new { entity_id = forceEntity }, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { logger.LogWarning(ex, "Could not turn {Entity} off.", forceEntity); }
        }

        bool gridBuyEnabled = cheapImportPrice > 0 || stretchImportPrice > 0 || forceOn || lookAheadBuy || (peakSettings.Usable && peakSettings.ResellEnabled);

        // max_import_price caps every purchase price; say so when it is lower than a price the user set.
        var cappedPrices = new List<string>();
        if (cheapImportPrice > maxImportPriceOpt) cappedPrices.Add($"cheap price ${F(cheapImportPrice)} is capped at max_import_price ${F(maxImportPriceOpt)}");
        if (stretchImportPrice > maxImportPriceOpt) cappedPrices.Add($"stretch price ${F(stretchImportPrice)} is capped at max_import_price ${F(maxImportPriceOpt)}");
        string capNote = cappedPrices.Count > 0 ? " (" + string.Join("; ", cappedPrices) + ")" : "";

        _pending = entry = entry with
        {
            Telemetry = telemetrySample,
            FeedInForecast = await telemetry.ReadFeedInForecastAsync(ha, forecastHours, ct),
            Inputs = new DecisionInputs
            {
                Soc = soc,
                BatteryPower = batteryPower,
                HomePower = homePower,
                HotWaterTemp = hotWaterTemp,
                GridStatus = gridStatus,
                RemainingSolarKwh = remainingSolarKwh,
                ImportPriceAndForecast = generalSummary,
                FeedInPriceAndForecast = feedInSummary,
                WeatherOutlook = weatherSummary,
                SolarForecast = solarSummary
            },
            Computed = new DecisionComputed
            {
                FloorKwh = floorKwh,
                SurplusKwh = surplusKwh,
                BestFeedInWindow = bestWindow,
                SuggestedExportPrice = suggestedExportPrice,
                SuggestedExportPowerLimit = suggestedExportPowerLimit,
                LookAheadHold = lookAheadHold,
                HotWaterFull = hotWaterFull.Text,
                ExportStartSoc = exportStartSocText,
                ImportMinStopSoc = importMinStopSocText,
                ExportSocHysteresis = exportSocHysteresis,
                ImportSocHysteresis = importSocHysteresis,
                AverageLoadKw = avgLoadKw,
                EvPowerW = telemetrySample.EvPowerW,
                EvSoc = car.SocPercent,
                EvLimit = car.LimitPercent,
                EvPluggedIn = car.Plugged,
                EvNeedKwh = car.NeedKwh,
                EvPriority = car.PriorityText,
                MiddayExport = middayStatus.Enabled ? middayStatus.Text : null,
                PeakPrep = peakText.Length > 0 ? peakText : null,
                MeasuredLoad = measuredLoadText.Length > 0 ? measuredLoadText : null,
                GridBuy = gridBuyEnabled ? (gridBuyPlan.Buy ? "BUY - " : "no - ") + gridBuyPlan.Reason + capNote : null
            }
        };

        var authority = AiAuthorityExtensions.Parse(config["Optimizer:AiAuthority"]);
        string prompt = PromptRenderer.Render(new PromptModel
        {
            CustomPrompt = state.GetCustomPrompt(),
            ForecastHours = forecastHours, Now = clock.GetLocalNow(), Soc = soc, KwhBudgetSummary = kwhBudgetSummary, BatteryPower = batteryPower, HomePower = homePower,
            GridStatus = gridStatus, GeneralSummary = generalSummary, FeedInSummary = feedInSummary, WeatherSummary = weatherSummary, SolarSummary = solarSummary,
            HotWaterTemp = hotWaterTemp, FloorKwh = floorKwh, SurplusKwh = surplusKwh, BestWindow = bestWindow, SuggestedExportPrice = suggestedExportPrice,
            SuggestedExportPowerLimit = suggestedExportPowerLimit, HotWaterFull = hotWaterFull.Text, ExportStartSoc = exportStartSocText, ImportMinStopSoc = importMinStopSocText,
            ExportPriceHysteresis = exportPriceHysteresisText, EffectiveSellFloor = effectiveSellFloorText, ConserveSoc = F(conservePercent),
            MiddayText = middayStatus.Enabled ? middayStatus.Text : null, PeakText = peakText,
            Authority = authority, AiContext = authority == AiAuthority.Off ? "" : BuildAiContext(),
            GridBuy = gridBuyEnabled ? new GridBuyPrompt(cheapImportPrice, stretchImportPrice, gridBuyPlan.Buy, gridBuyPlan.Reason) : null
        });        _pending = entry = entry with { Prompt = prompt };

        var decision = await ai.GetDecisionAsync(prompt, ct);
        if (decision is null)
        {
            await RecordDecisionAsync(entry with
            {
                Outcome = DecisionOutcome.NoDecision,
                Note = "The AI returned an empty response; settings left unchanged."
            }, ct);
            return;
        }

        var aiDecision = decision;
        var aiLevers = AiLevers.TryParse(aiDecision.Levers);
        _pending = entry = entry with { AiResponse = aiDecision };

        string currentFeedInState;
        try
        {
            currentFeedInState = await ha.GetStateAsync(feedInEntity, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read current feed-in price for spike check.");
            currentFeedInState = "unknown";
        }

        var composed = DecisionComposer.Compose(new ComposeInput
        {
            Ai = aiDecision, Levers = aiLevers, Authority = authority, Envelope = leverEnvelope,
            LiveFeedIn = SnapshotSource.ParseInvariant(currentFeedInState), FloorParsed = floorParsed,
            SuggestedExportPrice = SnapshotSource.ParseInvariant(suggestedExportPrice),
            SuggestedExportLimit = int.TryParse(suggestedExportPowerLimit, NumberStyles.Integer, CultureInfo.InvariantCulture, out int suggestedLimit) ? suggestedLimit : null,
            SurplusKwh = SnapshotSource.ParseInvariant(surplusKwh), SocNow = socNow, ConservePercent = conservePercent, StopMarginPoints = stopMarginPoints,
            CodeStopSoc = exportStop.Unclamped, PlannedExportStopSoc = plannedExportStopSoc, ExportSocHysteresis = exportSocHysteresis, ImportSocHysteresis = importSocHysteresis,
            LookAheadHold = lookAheadHold, PeakSettings = peakSettings, LocalNow = LocalNow, HomeLoadWatts = homeLoadWatts,
            GridBuy = gridBuyPlan, ForceBuying = forceBuying, GridBuyPowerWatts = config.GetValue("Optimizer:GridBuyPowerWatts", 5000.0),
            CurrentImportState = currentImportState, ImportMinStopSoc = importMinStopSoc,
            HotWaterOption = NormalizeHotWaterOption(decision.HotWater), HotWaterFullOk = hotWaterFull.Ok, HotWaterDetail = hotWaterFull.Detail,
            MinExportPrice = config.GetValue("Optimizer:MinExportPrice", 0.08), MaxExportPrice = config.GetValue("Optimizer:MaxExportPrice", 5.00),
            MinExportSoc = Math.Max(config.GetValue("Optimizer:MinExportStopSoc", 20.0), SocPlanner.EffectiveHardFloorPercent(conservePercent)),
            MaxExportSoc = config.GetValue("Optimizer:MaxExportStopSoc", 95.0), MaxExportWatts = maxExportWatts,
            MinImportPrice = config.GetValue("Optimizer:MinImportPrice", -1.00), MaxImportPrice = config.GetValue("Optimizer:MaxImportPrice", 0.25),
            MinImportSoc = config.GetValue("Optimizer:MinImportStopSoc", 30.0), MaxImportSoc = config.GetValue("Optimizer:MaxImportStopSoc", 100.0),
            MaxPowerWatts = config.GetValue("Optimizer:MaxPowerWatts", 10000.0)
        });
        decision = composed.Decision;
        var overrides = composed.Overrides;
        bool spikeApplied = composed.SpikeApplied, leverApplied = composed.LeverApplied;
        var leverResult = composed.LeverResult;
        double codeStopSoc = composed.CodeStopSoc;
        lookAheadHold = composed.LookAheadHold;
        string peakPaceText = composed.PeakPaceText;
        if (composed.ExportDisabled)
            logger.LogWarning("Floor ('{Floor}') or suggested export price ('{Suggested}') unavailable; disabling export.", floorKwh, suggestedExportPrice);
        double safeExportPrice = composed.SafeExportPrice, safeExportStopSoc = composed.SafeExportStopSoc, safeExportLimit = composed.SafeExportLimit;
        double safeImportPrice = composed.SafeImportPrice, safeImportStopSoc = composed.SafeImportStopSoc, safeImportLimit = composed.SafeImportLimit;
        string? hotWaterOption = composed.HotWaterOption;
        if (composed.HotWaterAction == "Full") logger.LogInformation("Hot water set to Full (80 C): {Detail}", hotWaterFull.Detail);
        else if (composed.HotWaterAction == "Minimal") logger.LogInformation("Hot water Full overridden to Minimal: {Detail}", hotWaterFull.Detail);
        double exportStartSoc = SocPlanner.ExportStartSoc(safeExportStopSoc, exportSocHysteresis);
        double importStartSoc = SocPlanner.ImportStartSoc(safeImportStopSoc, importSocHysteresis);

        // The model's reasoning can describe a plan the system did not apply (for example "discharge now" while the
        // look-ahead is holding), so state what is actually in force. The logged ai_response keeps the original text.
        decision = decision with { Reasoning = AppliedNote.Append(decision.Reasoning, decision.Mode, safeExportPrice, exportStartSoc, socNow, currentFeedInState, lookAheadHold) };

        _pending = entry = entry with
        {
            Computed = entry.Computed is null || peakPaceText.Length == 0 ? entry.Computed : entry.Computed with { PeakPace = peakPaceText },
            Overrides = overrides,
            AiLevers = authority == AiAuthority.Off ? null : LeverLogFormatter.Build(authority, aiLevers, leverResult, leverApplied, spikeApplied, leverEnvelope, codeStopSoc, safeExportPrice, safeExportStopSoc, safeExportLimit),
            Applied = new DecisionApplied
            {
                ExportPrice = safeExportPrice,
                ExportStopSoc = safeExportStopSoc,
                ExportStartSoc = exportStartSoc,
                ExportPowerLimit = safeExportLimit,
                ImportPrice = safeImportPrice,
                ImportStopSoc = safeImportStopSoc,
                ImportStartSoc = importStartSoc,
                ImportPowerLimit = safeImportLimit,
                HotWater = hotWaterOption
            }
        };

        logger.LogInformation(
            "AI Decision -> Export: >=${ExpPrice} down to {ExpSoc}% @ {ExpW}W | Import: <=${ImpPrice} up to {ImpSoc}% @ {ImpW}W | Reason: {Reason}",
            safeExportPrice, safeExportStopSoc, safeExportLimit,
            safeImportPrice, safeImportStopSoc, safeImportLimit,
            decision.Reasoning);

        await ha.SetInputNumberAsync("input_number.export_price", safeExportPrice, ct);
        await ha.SetInputNumberAsync("input_number.export_stop_soc", safeExportStopSoc, ct);
        await ha.SetInputNumberAsync("input_number.export_power_limit", safeExportLimit, ct);

        await ha.SetInputNumberAsync("input_number.import_price", safeImportPrice, ct);
        await ha.SetInputNumberAsync("input_number.import_stop_soc", safeImportStopSoc, ct);
        await ha.SetInputNumberAsync("input_number.import_power_limit", safeImportLimit, ct);

        if (hotWaterOption is not null)
        {
            await ha.SetInputSelectAsync(hotWaterModeEntity, hotWaterOption, ct);
        }
        else
        {
            logger.LogWarning("AI returned unrecognised hot_water value '{HotWater}'; hot water mode unchanged.", decision.HotWater);
        }

        // Read back what Home Assistant actually holds now (helpers can clamp or reject a written value).
        _pending = entry = entry with { ActiveSetpoints = await telemetry.ReadSetpointsAsync(ha, ct) };

        // Car solar-grab threshold (optional): the user's value stays the base. Failures never affect the run.
        var evResult = await evGrab.ApplyAsync(
                    ha,
            lookAheadHold || (string.Equals(decision.Mode?.Trim(), "DISCHARGE", StringComparison.OrdinalIgnoreCase)
                && telemetrySample.FeedInPrice >= config.GetValue("Ev:HoldFeedInPrice", 0.15)),
            telemetrySample.FeedInPrice ?? 1,
            remainingSolarKwh > 1.0,
            SocPlanner.EffectiveHardFloorPercent(conservePercent),
            car,
            ct,
            socNow,
            batteryCapacityKwh,
            solarBudget.NetKwhNotBelowZero,
            conservePercent);
        if (evResult is not null)
            _pending = entry = entry with
            {
                Computed = (entry.Computed ?? new DecisionComputed()) with { EvGrabBase = evResult.Base, EvGrabApplied = evResult.Applied, EvGrabReason = evResult.Reason }
            };

        // Display-only estimate of today's cash; it never changes a setting and a failure cannot affect the run.
        // Built before the run is reported as done so the page refreshes with the new estimate.
        if (floorParsed)
        {
            await projection.UpdateAsync(ha, new ProjectionContext
            {
                CapacityKwh = batteryCapacityKwh,
                SocPercent = socNow,
                FloorKwh = floorKwhValue,
                AvgLoadKw = avgLoadKw,
                DaytimeLoadKw = DaytimeLoadKw,
                HeatingReserveKwh = hotWaterFull.ReserveKwh,
                ConservePercent = conservePercent,
                SolarConfidence = solarConfidence,
                MorningSolarStartHour = morningSolarStartHour,
                MorningLoadKw = morningLoadKw,
                SolarSlots = solarSlots,
                ExportPrice = safeExportPrice,
                ExportPowerKw = safeExportLimit / 1000.0,
                GridCharging = string.Equals(decision.Mode?.Trim(), "CHARGE", StringComparison.OrdinalIgnoreCase),
                ImportPrice = safeImportPrice,
                ImportStopSoc = safeImportStopSoc,
                ImportPowerKw = safeImportLimit / 1000.0,
                GeneralEntity = generalEntity,
                FeedInEntity = feedInEntity
            }, ct);
        }

        string telemetrySnapshot = $"SOC: {soc}% ({kwhBudgetSummary}) | Battery: {batteryPower} | Home: {homePower} | Solar: {solarSummary}";
        state.RecordSuccess(
            new AppliedDecision(
                decision.Mode ?? string.Empty,
                safeExportPrice,
                safeExportStopSoc,
                safeExportLimit,
                safeImportPrice,
                safeImportStopSoc,
                safeImportLimit,
                decision.Reasoning,
                exportStartSoc,
                importStartSoc,
                ExportPricePlanner.EffectiveSellFloor(safeExportPrice, exportPriceHysteresis),
                Math.Round(safeImportPrice + Math.Max(0, importPriceHysteresis), 3)),
            telemetrySnapshot,
            prompt);

        await RecordDecisionAsync(entry with { Outcome = DecisionOutcome.Applied }, ct);
    }

    private HttpClient CreateHaClient()
    {
        var client = httpClientFactory.CreateClient();
        string baseUrl = config["HomeAssistant:BaseUrl"] ?? "http://supervisor/core";
        if (!baseUrl.EndsWith('/'))
        {
            baseUrl += "/";
        }

        string token = config["HomeAssistant:Token"] ?? throw new InvalidOperationException("HomeAssistant:Token is missing.");

        client.BaseAddress = new Uri(baseUrl);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return client;
    }


    private List<PricePoint> OutlookPoints(PriceSeries series) =>
        series.Points(clock.GetLocalNow(), 48)?.Select(p => new PricePoint(p.Time, p.Price)).ToList() ?? new List<PricePoint>();

    private async Task<string> GetCompactWeatherAsync(HttpClient client, string entityId, int hoursAhead, ILogger logger, CancellationToken ct)
    {
        try
        {
            var stateJson = await client.GetFromJsonAsync<JsonElement>($"api/states/{entityId}", ct);
            if (!stateJson.TryGetProperty("state", out var stateProp))
                return "unavailable";
            string currentCondition = stateProp.GetString() ?? "unknown";
            double currentTemp = stateJson.TryGetProperty("attributes", out var attrs) &&
                                 attrs.TryGetProperty("temperature", out var t) && t.TryGetDouble(out var tv)
                ? tv : double.NaN;

            string currentHeader = double.IsNaN(currentTemp)
                ? $"Now={currentCondition}"
                : $"Now={currentCondition} ({currentTemp}C)";

            var payload = new
            {
                entity_id = entityId,
                type = "hourly"
            };

            var response = await client.PostAsJsonAsync("api/services/weather/get_forecasts?return_response=true", payload, ct);
            if (!response.IsSuccessStatusCode)
                return currentHeader;

            var forecastRoot = await response.Content.ReadFromJsonAsync<JsonElement>(ct);

            if (!forecastRoot.TryGetProperty("service_response", out var serviceResp) ||
                !serviceResp.TryGetProperty(entityId, out var entityResp) ||
                !entityResp.TryGetProperty("forecast", out var forecastArray) ||
                forecastArray.ValueKind != JsonValueKind.Array)
            {
                return currentHeader;
            }

            var now = clock.GetUtcNow();
            var cutoff = now.AddHours(hoursAhead);
            var hourlyEntries = new List<string>();

            foreach (var item in forecastArray.EnumerateArray())
            {
                if (!item.TryGetProperty("datetime", out var dtProp) ||
                    !DateTimeOffset.TryParse(dtProp.GetString(), out var parsedTime))
                    continue;

                if (parsedTime < now.AddHours(-1))
                    continue;
                if (parsedTime > cutoff)
                    break;

                string cond = item.TryGetProperty("condition", out var cProp) ? cProp.GetString() ?? "?" : "?";
                double temp = item.TryGetProperty("temperature", out var tProp) && tProp.TryGetDouble(out var tempVal)
                    ? Math.Round(tempVal, 1) : double.NaN;

                int? rainProb = item.TryGetProperty("precipitation_probability", out var rpProp) && rpProp.TryGetInt32(out var rpVal)
                    ? rpVal : null;

                int? cloudCover = item.TryGetProperty("cloud_coverage", out var ccProp) && ccProp.TryGetInt32(out var ccVal)
                    ? ccVal : null;

                string localHour = parsedTime.ToLocalTime().ToString("HH:mm");
                var details = new List<string> { cond };
                if (!double.IsNaN(temp)) details.Add($"{temp}C");
                if (rainProb.HasValue && rainProb.Value > 0) details.Add($"rain:{rainProb.Value}%");
                if (cloudCover.HasValue) details.Add($"cloud:{cloudCover.Value}%");

                hourlyEntries.Add($"{localHour}={string.Join("/", details)}");
            }

            return hourlyEntries.Count > 0
                ? $"{currentHeader} | Next {hoursAhead}h: [{string.Join(", ", hourlyEntries)}]"
                : currentHeader;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Failed to fetch weather forecast for {Entity}", entityId);
            return "unavailable";
        }
    }

    // Conservative daytime assumptions: solar haircut for forecast error, and a daytime house load that
    // excludes the hot water element (measured 0.9-1.2 kW), which is reserved separately.
    private const double DefaultSolarConfidence = PlannerSettings.DefaultSolarConfidence;
    private const double DaytimeLoadKw = PlannerSettings.DefaultDaytimeLoadKw;

    private static string? NormalizeHotWaterOption(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "OFF" => "Off",
        "MINIMAL" => "Minimal",
        "FULL" => "Full",
        _ => null
    };
}
