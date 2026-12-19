# AmberBatteryAI 2.0.0 Refactor Plan

Branch: `refactor/2.0.0`. Scope: `AmberBatteryAI` (add-on) and `AmberBatteryAI.Tests`. Reference: `docs/SPEC.md`.

Rule for every step: **behaviour-preserving**. `dotnet test AmberBatteryAI.Tests` must pass at the end of each checklist item, and the decision log (`DecisionLogEntry`: `Overrides`, `Computed`, `Applied`, `AiLevers`) for a recorded run must stay identical unless a step says otherwise.

---

## 1. Catalog of Current Workarounds

Line references are to `Services/BatteryOptimizerWorker.cs` (?1850 lines) unless noted. Each entry has what it does, why it exists, and where its behaviour belongs after the refactor.

### 1.1 Orchestration / gating

| # | Band-aid | Why it exists | Target home |
|---|---|---|---|
| W1 | Master switch `input_boolean.amber_battery_ai_optimizer`; read failure ? treated as **on** (`IsMasterSwitchOffAsync`). Off ? `evGrab.RestoreAsync`, log Skipped, write nothing. | Let user pause the optimizer from HA without stopping the add-on; a missing helper must not stop trading. | `RunGate` policy (Domain) + HA adapter read. |
| W2 | Grid-status gate: anything other than `"On grid"` (case-insensitive, trimmed) ? Skipped with telemetry recorded. | Sigenstor off-grid / backup: writing setpoints during an outage is unsafe. | `RunGate`. |
| W3 | `_pending` mutable field rebuilt via `entry with {…}` ~8 times so a mid-run exception still logs context. | Error rows in the decision log need partial inputs. | Orchestrator builds a `CycleContext` and logs it on failure; no shared mutable field. |
| W4 | `RecordDecisionAsync` publishes to `sensor.battery_ai_decision` with its own 15 s timeout; failure is only a warning. | HA history of decisions must never break a run. | `IDecisionSink` (file + HA) in Infrastructure. |
| W5 | `ConsumeTrigger` / dashboard “run now” cancels the delay token. | Price-spike / car / force-charge triggers (`PriceWatcher`) need an immediate run. | Keep in Worker; `PriceWatchRules` already pure. |

### 1.2 Telemetry reads (tightly coupled HA reads inside the cycle)

| # | Band-aid | Why | Target |
|---|---|---|---|
| T1 | ~25 entity IDs resolved inline via `config["HomeAssistant:X"] ?? "sensor.la_…"` with hard-coded **site-specific** defaults (also duplicated in `config.yaml`, `appsettings.json`, `run.sh`, `AutomationDeployer.OptionBackedEntities`). | Grew one option at a time; `ConfigDriftTests` exists precisely because these drift. | One `EntityMap` options class bound once; defaults in one place. |
| T2 | Three different “read state” helpers: `GetEntityStateAsync` (throws), `GetEntityStateWithUnitAsync` (swallows ? `"unavailable"`), `ReadHelperNumberAsync` (fallback if non-finite **or negative**). Plus `TelemetryReader`, `PriceWatcher`, `ProjectionStore`, `EvGrab` each call `api/states` themselves. | Each feature added its own tolerance rules. | `IHomeAssistantClient.GetStateAsync` + typed `ReadNumber/ReadBool/ReadSelect` with explicit fallback; one place. |
| T3 | Values passed around as **strings** (`soc`, `floorKwh`, `surplusKwh`, `suggestedExportPrice`, “unknown”/“unavailable” sentinels) and re-parsed with `double.TryParse` 10+ times (`floorParsed`, `sugForFloor`, `buyNowForPlan`, `buyNowLook`, `buyNowResell`, `buyNowForForce`, `paceSurplus`, `surplusNow`…). Some calls use current culture (`double.TryParse(soc, out …)` L337, L1241). | Computed values were first built for prompt text, then reused for logic. | Typed `double?` in a `Snapshot`/`Plan` record; formatting only at prompt/log boundary. Fix culture inconsistency deliberately (note in CHANGELOG). |
| T4 | `homePower` string is mutated to append EV charging text and `car.PromptText()`. | Give the model car context without a new field. | Prompt builder composes it from `EvStatus`. |
| T5 | Feed-in state read **twice** (once in `GetBestFeedInWindowAsync`, again post-AI for spike check), import state read separately from the forecast read; Amber entity fetched up to 5× per run (`GetCompactAmberForecastAsync` ×2, `ReadPriceForecastAsync` ×2, `GetBestFeedInWindowAsync`, `telemetry.ReadFeedInForecastAsync`, projection). | Each feature fetched its own copy. | `AmberAdapter` returns one `PriceSeries` (live + forecast) per channel per run. |
| T6 | Remaining-solar read failure ? 0 kWh (logged); import read failure ? `"unknown"`. | Keep running on partial data. | Snapshot fields nullable; planners decide the fallback explicitly. |
| T7 | Tomorrow’s Solcast appended to today’s slot list (`quiet: true`). | Morning solar start / refill horizon need tomorrow. | `SolcastAdapter.ReadSlots(today, tomorrow)`. |
| T8 | `ParseWatts` (“1.2 kW”/“850 W”) fallback when `telemetrySample.HomePowerW` is null. | Two telemetry paths coexist. | Single telemetry read via `TelemetryReader`. |

### 1.3 Floor / SOC planner

| # | Band-aid | Why | Target |
|---|---|---|---|
| F1 | `CalculateFloorKwh`: `SocPlanner.HourlyFloorKwh` backward balance, falling back to lump-sum `SocPlanner.FloorKwh` when hourly returns null. | Hourly needs solar slots; fallback keeps the floor when Solcast is missing. | `FloorPlanner.Compute` (pure), fallback inside. |
| F2 | `NetSolarKwhUntil18` = remaining × **0.9** × confidence ? max(avgLoad, **DaytimeLoadKw=1.0**) × h. Duplicated logic called in 5 places (hot water, grid buy, look-ahead buy, EV grab, floor fallback), sometimes with `solarRatio` scaling, sometimes not. | Conservative daytime assumption; hot-water element excluded from daytime load. | One `SolarBudget` value computed once per cycle. |
| F3 | `DefaultSolarConfidence = 0.6`, `DaytimeLoadKw = 1.0` private constants in the worker, separate from `SolarConfidence` option. | Tuning moved out of the prompt over time. | `PlannerSettings`. |
| F4 | `conservePercent` from helper `input_number.battery_conserve_at_6am`, clamped by `SocPlanner.ClampMorningTarget`; `EffectiveHardFloorPercent(conserve)` used in 6+ places; EV grab uses `Math.Max(HardFloorPercent, conserve)` instead — **inconsistent**. | Morning target added after the 20 % hard floor. | `SocPolicy` with one `HardFloor` property; record the EV difference as intentional or fix. |
| F5 | `floorSoc = max(hardFloor, (floorKwh + refillReserveKwh)/cap×100)`; `floorParsed` guard. | Refill and bought-energy keeps raise the floor. | `FloorPlanner` returns `FloorResult { Kwh, Soc, Reasons }`. |
| F6 | `refillReserveKwh` = `RefillHorizon.KeepKwh` (opt-in `RefillKeepEnabled`) **plus** `BoughtEnergy.KeepKwh` (no-loss sell, default on); `keepNote` string reused as explanation and appended to `bestWindow`. | Don’t sell energy tomorrow’s solar can’t replace; don’t sell grid-bought energy below break-even. | `ReservePlanner` ? list of `Reserve(kWh, reason)`. |
| F7 | Measured load (`LoadAutoEnabled`) silently **replaces** `avgLoadKw` / `morningLoadKw` after they were read from config, clamped 0.3–3 and 0–5. | Auto-tuning bolted on after the options. | `LoadModel` resolved once before planning. |
| F8 | Export stop = floor + `ExportStopMarginPoints` (2), then clamped to `MinExportStopSoc`/`MaxExportStopSoc` and rounded — computed **twice** (`plannedExportStopSoc` for the prompt, `codeStopSoc` post-AI). | Prompt must show the real start SOC. | Computed once in `ExportPlan`. |
| F9 | Import stop forced to current SOC when not CHARGE; raised to `ImportMinStopSoc(soc, hysteresis)` when CHARGE. | HA automation only starts below stop ? hysteresis; avoid accidental grid charging. | `ImportPolicy` (pure). |

### 1.4 Export price planner

| # | Band-aid | Why | Target |
|---|---|---|---|
| E1 | `GetBestFeedInWindowAsync` does HTTP + parsing + planning + string formatting + lever envelope in one method; whole body in `catch { return "unavailable" }`. | Grew from a 20-line helper. | Split: `AmberAdapter` (I/O) ? `ExportPricePlanner` (pure) ? formatter. |
| E2 | `MiddayExport.Adjust` nets the penalty out of slots, then `+ penaltyNow` is added back to the threshold handed to HA. | HA compares with live gross feed-in. | Keep; make it an explicit `PriceTransform` with inverse, tested round-trip. |
| E3 | `RefillHorizon.Trim` drops slots after tomorrow’s refill; `ForecastBiasAdjust.Apply` (opt-in) shifts forecasts by measured bias. | Don’t hold for prices after solar refills; correct systematic forecast error. | Ordered slot pipeline in Domain. |
| E4 | Peak-prep forces `Hold = true` by rewriting `look` with `PeakPrep.PeakTrust`. | Premium sell window (e.g. evening) should win over a modest now price. | `HoldPolicy` chain: look-ahead ? peak. |
| E5 | `LimitFor(thr)` recomputes the ramp twice more for the lever envelope. | AI levers need the limit for each strategy. | `ExportPlan` exposes both alternatives. |
| E6 | Feed-in spike (> `ExtremeSpikeDollars` $1.00): price = min(suggested, live), stop = hardFloor + 2, **floor ignored**, levers ignored, pace ignored, grid buy suppressed unless forced. Same $1.00 also in `PriceWatchRules.SpikeDollars` (duplicated constant). | Sell everything into rare spikes. | `SpikePolicy` with a single constant. |
| E7 | Fallback `ExportPrice = 9.99` (then clamped to `MaxExportPrice`) when floor/suggestion unavailable. | Fail-safe “don’t export”. | `ExportPlan.Disabled(reason)`; clamp semantics kept. |
| E8 | Peak pace lowers `export_power_limit` inside the premium window (not on spike). | Stretch surplus across the window. | `PowerLimitPolicy`. |
| E9 | Look-ahead HOLD ? mode `DISCHARGE` rewritten to `SELF CONSUME`. | The model sometimes says DISCHARGE while code holds. | Mode derived by code (see A3). |
| E10 | Grid buy needs import ? export ? 0.05: export raised to buy + 0.055, or buy cancelled if that exceeds `MaxExportPrice`. Later a second rule lowers import to export ? 0.10 if still too close. Two different margins (0.055 / 0.10) for one invariant. | HA automations must never import and export at once. | `PriceGuard` invariant, one margin, applied last. |

### 1.5 Grid buy

| # | Band-aid | Why | Target |
|---|---|---|---|
| G1 | Precedence by mutation: `GridBuyPlanner.Plan` ? `LookAheadBuyPlanner` (only if first didn’t buy; stretch zeroed when look-ahead on) ? `PeakPrep.PlanResell` (only if still no buy) ? force charge (wins). | Each buy feature added after the previous one. | `GridBuyArbiter` with explicit ordered candidates. |
| G2 | Force charge auto-turns **off** `input_boolean.force_grid_charge` when `Reason.Contains("already at")` — string-matching a reason. | Stop re-charging after the target is reached. | `ForcePlan.TargetReached` flag; HA write in adapter. |
| G3 | `state.SetNextBuyWindow` set from two planners with min-merge. | Dashboard shows next buy. | Arbiter returns `NextWindow`. |
| G4 | `cheap/stretch` prices from helpers with option fallbacks; `capNote` when above `MaxImportPrice`. | Change without restart. | Settings resolver + plan notes. |
| G5 | CHARGE downgraded to SELF CONSUME when live import > safe import price; import stop then reset to SOC. | Model labels solar charging as CHARGE. | Mode derived by code. |

### 1.6 Hot water

| # | Band-aid | Why | Target |
|---|---|---|---|
| H1 | `AssessFullHotWater` reads `DateTime.Now`, config, parses strings (`hotWaterTemp.Split(' ')[0]`). | Wrapper around pure `HotWaterPlanner.AssessFull`. | Pure call with typed inputs. |
| H2 | Car draw guard (`Ev:HotWaterGuard`), solar delivery ratio scaling (`HotWaterSolarScaling`), already-Full hysteresis (reads `input_select.hot_water_mode`). | Avoid flip-flopping and starving the car/battery. | Inputs to `HotWaterPlanner`. |
| H3 | Post-AI: force Full when check OK; force Minimal when model says Full but check fails; unknown value ? no write. No 55/60 °C cap. | Model is unreliable on Full. | `HotWaterPolicy.Decide(check, aiSuggestion)`. |
| H4 | Heating reserve feeds the floor (`hotWaterFull.ReserveKwh`) **before** the AI decides. | Battery must cover heating. | Keep order; explicit dependency. |

### 1.7 AI / levers / prompt

| # | Band-aid | Why | Target |
|---|---|---|---|
| A1 | Prompt built by two 20+ positional-string-arg methods (`BuildDefaultPrompt`, `InterpolatePromptVariables`) plus later `Replace` for `{{peakPrepStatus}}`/`{{middayExportStatus}}` and conditional appends only for the default prompt. | Placeholders added one by one. | `PromptModel` record ? `PromptRenderer` (dictionary of placeholders). |
| A2 | `OutputInstructions` / `LeverInstructions` appended; AI context only when authority ? Off; grid-buy paragraph appended. | Schema enforced in code. | `PromptRenderer`. |
| A3 | Model output is mostly **overwritten**: export price, stop, power limit, import fields, mode, hot water. Only mode/import (when no buy) and levers survive. | Moved arithmetic out of the model. | Make it explicit: `AiAdvice` (mode hint, hot water hint, levers, reasoning) merged by `DecisionComposer`. |
| A4 | `AiAuthority` Off/Shadow/On; levers evaluated only when not spike and envelope present; `BuildLeverLog` builds summary strings. | Safe rollout of AI levers. | `LeverPlanner` (already pure) + log formatter. |
| A5 | `AppendAppliedNote` appends “[System] Applied…” to reasoning. | Model reasoning can contradict applied plan. | Formatter. |
| A6 | Retry on 429/5xx after 5/15/30 s; endpoint default hard-coded. | Free-tier Gemini. | `OpenAiCompatibleClient` (Polly-free simple retry). |

### 1.8 Clamps & writes

| # | Band-aid | Why | Target |
|---|---|---|---|
| C1 | Clamp block with different rounding (price 3 dp export, 2 dp import), export limit min 1000 to `MaxExportPowerW`, import limit to `MaxPowerWatts`; `NoteLimit` tolerances. | Safety envelope. | `SafetyClamp` (pure) returning overrides. |
| C2 | Output entity IDs `input_number.export_price` etc. **hard-coded** (not configurable) while inputs are configurable. | Original version. | `EntityMap` outputs. |
| C3 | Read-back of setpoints after write; EV grab after writes; projection after writes (display only, errors swallowed). | Visibility; must not affect run. | Post-write side effects in Worker. |

### 1.9 Duplication outside the worker

- `api/states` parsing in `TelemetryReader`, `PriceWatcher`, `ProjectionStore`, `EvGrab`, worker (5 copies of forecast parsing; `TelemetryReader.ParseForecast` is the canonical one).
- `DateTime.Now` / `DateTimeOffset.Now` read inside planners (`MiddayExport.Assess`, `PeakPrep.Find`, `HotWaterPlanner` wrapper) — blocks deterministic tests.
- Spike $1.00 in two classes; hysteresis defaults in `SocPlanner` and worker.

---

## 2. Target Clean Architecture

```
AmberBatteryAI/
  Domain/                       pure, no I/O, no DateTime.Now, no IConfiguration
    Model/      Snapshot, PriceSeries, SolarForecast, EvStatus, HotWaterState, PlannerSettings
    Planners/   FloorPlanner, ReservePlanner, ExportPricePlanner, PowerLimitPolicy,
                GridBuyArbiter (GridBuy/LookAhead/PeakResell/Force), HotWaterPlanner,
                LeverPlanner, SpikePolicy, RunGate
    Composition/ CyclePlan (everything computed pre-AI)
                 DecisionComposer (CyclePlan + AiAdvice -> Setpoints + Overrides)
                 SafetyClamp, PriceGuard, ImportPolicy
  Infrastructure/
    HomeAssistant/ IHomeAssistantClient, HaStateReader, HaSetpointWriter, EntityMap
    Amber/         AmberAdapter -> PriceSeries (live + forecast, one fetch per channel)
    Solcast/       SolcastAdapter -> SolarForecast (today + tomorrow)
    Ai/            IAiAdvisor, OpenAiCompatibleClient (retry), PromptRenderer
    Persistence/   DecisionHistory, TelemetryHistory, ProjectionStore, PromptStorage
  Application/
    OptimizationCycle   snapshot -> plan -> prompt -> AI -> compose -> write -> log
    BatteryOptimizerWorker (loop, triggers, delay only)
```

Contracts:
- `ISnapshotSource.ReadAsync(ct) -> Snapshot` (all HA/Amber/Solcast reads; nullable fields, no strings for numbers).
- `CyclePlanner.Plan(Snapshot, PlannerSettings, DateTimeOffset now) -> CyclePlan` — pure.
- `IAiAdvisor.AdviseAsync(PromptModel, ct) -> AiAdvice?`.
- `DecisionComposer.Compose(CyclePlan, AiAdvice?, AiAuthority) -> (Setpoints, Overrides, LeverLog)` — pure, ordered: spike/plan ? levers ? power limit/pace ? mode ? grid buy ? import policy ? price guard ? hot water ? clamp.
- `ISetpointWriter.WriteAsync(Setpoints, ct)`; `IDecisionSink.RecordAsync(DecisionLogEntry, ct)`.
- `TimeProvider` injected everywhere time is needed.

Invariants kept (from catalog): W1, W2, E6, E7, E10, F9, H3, C1, A6.

---

## 3. Phased Migration Checklist

Each step: one PR-sized commit, `dotnet build` + `dotnet test AmberBatteryAI.Tests` green, no behaviour change unless noted.

### Phase 0 — Safety net
- [ ] 0.1 Add `OptimizationCycleGoldenTests`: fake `HttpMessageHandler` serving recorded HA JSON (3 fixtures: normal day, feed-in spike, force charge) and a fake AI response; assert `DecisionLogEntry.Applied` + `Overrides`. Requires only a test seam: make `CreateHaClient`/AI `HttpClient` come from `IHttpClientFactory` named clients (no logic change).
- [ ] 0.2 Inject `TimeProvider` into the worker (`TimeProvider.System` in DI; `FakeTimeProvider` in tests). Replace `DateTime.Now` in the worker only.
- [ ] 0.3 Add one test per catalog invariant not already covered (W1, W2, E6, E7, E10, G2, H3).

### Phase 1 — Infrastructure seams (I/O out of the worker)
- [ ] 1.1 `EntityMap` options class bound from `HomeAssistant:*`; replace inline `config[...] ?? "..."`. Extend `ConfigDriftTests` to compare `EntityMap` defaults with `config.yaml`.
- [ ] 1.2 `IHomeAssistantClient` (`GetStateAsync`, `CallServiceAsync`) + typed readers; move `GetEntityStateAsync`, `ReadHelperNumberAsync`, `SetInputNumberAsync`, `SetInputSelectAsync` behind it. Keep tolerance rules identical (T2).
- [ ] 1.3 `AmberAdapter` returning `PriceSeries` once per channel; reuse for compact summaries, tomorrow forecast, look-ahead, spike check (T5). Golden test must stay equal.
- [ ] 1.4 `SolcastAdapter` (today + tomorrow slots, remaining kWh, summary).
- [ ] 1.5 `OpenAiCompatibleClient` + `IAiAdvisor`; move retry logic (A6) with tests on status codes.
- [ ] 1.6 Migrate `PriceWatcher`, `ProjectionStore`, `EvGrab`, `TelemetryReader` to `IHomeAssistantClient`.

### Phase 2 — Typed snapshot
- [ ] 2.1 `Snapshot` record built by `SnapshotSource`; worker consumes typed values; strings formatted only for prompt/log (T3). Use invariant culture everywhere — record the fix in CHANGELOG.
- [ ] 2.2 Resolve `LoadModel` (F7) and `PlannerSettings` (F3) once.

### Phase 3 — Pure planners
- [ ] 3.1 `SolarBudget` replacing all `NetSolarKwhUntil18` calls (F2); tests for each caller’s scaling.
- [ ] 3.2 `FloorPlanner` (F1, F4, F5) + `ReservePlanner` (F6); unify hard-floor usage; decide EV-grab floor (F4) explicitly.
- [ ] 3.3 `ExportPlan` from `ExportPricePlanner` with slot pipeline (E2, E3), hold chain (E4), lever envelope (E5), stop SOC computed once (F8).
- [ ] 3.4 `GridBuyArbiter` (G1, G3) with `ForcePlan.TargetReached` (G2, removes string match).
- [ ] 3.5 `HotWaterPlanner` pure inputs (H1, H2).
- [ ] 3.6 `CyclePlanner.Plan` aggregating the above ? `CyclePlan`.

### Phase 4 — Post-AI composition
- [ ] 4.1 `SpikePolicy` + single spike constant shared with `PriceWatchRules` (E6).
- [ ] 4.2 `DecisionComposer` in documented order; `PriceGuard` single margin (E10 — keep current numeric output, document both margins until intentionally unified).
- [ ] 4.3 `SafetyClamp` (C1), `ImportPolicy` (F9, G5), `HotWaterPolicy` (H3), mode derivation (E9, A3).
- [ ] 4.4 Lever log and applied-note formatters (A4, A5).

### Phase 5 — Prompt
- [ ] 5.1 `PromptModel` + `PromptRenderer`; placeholder dictionary covers default and custom prompts; same output bytes (snapshot test of rendered prompt).

### Phase 6 — Worker slim-down
- [ ] 6.1 `OptimizationCycle` service; worker only loops/triggers (W3, W5).
- [ ] 6.2 `IDecisionSink` (W4); remove `_pending`.
- [ ] 6.3 Configurable output entities (C2) — defaults unchanged.

### Phase 7 — Release
- [ ] 7.1 Delete dead helpers, update `docs/SPEC.md` architecture section, bump `config.yaml` to `2.0.0`, CHANGELOG entry.
