## Architecture (2.0.0)

The 2.0.0 refactor splits the optimizer into pure decision code, I/O adapters and a thin host. Behaviour is unchanged from 1.29.1 apart from the fixes listed in the CHANGELOG.

### Domain (pure: no I/O, no `IConfiguration`, no `DateTime.Now`)
- Model: `Snapshot`, `SnapshotInputs`, `PriceSeries`, `PlannerSettings`, `LoadModel`, `EvStatus`.
- Planners: `SolarBudget`, `FloorPlanner`, `ReservePlanner`, `ExportPricePlanner` / `ExportPlan`, `GridBuyArbiter` (grid buy, look-ahead, peak resell, force charge with `ForcePlan.TargetReached`), `HotWaterPlanner`, `LeverPlanner`, `SpikePolicy` (single $1.00 constant shared with `PriceWatchRules`).
- Composition: `CyclePlanner.Plan` -> `CyclePlan`; `DecisionComposer.Compose` in the order spike/plan -> levers -> power limit/pace -> mode -> grid buy -> import policy -> price guard -> hot water -> clamp (`SafetyClamp`, `PriceGuard`, `ImportPolicy`, `HotWaterPolicy`, `ModePolicy`).
- Formatting: `PromptModel` + `PromptRenderer`, `LeverLogFormatter`, `AppliedNote`.

Time is passed in as values by the caller, which reads it from the injected `TimeProvider`.

### Infrastructure
- Home Assistant: `IHomeAssistantClient` / `HomeAssistantClient`, `HomeAssistantHttp.CreateClient`, `EntityMap` (every input and output entity id, bound from `HomeAssistant:*` with defaults in one place).
- Prices and solar: `AmberAdapter` (one fetch per channel), `SolcastAdapter` (today + tomorrow).
- AI: `IAiAdvisor` / `OpenAiCompatibleClient` (retry on 429/5xx).
- Persistence and output: `DecisionHistoryService`, `TelemetryHistoryService`, `ProjectionStore`, `PromptStorageService`, `IDecisionSink` / `DecisionSink` (decision file + `sensor.battery_ai_decision`; the HA publish has a 15 s timeout and never fails a run).
- Reads: `SnapshotSource`, `TelemetryReader`.

### Application
- `OptimizationCycle.RunAsync`: snapshot -> plan -> prompt -> AI -> compose -> write -> log. Per-run state lives in a scoped `CycleContext`; a failure is rethrown as `CycleFailedException` carrying the partial log entry.
- `BatteryOptimizerWorker`: the polling loop only. It consumes triggers, waits on the delay token so a dashboard or `PriceWatcher` trigger runs at once, and logs an `Error` entry with the partial inputs when a cycle fails.

### Invariants (guarded by tests)
W1 master switch, W2 grid-status gate, E6 spike sell, E7 export-disabled fallback, E10 no simultaneous import/export, F9 import stop policy, H3 hot water policy, C1 safety clamp, A6 AI retry. `OptimizationCycleGoldenTests`, `WorkerInvariantTests`, the prompt snapshots and `ConfigDriftTests` keep the decision log and prompt identical.
