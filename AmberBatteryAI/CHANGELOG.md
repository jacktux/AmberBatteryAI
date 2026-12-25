# Changelog
# Changelog

## 2.2.1

### Changed
- Node-RED flow `Flows/EV Solar Charging.json` is now V4.2: 1-phase `WATTS_PER_AMP` 380 -> 240 (3-phase stays 720); with the battery charging, available watts = car power + battery charge - battery charge target - buffer (instead of solar minus buffer and target, which ignored house load); `ONE_PHASE_DROP_WATTS` 3500 -> 4300 (3-phase 6 A needs about 4.3 kW); removed nine unused, disconnected `api-current-state` nodes.

## 2.2.0

### Changed
- `input_number.battery_conserve_at_6am` is now used as given (0-100) with no built-in minimum; it was raised to at least 10%. The floor planners, day projection, EV grab threshold, spike override and prompt all follow the helper. A missing or unreadable helper still falls back to 30%. The options `min_export_stop_soc` (20) and `min_import_stop_soc` (30) are unchanged and still limit the export and import stop SOC when the helper is lower.

## 2.1.1

### Fixed
- Hot water no longer goes to Full (and a latched Full drops back to Minimal) on days when solar cannot cover refilling the battery plus the Full heating, because the battery would be filled from the grid. The rule is: Full needs net solar still to come >= room to the import stop SOC + (80 C - tank) x kWh per degree; a tank already on Full keeps it while solar is within 3 kWh of that. The reason is shown in `hot_water_full_ok` and the override log. A negative import price is exempt.
- The peak resell hot water allowance (2.1.0) now counts the Full heating only on solar days; on grid days it counts just the Minimal heating still to come (up to 60 C).

## 2.1.0

### Changed
- Peak resell now also buys the energy the hot water Full heating is expected to use before the premium window (until the tank is at 80 C, or while the Full check says YES once inside the 11:00-16:00 window), so it is bought at the cheap price instead of drawn from the battery later. It is netted against solar and uses the same price ceiling as the rest of the resell purchase; no maximum price changed.

## 2.0.3

### Changed
- Removed the "Current base: N% SOC." suffix from the `[System] Applied` note; the AI now quotes the base itself.

## 2.0.2

### Fixed
- The AI still quoted a fixed "15% floor" because the prompt called the 06:00 conserve percentage the "hard floor" and "minimum reserve". Those phrases are gone; the prompt now gives `base_soc` (this run's base SOC) and instructs the AI to call it the "base" and never quote a fixed percentage. `{{baseSoc}}` is available to custom prompts.

## 2.0.1

### Changed
- The AI prompt now calls the dynamic floor the "base" (`base_kWh`) and the energy budget shows this run's base SOC instead of a fixed floor percentage.

## 2.0.0

### Changed
- Runs on .NET 10 (was .NET 8): the add-on image is built on `mcr.microsoft.com/dotnet/sdk:10.0-alpine` and runs on `mcr.microsoft.com/dotnet/aspnet:10.0-alpine`.
- Internal rewrite of the optimizer into pure planners (Domain), adapters (Infrastructure) and a thin `OptimizationCycle` + `BatteryOptimizerWorker` (Application); see `docs/ARCHITECTURE.md`. Decisions, the decision log and the AI prompt are unchanged, guarded by golden, invariant and prompt-snapshot tests.
- The output helpers (`input_number.export_price`, `export_stop_soc`, `export_power_limit`, `import_price`, `import_stop_soc`, `import_power_limit`) can now be remapped with `HomeAssistant:*Entity` settings; defaults are unchanged and deployed automations follow them.
- Decision publishing to `sensor.battery_ai_decision` is a separate sink; its 15 s timeout still never fails a run, and a failed run logs the inputs read so far.

### Fixed
- The EV solar-grab threshold (`EvThresholdPlanner`) now never goes below the active conserve floor (`EffectiveHardFloorPercent(conserve)`). Before, the worker passed the conserve value but the planner clamped only to the absolute 10% hard floor, so the clamp and the other planners could disagree. The day projection now takes its floor from the same `FloorPlanner` as the optimizer.
- The battery SOC is now always parsed with `CultureInfo.InvariantCulture`. Two places used the current culture, which could misread a decimal SOC on a host with a comma decimal separator. The optimizer cycle now gathers its inputs into a typed snapshot (`Snapshot`, `SnapshotInputs`, `PlannerSettings`, `LoadModel`) before it decides.


## 1.29.1

### Added
- Bought energy is no longer sold at a loss (`no_loss_sell_enabled`, on by default; `no_loss_sell_hours`, 8). The add-on adds up the grid energy that went into the battery in the last 8 hours from the telemetry samples (grid import that matched battery charging, 0.5 kWh or more) and its average buy price. While the live feed-in price is below that price / 0.9 (the break-even after the round trip), that much energy is kept above the floor, so a small surplus over a moving floor is not sold cheaply. On 19 Dec it bought about 4 kWh at $0.177-0.185 for tonight and then sold 1.2 kWh at $0.088. A feed-in spike above $1.00 still sells, and when the price reaches the break-even the energy is released. The notes say how much is being kept and why.

## 1.29.0

### Changed
- The hot water Full check is stricter, so low-solar days stay on Minimal. On 18 Dec Solcast forecast about 4.2 kW at 11:13 while 1.7-2.1 kW arrived, and Full was allowed at 25.5% SOC with a 5 kWh projected margin, then kept being allowed with a 0.6 kWh margin. Now: `hot_water_solar_scaling` (on) multiplies the remaining forecast by the share that actually arrived in the last hour (measured against the current forecast slots, between 30% and 100%, never raising it); `hot_water_full_min_soc` (35, was a fixed 25) is the minimum battery; `hot_water_full_margin_kwh` (3) is the extra energy the projected 18:00 battery must have; and once the tank is on Full it may continue down to min SOC - 5 so it does not flip at the line. Set 25 and 0 and scaling off to restore the old check.

## 1.28.1

### Fixed
- `forecast_bias_adjust_enabled` now also discounts the premium-window peak price that peak prep uses. Before, it only changed the prices the export planner saw, so peak resell and the hold for the 16:00-20:00 window still used the raw Amber forecast (on 14 Dec it planned on $0.53-0.59 when $0.29-0.34 arrived). The peak is lowered by the measured mean error for its distance (never raised), and the `peak_prep` note shows the forecast price it started from.

## 1.28.0

### Added
- Peak pace (`peak_pace_enabled`, off by default; `peak_pace_end_margin_minutes`, 10). Inside the premium window on active days the discharge limit is capped so the surplus above the floor lasts until a few minutes before the window ends (surplus x 0.95 / hours left + house load, never below 1 kW). Before, a good early price emptied the battery to the floor within about two hours (on 12 Dec it sold at 12 kW from 16:25 and was at the floor by 18:21, then prices rose to $0.25-0.32 until 22:30). Pacing only lowers the limit, never forces a sale (selling still starts when the price reaches the export price), and a feed-in spike above $1.00 still sells flat out. The decision notes show `peak_pace`.

## 1.27.3 (2026-12-09)

### Fixed
- Look-ahead grid buy no longer buys for the car when solar can do it. Only Must Charge counts a car share, and only the part today's spare solar and the battery above the floor cannot cover; Nice to Have and Charge when you can add nothing.
- No car share is counted while the car is already charging (above 200 W). Buying for tonight's or tomorrow night's floor shortfall is unchanged.
- The look-ahead import stop SOC no longer creeps up between runs for the same shortfall: it is capped at the stored energy plus the remaining need, which stays constant as solar raises the SOC.

## 1.27.2

### Fixed
- When `deploy_automations` is enabled, deployment creates the optional `input_boolean.pv_export_limit_override` if missing, without changing an existing helper. A new helper starts off and Home Assistant restores its state on later restarts. A missing, unknown or unavailable override remains off for the limiter; the optional Wattpilot sensor is also ignored when missing or unavailable.

## 1.27.1

### Fixed
- The PV export limiter releases the system limit immediately while the Wattpilot is charging above 200 W, so a large EV load does not wait for a slow ramp. It also raises a saturated limit by 200-2000 W every 30 seconds in proportion to grid import, while retaining the price and export hysteresis.

### Notes
- The limiter's optional `input_boolean.pv_export_limit_override` releases the limit whenever it is on; create it in Home Assistant if a manual bypass is wanted. It is not required. The optional EV power sensor defaults to `sensor.wattpilot_charging_power`; change the variable and matching state trigger in the automation for another sensor, or use `automation_entity_overrides` when deploying bundled automations. To disable EV detection, remove the trigger and set the variable to an empty string. Missing or unavailable sensors do not activate the bypass. The bypass may allow paid negative-price exports while active.

## 1.27.0

### Added
- `deploy_automations` (off by default): on every start the add-on pushes the automations bundled in the add-on (`Home Assistant/Automations`) to Home Assistant through the config API and calls `automation.reload`. Only the automations whose IDs are in the bundled files are created or changed: each file carries the `id` of its automation, so the existing automations with those IDs are updated in place (a file without an `id` would get `amber_battery_ai_<file name>`). A change is made only when the bundled version differs from what is in Home Assistant, and an automation you edited in Home Assistant is left alone until the bundled file changes in a later add-on version. If an automation with the same name but a different ID already exists it is not duplicated: it is skipped and logged, delete or rename it to let the add-on manage it.
- Helpers: the Force car helpers (`input_boolean.force_car_grid_charge`, `input_number.force_car_saved_current`, `input_text.force_car_saved_phase`) and `input_boolean.hot_water_reached_80_today` are created when missing. Any other helper the automations use and that does not exist is listed in the log as missing, nothing is guessed for them.
- `automation_entity_overrides`: `old.entity=new.entity` pairs (comma separated) that rewrite entity IDs in the deployed automations. Entities that already have an add-on option (battery SOC, general and feed-in price, grid power, solar power, hot water tank temperature and mode, car SOC, charge limit and priority) follow that option automatically. The rest (the `la_sigenstor_1_*` inverter entities, `switch.la_hot_water_tank_output_1`, Wattpilot entities) need an override if yours are named differently.
- Deployment errors are logged and never stop the optimizer.

## 1.26.0

### Added
- `load_auto_enabled` (off by default): the floor uses the house load measured from the telemetry samples instead of `average_load_kw` and `morning_load_kw`. Overnight = the mean of the last complete nights (21:00-06:00) x 1.05, morning = the 75th percentile of the last mornings (06:00-07:30), car charging excluded, and it needs 3 or more nights, otherwise the options are kept. The decision notes show `measured_load`. In the 24 Nov-2 Dec history the measured night load was 0.75-0.83 kW (option 0.9).
- `export_stop_margin_points` (default 2, as before): the SOC points above the floor where exporting stops, previously fixed at 2.
- `forecast_bias_adjust_enabled` (off by default): later feed-in forecast prices (1 hour or more ahead) are lowered by the measured mean overshoot for their distance bucket (needs 20 or more samples, never more than 40% of the price, never raises a price), so a forecast peak that usually arrives lower does not cause a hold for a price that never comes.

## 1.25.6 (2026-12-03)

### Fixed
- The midday export allowance (`midday_export_free_kwh`, default 8) is a per-day figure averaged over the month, not a monthly total. The month's penalty-free pool is now that x the days in the month (248 kWh in December), and the status reads for example "midday export 6.2 of 248 kWh this month (8 kWh/day x 31 days) - 241.8 kWh still penalty-free".
- Behaviour change for existing users: the penalty used to switch on after 7 kWh of window export in a month, so it will now rarely apply and midday selling is no longer discounted by it until the monthly pool is nearly used. The 1 kWh safety margin is unchanged and the pool is not paced by days left.

## 1.25.5

### Changed
- The energy kept for tomorrow's solar shortfall (added in 1.25.4) is now an option, `refill_keep_enabled`, off by default. A lower `battery_conserve_at_6am` helper makes more room to refill tomorrow, which used to raise the kept energy and cut what could be sold tonight, the opposite of what lowering the helper should do. With the option off, the helper alone sets the reserve: everything above the floor can be sold tonight when tonight's prices are better, and prices after tomorrow's solar takeover are ignored whenever there is a Solcast forecast for tomorrow.

## 1.25.4

### Fixed
- Tonight's surplus is no longer all-or-nothing against tomorrow's prices. 1.25.1 ignored tomorrow's prices only when tomorrow's solar could refill the battery completely from the conserve target; a small shortfall (for example 32 kWh of solar against 34 kWh of room after the conserve helper was lowered to 15) switched that off and the whole surplus was held for tomorrow's peak. Now prices after tomorrow's solar takeover are always ignored when there is a Solcast forecast for tomorrow, and only the energy tomorrow's solar cannot replace (room minus tomorrow's net solar) is kept above the floor. The rest is sold tonight. The decision notes say how many kWh are being kept.

## 1.25.3

### Changed
- `input_number.battery_conserve_at_6am` can now be set below 20% (down to 10%); the add-on used to treat any value under 20 as 20. The hard floor is the helper value, and the add-on never plans below 10%. Note the `min_export_stop_soc` option (default 20) is a separate lower limit on the export stop SOC: lower it to the same value as the helper (for example 15) or exports will still stop at 20%.

## 1.25.2

### Changed
- The hard floor now follows `input_number.battery_conserve_at_6am`. Before, the planned floor could drop to a fixed 20% during the day when solar was still to come, and a feed-in spike above $1.00 sold down to 22%. Now the floor, the day projection, the spike stop SOC (conserve + 2) and the minimum export stop SOC never go below the conserve target. The battery's own 20% limit still applies if the helper is set lower than 20. With the helper at 25%, the battery is never planned below 25%.
- The prompt's "hard floor" wording and the energy-budget line use the helper value ({{conserveSoc}}) instead of a fixed 20%.

## 1.25.1

### Fixed
- The look-ahead no longer holds tonight's surplus for a price tomorrow evening. When tomorrow's solar can refill the battery, energy sold tonight is replaced for free, so only prices up to an hour after tomorrow's solar takeover count. On 2 Dec at 20:20 it held 3.5 kWh above the floor for a forecast $0.597 at 19:30 the next day while the live price was $0.17. The decision notes say "prices after ... are ignored because tomorrow's solar refills the battery" when this applies. If tomorrow's solar cannot refill the battery, nothing changes. The same-day premium window from peak prep (1.25.0) still holds as before.

## 1.25.0

### Added
- Peak prep for a premium sell window (Endeavour Energy N61: weekdays 16:00-20:00, November to March). Off by default; options `peak_prep_enabled`, `peak_window_start_hour` (16), `peak_window_end_hour` (20), `peak_weekdays_only` (on), `peak_months_from` (11) and `peak_months_to` (3).
- Before the window the battery holds its energy for it: when the best 30 minutes in the window (trusted at 95%) beat the current 30-minute price by more than $0.02, the look-ahead says HOLD, without the usual distance discount. A live price of $0.50 or more (a spike) still sells at once.
- Peak resell (`peak_resell_enabled`, off by default): before the window, if solar will not fill the battery, it buys only the missing energy in the cheapest 30-minute slots. A slot qualifies only when peak price x 95% x 90% round trip - `peak_resell_degradation` ($0.05) - `peak_resell_min_margin` ($0.01) is above the buy price, and `max_import_price` still caps it. The price watcher starts a run when a chosen slot begins.
- Decision notes show `peak_prep` (the window, its best price and what resell is doing), and the prompt placeholder `{{peakPrepStatus}}` carries the same text.

## 1.24.0

### Added
- Midday export penalty for tariffs such as Endeavour Energy N61 (1.9c/kWh on grid export in 10:00-14:00 above 8 kWh per calendar month). Options `midday_export_penalty` (0 = off, N61 is 0.019), `midday_export_free_kwh` (8), `midday_window_start_hour` (10) and `midday_window_end_hour` (14).
- The add-on adds up the month's window export from the telemetry samples (kept for at least 32 days now). Once less than 1 kWh of the allowance is left, the penalty is taken off every window price the export planner sees (best window, look-ahead, ramp, sell floor), so it will not sell at midday for less than the penalty costs. The export price written to Home Assistant stays on the live feed-in price scale.
- Decision notes show `midday_export` ("midday export 6.2 of 8 kWh this month - ..."), and the prompt placeholder `{{middayExportStatus}}` carries the same text.
- The weekday 16:00-20:00 bonus (+12.5c, Nov-Mar) is already in the Amber feed-in price, so no setting is needed for it.

## 1.23.0

### Changed
- Deep clean of the configuration. Defaults now agree everywhere (config.yaml, run.sh, code): `battery_capacity_kwh` 40, `ev_control_enabled` off, `ev_zero_feed_in_threshold_percent` 30. run.sh is regenerated so every option has a fallback equal to its config.yaml default, and a unit test keeps config.yaml, run.sh, the code and the translations in step.
- The decision notes now say when `max_import_price` caps your cheap or stretch price.

### Added
- New optional settings for values that were hard-coded: `hot_water_tank_temp_entity`, `hot_water_mode_entity`, `master_switch_entity`, `decision_sensor_entity`, `report_days`, `decision_log_retention_days` (defaults are the old values).
- `translations/en.yaml` (a name and description for each option in the add-on UI) and `DOCS.md`.

### Removed
- Unused code and files: `ExportPowerLimitKw`, `DeletePromptFile`, `Index.OnPostRunNow`, a committed Visual Studio cache file, and a dead `BaseUrl` launch variable.

## 1.22.0

### Added
- Look-ahead grid buying (`look_ahead_buy_enabled`, default off). Until now the stretch price only covered today's shortfall and no rule chose the cheapest slot. With this on, the system works out the energy the battery must buy to get through tonight (`floor_kWh` against what is stored, plus any car shortfall) and through tomorrow night (what the battery will hold at tomorrow's solar takeover, plus tomorrow's net Solcast solar with haircut and confidence, against what it needs at 18:00 tomorrow). It buys only that shortfall, not a full charge, and only in the cheapest 30-minute slots before it is needed (tonight's share before tomorrow's solar takeover, tomorrow night's share before tomorrow 18:00, so tomorrow's cheap midday slots count).
- `stretch_import_price` is the price ceiling: it buys when there is a need and the chosen slots are at or under the ceiling; with no need it does not buy from this rule (the `cheap_import_price` rule still buys whenever the price is at or under it and there is room); with a need but every slot above the ceiling it does not buy and the notes say so ("the cheapest slot is $0.31, above the stretch price $0.18"), so you can raise it. The existing stretch rule is replaced while this is on. `max_import_price` still caps everything.
- It buys now only when the current slot is one of the chosen slots, or the price is within `look_ahead_buy_tolerance` (default $0.01) of the cheapest chosen slot; otherwise the notes say when it is waiting for ("waiting for 11:00 (cheapest slots 11:00, 11:30, 12:00, 12:30, from $0.07)"). The price watcher starts a run when a chosen window starts, so it does not wait for the next 30-minute run.
- The decision notes and `computed.grid_buy` show the plan, and the prompt gets a short GRID BUYING line. Charge targets are the energy bought plus 2 points, within `max_import_stop_soc`; the usual guards apply (master switch, $0.05 gap below the export price, feed-in spike).

### Notes
- It reads Amber's forecast for the buy price (about 48 hours), so tomorrow's cheap slots are estimates and are re-planned at every run.
- Nothing changes unless `look_ahead_buy_enabled` is on and `stretch_import_price` is set.
## 1.20.1
- Rollback to 1.19.0

## 1.20.0

### Added
- Force grid charge. Create two helpers in Home Assistant: `input_boolean.force_grid_charge` and `input_number.force_charge_target_soc` (30-100; the option `force_charge_target_soc`, default 90, is used when the helper does not exist). While the switch is on and SOC is below the target, every run sets mode CHARGE at the maximum import price (`max_import_price`), `import_stop_soc` to the target (capped by `max_import_stop_soc`) and `import_power_limit` to at least `grid_buy_power_watts`, whatever the floor, solar, car, cheap or stretch price or the AI say. A feed-in spike does not stop it. The export price is moved up to stay $0.05 above the buy price while it charges. The switch turns itself off when the target is reached; when the buy price is above the maximum import price nothing can charge and the notes say so.
- Turning the switch on starts a run within a minute (the price watcher sees it), so the charge starts without waiting for the next 30-minute run.
- The master switch and the on-grid check still apply: with the master switch off or the grid down, nothing is forced. The decision notes and `computed.grid_buy` show "force charge on: charging to 90% at up to $0.25 (buy $0.22)".
## 1.19.0

### Added
- `input_select.ev_charge_priority` can now have an **Off** option. With Off the car counts for nothing: no car need in the prompt, the hot water Full check, grid buying or the day projection, and your own `ev_solar_grab_threshold` is left as it is ("Car priority is Off: your own threshold applies."). Before, any unknown option such as "Off" was read as Nice to Have, so the add-on kept lowering the threshold and counting the car's need while the car was meant to be idle. Add the option to the helper in Home Assistant; nothing else needs setting.

### Notes
- The add-on never starts or stops the wallbox; that is your Node-RED flow. The matching flow change (V4.1: do nothing while the car is unplugged or the priority is Off, and press Start at most once a minute) is a separate file, not part of the add-on.

## 1.18.0

### Added
- Grid buying at prices you set. Until now the battery only bought when the AI chose CHARGE and a later export covered the cost, which almost never happened (about 1.5 kWh in a week). Two prices, both off (0) by default:
  - `cheap_import_price`: buy whenever the buy price is at or under it and the battery has room. The charge target leaves room for the free solar still to come (100% minus the net solar until 18:00, never below the conserve target + 10), so cheap grid energy does not displace solar. If the battery is also short of energy the target covers the shortfall.
  - `stretch_import_price` (above the cheap price): buy at or under it only while there is a shortfall, meaning the stored energy is below `floor_kWh` (poor solar), or a plugged-in car on Must Charge or Nice to Have needs more than today''s spare solar plus the battery above the floor can supply. It buys just the shortfall (plus 2 points). A car on "Charge when you can" never counts.
- When it buys, the system sets the import values itself, whatever the AI said: mode CHARGE, `import_price` (the price rounded up to the next cent, capped by `max_import_price`), `import_stop_soc` (the target), and `import_power_limit` of at least `grid_buy_power_watts` (default 5000 W). The export price is moved up to stay $0.05 above the buy price while buying; if that is not possible within `max_export_price` the buy is cancelled and the notes say so. A feed-in spike over $1.00 skips buying. The decision notes and the new `computed.grid_buy` field say why ("cheap price: buy $0.062 is at or under $0.08 ...").
- The prompt gets a short GRID BUYING line (the prices and the current decision) so the AI''s reasoning matches what the system does. A saved custom prompt needs no change.
- The prices can also be changed without restarting by creating the helpers `input_number.cheap_import_price` and `input_number.stretch_import_price` (they override the options when they exist; set one to 0 to turn it off).
- The price watcher starts an extra run when the buy price falls to the cheap price (once per dip), so a short cheap spell is not missed between the 30-minute runs.
- New options: `cheap_import_price`, `stretch_import_price`, `grid_buy_power_watts`.

### Notes
- Starting values from your week of data: cheap $0.05, stretch about $0.14. Buying at a price above what you later sell at loses money, so the stretch price is for security (the floor and the car), not profit. Feed-in was mostly $0.09-0.15 and midday buy prices about $0.19.
- The import automation only starts when SOC is below the stop SOC minus its hysteresis, so a target at or near the current SOC buys nothing.
## 1.17.0

### Added
- Hot water Full now gives way to a charging car. The Full check subtracts the energy the car will take until 18:00 (its current power, up to what it still needs; a plugged-in Must Charge car that has not started counts at `ev_assumed_charge_kw`, default 3.7 kW) from the projected battery. With plenty of solar left the check still allows Full; with little, Full becomes Minimal (60 C), which stops the element at once when the tank is already hotter. The detail names the car ("... leaving a projected 2.4 kWh at 18:00, with the car taking about 22 kWh (charging at 3.7 kW) against the 20.8 kWh needed"). Option `ev_hot_water_guard` (default on) turns it off. This was the 23 Nov case: the car started at 3.7 kW needing 47 kWh while hot water stayed on Full.
- Car watcher: the price watcher also reads the car charger power each minute. When it rises from under 500 W to over 1 kW while hot water is on Full, an extra run starts within a minute (trigger `car`, shown in blue on the Decisions page with the reason). It needs the price watcher on (`price_watch_enabled`) and the car power entity set. Your own Home Assistant car-plug automation can stay; the two overlap safely.
- `input_number.ev_solar_grab_threshold` now follows the priority more closely (your own value is still the base and is restored when the car is done or the feature is off):
  - Must Charge: unchanged (the floor, so the car gets all the solar and may draw the battery down).
  - Charge when you can: still the battery first. New: when SOC is above the conserve target plus `ev_plenty_points` (default 20), the threshold drops to that level (never below the floor, never above the old value), so the car can also take energy from a well-charged battery.
  - Nice to Have: the threshold is lowered just enough to finish by sunset. Shortfall = the car's remaining need minus today's spare solar (remaining Solcast x 0.9 x solar_confidence minus house load). With no shortfall your value is kept (and a look-ahead HOLD still raises it, as before). The threshold is never above your value; when even the battery above the floor cannot cover the gap it goes to the floor and the reason says so.
- New options `ev_hot_water_guard`, `ev_assumed_charge_kw`, `ev_plenty_points`.

### Notes
- The car's need uses `ev_battery_kwh` and the car SOC and charge limit sensors, so those must be right for the Nice to Have rule.
- The reason for each threshold is in the decision notes (`ev_grab_reason`).
## 1.16.0

### Added
- `average_load_kw` add-on option (`Optimizer:AverageLoadKw`, 0.3-3 kW). The house load assumed overnight and as the base for the day. The default is now 0.9 kW (was a fixed 0.75 kW in code), matching the measured 0.8-0.9 kW overnight. This raises `floor_kWh` and the overnight stop SOC slightly, about 0.2 kWh per 0.1 kW per night.
- `morning_load_kw` add-on option (`Optimizer:MorningLoadKw`, 0-5 kW, 0 turns it off). The house load assumed from 06:00 until solar takes over. The default is 1.5 kW (measured: about 1.1 kW on average with spikes to 3-5 kW from showers, cooking and the hot water element). The hourly floor balance uses it for those hours, and the solar-takeover time now waits until solar covers it, so the floor rises by roughly 0.5-1 kWh. This is aimed at mornings like 22 Nov, when the battery fell to 15.8% against a 25% target.
- Both options also apply to the day projection on the dashboard.

### Notes
- To keep the old behaviour set `average_load_kw` to 0.75 and `morning_load_kw` to 0.
- The AI levers (1.15.0) can only add reserve on top of this floor, so a realistic floor matters more than the AI's extra points.
## 1.15.0

### Added
- The AI can now make judgement calls inside limits the system computes. Besides its usual answer it returns a `levers` object: `strategy` (HOLD or SELL_NOW), `forecast_trust` (0.7-1.0, discounts later forecast prices), `reserve_extra_points` (0-10 SOC points kept above the computed stop SOC), an optional `export_price`, and a one-sentence `reason`. A pure `LeverPlanner` checks every lever against the look-ahead envelope: a HOLD price never drops below live + hysteresis + margin, SELL_NOW is refused when the live price is more than $0.02 below break-even, reserve can only go up, trust is limited to 0.7-1.0, and nothing is applied when there is nothing above the floor to sell. The floor, the 20% hard floor, the spike rules, the master switch, the import safety rules and the Full hot water check stay in code.
- New option `ai_authority` (`Optimizer:AiAuthority`): `off` (previous behaviour, no levers asked for), `shadow` (the default: the AI is asked for levers and what it would have done is logged, but the code's values are applied), `on` (the levers are applied, with the matching export power limit for the chosen strategy). The Decisions page notes and a new `ai_levers` CSV column show "Shadow: AI chose SELL_NOW, export from $0.092 ...; applied HOLD, $0.131 ..." or "AI levers applied: ...". The JSONL log has an `ai_levers` object with the request, the values that would apply, the look-ahead values and every limit that was applied.
- When `ai_authority` is not `off` the prompt gets a RECENT CONTEXT block calculated by the system: the last six runs, today's and yesterday's cash, the feed-in forecast accuracy by lead time (actual minus forecast), and the measured house load by hour. The lever instructions and this block are added by the add-on after your prompt, so a saved custom prompt needs no change.

### Notes
- Suggested use: leave `ai_authority` on `shadow` for a week, then compare the logged AI choices with what was applied and the actual prices before switching to `on`.
- The AI still chooses hot water Off or Minimal; Full is decided by the system as before.

## 1.14.0

### Added
- Every decision now records why the run happened (`trigger`: scheduled, price or manual, and `trigger_reason`), in the JSONL log, `/api/decisions` and two new trailing CSV columns. The Decisions page colours the time green for the normal 30-minute run, red when the price watcher started it, and amber for a manual run (dashboard button or a call to `/api/run-now`). Price runs start their notes with "Triggered by price move: ..." and the reason (for example "feed-in $0.15 is $0.05 above its forecast $0.1"). Older entries stay uncoloured.
- `POST /api/run-now` accepts an optional `?reason=text` that shows in the notes of that manual run, so a Home Assistant automation can say why it called.

## 1.13.0 (2026-11-20)

### Added
- The Performance page's by-hour chart has a Today / Tomorrow toggle (default Tomorrow, remembered in the browser). Today shows the rest of the day with the same solar, house load, SOC and price detail, using the same projection. Hours already past are not shown; use the Daily Profit & Loss table for actuals. New `today_by_hour` list in `/api/projection`. Display only.

## 1.12.5 (2026-11-19)

### Fixed
- The import card now reads `input_number.import_price_hysteresis` (entity key `HomeAssistant:ImportPriceHysteresisEntity`; 0 if unreadable) and shows "Stops above $(import price + hysteresis) | Starts at/below $P". Display only; new `import_stop_price` field in the status JSON.

## 1.12.4 (2026-11-19)

### Changed
- Import card price row now reads "Stops above $P | Starts at/below $P" (the app has no import price hysteresis, so both are the import price). Display only.

## 1.12.3 (2026-11-19)

### Changed
- Threshold cards use two rows: SOC text on the first, price text on the second, with the Max power value larger and bold at the right, centred across both rows (wraps below on narrow widths). Display only.

## 1.12.2 (2026-11-19)

### Added
- Dashboard cards show the price thresholds beside the SOC ones (display only). Export: "Stops below $X | Starts at/above $Y | Stop at N% SOC | Starts above M% | Max W", where X is the export price minus `export_price_hysteresis` (effective_sell_floor) and Y is the export price written to Home Assistant. Import: "Starts at/below $P | Charge to N% SOC | ...", the import price written; the app has no import price hysteresis, so there is no import stop price. New `export_stop_price` field in the status JSON. No trading change.

## 1.12.1 (2026-11-19)

### Added
- Car plug sensor: new option `ev_plugged_in_entity` (default `binary_sensor.garage_ev3_ev_battery_plug`, empty = off). When it reads `off` the car's need counts as 0, the prompt's home-power text says "car not plugged in" and the EV threshold control uses your own value. `on`, unavailable or unknown keep the old behaviour (unknown is logged). New `ev_plugged_in` field in the decision log. Prompt wording is unchanged.

## 1.12.0

### Added
- Price watcher: every minute the add-on compares the live Amber prices with the forecast the last run used (no AI call). When the feed-in price is higher than its forecast for the same time, or the buy price lower, by at least `price_watch_shift_percent` (default 10%) and `price_watch_min_shift` (default $0.02/kWh), it starts an extra optimizer run, the same as `/api/run-now`. Only the useful direction counts (feed-in up, buy price down); the export and import automations already stop on their own when prices move the other way. Feed-in must be at least `min_export_price` and the buy price at most `max_import_price`.
- A cooldown (`price_watch_cooldown_minutes`, default 10) since the last run limits the extra AI calls to at most 6 an hour; a feed-in price above $1.00 only waits 1 minute. Nothing is triggered while a run is in progress or when the master switch is off. The reason is logged ("Price watcher triggers a run: ...").
- Options: `price_watch_enabled` (default true), `price_watch_shift_percent`, `price_watch_min_shift`, `price_watch_cooldown_minutes`.

### Notes
- This replaces a Home Assistant automation that calls `/api/run-now` on price moves. An automation for Amber spikes can stay; the two can overlap safely.
- The forecast snapshot (and the live prices at that moment) is read in the first minute after each run finishes. A price that is still where the last run saw it does not trigger again; it has to move at least `price_watch_min_shift` further in the useful direction.

## 1.11.1 (2026-11-19)

### Fixed
- While the look-ahead said HOLD (export_price above the live feed-in) the export limit dropped to the 1000 W minimum, so a price that arrived early or unforecast started selling at 1000 W until the next run. The limit is now sized for the moment the live price reaches export_price: the ramp allocation of the best slot(s) at or above export_price (or, when none, the surplus sold in one half-hour), plus house load, clamped to 1000 W..maximum. Tiny surpluses and no-window cases still give 1000 W; behaviour when the threshold is already met is unchanged.

## 1.11.0 (2026-11-19)

### Changed
- Price-ranked discharge ramp. `suggested_export_power_limit` is no longer capped at 5 kW (10 kW in a spike). The remaining half-hours are ranked by forecast feed-in price (live price for the current slot, 30-minute smoothing and horizon discount for later ones; slots below `effective_sell_floor` get nothing) and the surplus above `floor_kWh` (x0.95 discharge efficiency) is given to the best slots first at up to the maximum discharge power. The limit is the power the current slot (or any slot starting before the next run) needs, plus house load, rounded up to 500 W and clamped to 1000 W..maximum. It ramps up in top-priced slots and drops to 1000 W when better slots come later.
- New option `max_export_power_watts` (`Optimizer:MaxExportPowerW`, default 15000, 1000-30000) replaces the fixed caps and the old `Optimizer:ExportPowerLimitKw`. The suggested export price and look-ahead capacity use it too, so large surpluses can give a higher price than before.
- Prompt wording only (no new placeholder): rule 7 now says the limit ramps by price up to the maximum discharge power.

### Notes
- A live feed-in above $1.00 still gives the maximum power and the 22% stop SOC. The import limit still uses `max_power_watts`.

## 1.10.0 (2026-11-19)

### Added
- Car need and priority. The add-on reads the car's SOC (`ev_soc_entity`, default `sensor.garage_ev3_ev_battery_level`), the wallbox charge limit (`ev_charge_limit_entity`, default `number.garage_ev3_ac_charging_limit`) and an `input_select.ev_charge_priority` helper (Must Charge / Nice to Have / Charge when you can; `ev_priority_entity`). The energy the car still needs uses `ev_battery_kwh` (default 81). The prompt's home-power line shows the car's SOC, limit, need and priority, and the decision log records `ev_soc`, `ev_limit`, `ev_need_kwh`, `ev_priority`.
- With `ev_control_enabled` on, the priority steers the solar-grab threshold: Must Charge lowers it to the floor (the higher of 20% and the conserve target); Charge when you can raises it by the hold offset so the car only takes solar surplus (except at zero feed-in with solar to come); Nice to Have is unchanged; a car at its limit always keeps your own value.

### Notes
- A missing helper counts as Nice to Have, so nothing changes until you create it. The prompt change is a short text addition; no placeholder is added.

## 1.9.0 (2026-11-19)

### Added
- Tomorrow's forecasts now inform today's decision. The Solar Forecast line in the prompt ends with a "Tomorrow outlook": Solcast energy and peak for tomorrow, Amber feed-in and import means and best times for tomorrow, and a computed verdict on whether tomorrow's solar (after the house load, the usual haircut and `solar_confidence`) can refill the battery from the `conserve_soc_at_6am` target. It arrives through the existing `{{solarSummary}}` placeholder, so custom prompts need no edits; the default prompt has one new guidance paragraph (sell surplus tonight freely if solar will refill, otherwise only when the price clearly beats buying back).
- Tomorrow by hour on the Performance page and in `GET /api/projection` (`tomorrow`): hourly solar, house load, expected import/export (with low/high range), battery SOC and prices, starting from the SOC today's plan leaves at midnight. It also compares that with the same day if nothing were sold today (SOC at the start, peak, time full, solar spilled, imports) and gives a plain-language verdict on whether selling today costs anything tomorrow. Display only; no export is assumed for tomorrow.

### Notes
- The projection reads about 48 h of Amber forecast; if it does not reach tomorrow the last known price is held and the page says so.
- Trading behaviour is unchanged apart from the extra prompt context.

## 1.8.0 (2026-11-19)

### Added
- Car charging awareness. The add-on reads the wallbox power (`ev_power_entity`, default `sensor.wattpilot_charging_power`; empty to turn off) and records it in the telemetry samples and decision log (`ev_power_w`). While the car draws more than 200 W the prompt's house-load line says "(includes car charging X kW)" (no new placeholder, so custom prompts need no edits). Car power is taken out of the 7-day house-load profile used by the day projection, so a charging session does not inflate it (`ev_subtract_from_load`, default on; turn it off if your home-power sensor does not include the wallbox). The projection does not forecast car charging.
- Optional control of the Node-RED car flow's solar-grab threshold (`ev_control_enabled`, default off). The flow starts taking energy from the battery at `input_number.ev_solar_grab_threshold`; with this on, your value stays the base and the add-on only changes it while it matters: it adds `ev_hold_offset_percent` (default 10, up to 100%) while the look-ahead says HOLD or a discharge is planned with feed-in at or above `ev_hold_feed_in_price` (default $0.15), and lowers it to `ev_zero_feed_in_threshold_percent` (default 60, never above your value) when feed-in is zero or negative and solar is still to come. It never goes below the conserve target or 20%. If you edit the helper yourself the new value becomes the base. Turning the option off or the master switch off puts your value back. The change is shown on the Decisions page and logged (`ev_grab_*`).

### Notes
- Nothing else about trading changes. The flow's own export boost (maximum amps while exporting) still ignores prices.
- No prompt change; saved custom prompts need no edits.

## 1.7.1 (2026-11-19)

### Added
- Today's projection on the Performance page: an estimate of today's cash (AUD) made of what has been realised so far (daily P&L) plus a simulation of the rest of the day, rebuilt on every optimizer run that applies a decision. It shows export revenue, import cost, avoided import and net cash for the realised part, the remainder and the day total, a likely low/high range, the SOC now and at midnight, and the assumptions used. It is clearly labelled as an estimate and is display only: it changes no setting and is not sent to the model.
- The simulation steps through the remaining half-hour slots to midnight from the current SOC (40 kWh, about 10% round-trip loss, 20% hard floor and the floor_kWh target). Solar serves the house first, then the battery, then export; a shortfall comes from the battery, then the grid. The planned export (surplus above floor_kWh at or above the applied export price, within the export power limit) and CHARGE-mode grid charging are included. Solar is treated as curtailed when feed-in is zero or negative.
- Inputs: the Amber import and feed-in forecasts, Solcast (P50 for the base case, P10/P90 for the range) and the average house load of the last 7 complete days by half-hour, built from the telemetry samples. Days with under 12 hours of samples are ignored; with fewer than 7 days the available days are averaged, and with none the average load setting is used. The days used are shown. The range also applies the feed-in forecast bias from `forecast-bias.json` when it exists.
- Hourly bar chart on the Performance page (inline SVG, no external library): projected import and export kWh for each remaining hour of today, with a lighter extension to the high end of the low/base/high scenarios (Solcast P10/P90 and feed-in bias) as the likelihood range. Also in the projection JSON as `hourly` (`import_kwh`, `import_low_kwh`, `import_high_kwh`, and the same for export). Day-to-day variation in house load is not part of the range.
- A day selector on the Performance projection panel (today plus the 7 days before): today shows the projection, a past day shows the actual export/import kWh, cash and avoided import for the day and an hourly bar chart of actual import and export, from the logged telemetry (limited by sample retention; partial days are flagged). New `GET /api/pnl/hourly?date=yyyy-MM-dd`.
- `GET /api/projection` (latest projection, 204 until the first run) and `GET /api/projection/log?days=` (every run's projection). Each run is appended to `projections-YYYY-MM-DD.jsonl` next to the decision log (same retention) and the latest is kept in `day-projection.json`, so projections can be compared with actuals later.
- Options `Projection:Enabled` (default true) and `Projection:LoadDays` (default 7).

### Notes
- No prompt or trading behaviour change; saved custom prompts need no edits.
- Energy left in the battery at midnight and battery degradation are not valued. Samples from before the sampler started make the realised part partial.

## 1.6.6

### Changed
- The look-ahead now compares the live feed-in price (not the 30-minute average) with the best later window. It only says HOLD when the discounted later price beats the live price by more than half a cent. Before, a live price above the later forecast could still be held because the 30-minute average included the dip after a short spike, and the HOLD threshold (live + hysteresis + margin) moved up with every live rise, so the export never started. When the live price already matches or beats the later window the result is SELL NOW and the export price is capped at the live price so the export starts. Short spikes can now start an export; the export automation's price hysteresis still stops it when the price falls away.
- Feed-in above $1.00/kWh now sells down to the hard floor: `export_price` is the computed price capped at the live price and `export_stop_soc` is 22% (hard floor + 2), with the 10000 W limit as before. Before, the model's own price and stop SOC were used, and the prompt only allowed aggressive export above $2.00/kWh. The default prompt now says $1.00. Custom prompts that mention $2.00 should be changed to $1.00 (wording only; the system sets the values).
- Between $0.50 and $1.00 the look-ahead already says SELL NOW (unchanged).
## 1.6.5

### Changed
- The morning target is now the lowest SOC the battery reaches, not the SOC at exactly 06:00. The floor calculation used to stop at 06:00, but the battery keeps supplying the house until solar covers the load (about 1.1 kWh, roughly 3 points of SOC, on a typical morning). With a 25% target the battery dipped to 22%. The hourly energy balance now runs to the first 15-minute step after 06:00 where haircut solar (x 0.9 x `solar_confidence`) meets the daytime load, so a 25% target stays near 25%. Expect `floor_kWh` and the stop SOC about 1 kWh (2-3 points) higher overnight, so about the same amount less is exported on an average night.
- The solar-takeover time comes from tomorrow's Solcast forecast (`sensor.solcast_pv_forecast_forecast_tomorrow`, option `solar_forecast_tomorrow_entity`). If that forecast is unavailable the default `morning_solar_start_hour` (7.5, i.e. 07:30, range 6-10) is used. If solar never covers the load in the first four hours after 06:00 (a dark forecast), the balance runs to 10:00, which raises the floor.
- The prompt and `CONFIGURABLE_PROMPT.md` describe the target as the lowest SOC before solar takes over. Custom prompts that say "at 06:00" still work; the numbers come from the code.

### Notes
- The hot water Full check still measures the 18:00 requirement without the pre-solar dip, so it can be up to about 1 kWh more generous than the floor. Heating energy is still reserved in the floor, so exports are not affected.
- To keep the old behaviour, set `morning_solar_start_hour` to 6 and `solar_forecast_tomorrow_entity` to an entity that does not exist.

## Unreleased

### Added
- Master switch `input_boolean.amber_battery_ai_optimizer` (entity configurable via `HomeAssistant:MasterSwitchEntity`). When it is off each cycle does nothing: no AI call and no helper or hot water writes; a "skipped" line is kept in the decision log (not published to HA). A missing helper counts as on.
- The morning target now comes from `input_number.battery_conserve_at_6am` (percent, clamped 20-100, default 30 if missing; entity configurable via `HomeAssistant:ConserveAt6amEntity`) instead of the fixed 30%. It drives floor_kWh, the 18:00 requirement and the hot water check, and appears in the prompt as `{{conserveSoc}}` / the new computed value `conserve_soc_at_6am` (`{{conserveSocAt6am}}` in custom prompts).
- Custom prompts: add `- conserve_soc_at_6am = {{conserveSocAt6am}}` under COMPUTED VALUES and replace any fixed "30% at 06:00" wording with `{{conserveSocAt6am}}%`.

### Changed
- floor_kWh (and so export_stop_soc) now comes from an hourly energy balance from now to 06:00 using the Solcast hourly forecast (solar x 0.9 x confidence minus house load per 15-minute step, kept between the 20% hard floor and capacity, ending at the conserve target) instead of one lump sum of solar until 18:00, so solar that arrives late or is too small raises the stop SOC. Falls back to the old calculation if the hourly forecast is unavailable. The solar haircut is now configurable via the `solar_confidence` add-on option (`Optimizer:SolarConfidence`, 0.1-1, default 0.6; a saved options set needs it added manually). No prompt changes needed.
- The reasoning shown on the dashboard now ends with a "[System] Applied: ..." line stating whether an export is really happening (live feed-in versus the export price, SOC versus the export start SOC), so "discharging now" cannot contradict a held export. The prompt tells the model that house-load discharge is automatic in SELF CONSUME and that during HOLD it must not claim to export now. The logged ai_response is unchanged.

## 1.6.0

### Changed
- The web page is split into four pages grouped by function (Dashboard, Decisions, Performance, Prompt) with a shared layout and navigation. Content and API endpoints are unchanged.
- The prompt (section 7 and CONFIGURABLE_PROMPT.md) now tells the model that the system sets import_stop_soc to the current SOC unless the mode is CHARGE with the import price at or below the threshold, so it should not claim a high import_stop_soc to capture solar. The override layer now enforces this for every non-CHARGE mode and logs it.

## 1.5.4

### Added
- More data per decision in the decision log (JSONL, plus flat CSV columns): `telemetry` (solar power, grid import/export power, the current 5-minute import and feed-in prices, SOC, battery and home power), `active_setpoints` (the export/import helpers and the hot water mode read back from Home Assistant after the write, so the log shows what is really active, not only what was requested) and `feed_in_forecast` (the feed-in forecast points with their lead time). Any value is null when its entity is missing.
- Telemetry sampler: every 5 minutes (`telemetry_sample_minutes`, 0 turns it off) the add-on records the same telemetry to `samples-YYYY-MM-DD.jsonl`. It only reads; nothing is written to Home Assistant. Samples are kept for `DecisionLogRetentionDays`.
- Daily P&L (`daily-pnl.csv` and `daily-pnl.json` next to the decision log, `GET /api/pnl?days=&format=json|csv`, and a table on the web page): per day, kWh and $ exported and imported, avoided import (house load served by solar or the battery, valued at the import price), net cash, the average price achieved on exports, the best feed-in price of the day and the best 30-minute average. It is built from the samples (each held until the next, at most three intervals) rather than from Home Assistant history, so it needs no recorder setup and works the same on every install. It is only as accurate as the sampling interval.
- Feed-in forecast error: each decision's forecast points are compared with the price that arrived (average of the samples inside the slot) and recorded as actual minus forecast, in lead-time buckets 0-1h, 1-2h, 2-4h, 4-8h and 8h+. `forecast-errors.csv` holds the records and `forecast-bias.json` the rolling 14-day mean error and mean absolute error per bucket (also `GET /api/forecast-bias` and a table on the web page). This is recorded and shown only; it is not used in decisions.
- New options: `grid_power_entity` (default `sensor.la_sigenstor1_grid_power`), `solar_power_entity` (default `sensor.la_sigenstor1_solar_power`), `grid_power_positive_is_import` (default true; set false if the grid sensor reads positive while exporting) and `telemetry_sample_minutes` (default 5). Check the two power entity IDs against your Home Assistant, as the defaults are guesses.

### Changed
- The add-on reads `input_number.export_price_hysteresis` (default 0.02, entity configurable via `HomeAssistant:ExportPriceHysteresisEntity`) and gives the prompt `{{exportPriceHysteresis}}` and `{{effectiveSellFloor}}` (suggested price minus hysteresis). The export automation only stops below export_price - hysteresis, so selling continues down to that floor.
- On HOLD the export price is now at least live price + hysteresis + $0.005, so it prevents a start and also ends an export already running (raising the price by less would not stop it).
- `suggested_export_power_limit` now adds the current house load (the limit is a battery discharge limit that also feeds the house; grid export = limit - home load). Falls back to the old calculation when the load is unavailable; still 1000-5000 W, or 10000 W above $1.00.
- Custom prompts: add `- export_price_hysteresis = {{exportPriceHysteresis}}` and `- effective_sell_floor = {{effectiveSellFloor}}` under COMPUTED VALUES, and have Tests B and C use effective_sell_floor for energy already being sold.
- Look-ahead no longer flips to SELL NOW on short price blips. Feed-in is smoothed with a rolling 30-minute average (5-minute slots averaged, 30-minute slots as-is), so one 5-minute slot cannot win alone or trigger a sale.
- Later prices are discounted by distance: none up to 2 h, rising linearly to a 10% haircut at 4 h, and the existing haircut beyond that. The raw price is kept alongside the discounted one.
- SELL NOW only when the current price is at least the best later price + $0.015, the best later window starts within 30 minutes, the live price is $0.50 or more, or the later window cannot carry the surplus. Otherwise HOLD.
- On HOLD the suggested export price is the highest of the base suggestion, the best later price and live + $0.005, capped at the forecast maximum.
- New computed value `suggested_export_power_limit`: 10000 W if feed-in is above $1.00, otherwise the surplus spread over the best window, rounded up to 500 W and clamped to 1000-5000 W. The prompt and the override layer now use it instead of a fixed 5000 W. Add it to any saved custom prompt (see CONFIGURABLE_PROMPT.md).
- On HOLD a DISCHARGE decision is forced to SELF CONSUME so the Sigenstor automation cannot export early.
- Added the `AmberBatteryAI.Tests` xunit project covering the above.

## 1.5.2

### Changed
- The fixed "60% at 18:00" requirement is replaced by "30% SOC at 06:00 next day" (20% hard floor kept). `floor_kWh` is now the energy needed at 18:00 for the overnight load plus the 30% morning target, less the net solar still to come (after hot water). After 18:00 it is 30% plus the load until 06:00, as before.
- The `Full` hot water check uses the same requirement at 18:00 instead of 60%.
- Look-ahead export: the current feed-in price is compared with the best later forecast price (discounted for distance). No efficiency or degradation penalty is applied to waiting, because stored energy is discharged once either way. The comparison uses the live feed-in price, not the next forecast slot. When a later window pays more, the suggested export price is set above the current price so the energy is held, whatever the size of the surplus. The result (HOLD or SELL NOW) is shown in `best_feed_in_window` and the prompt.
- A CHARGE decision is changed to SELF CONSUME when the import price now is above the import threshold, since no grid charging would start; the import stop SOC is then not raised. Before, the model could label solar charging as CHARGE and the dashboard showed a charge that never happened.

## 1.5.1

### Changed
- The add-on reads `input_number.export_soc_hysteresis` and `input_number.import_soc_hysteresis` (entities configurable with `HomeAssistant:ExportSocHysteresisEntity` and `HomeAssistant:ImportSocHysteresisEntity`; 2% is used if one cannot be read) and uses them in its decisions.
- The model is told the SOC above which exporting actually starts (`export_start_soc`) and the lowest import stop SOC at which charging can start (`import_min_stop_soc`), and its DISCHARGE and CHARGE choices must respect them.
- When the model chooses CHARGE, the import stop SOC is raised to at least the current SOC plus the import hysteresis plus 1. Before, a target at or just above the current SOC meant the import automation never started.
- The export price now plans around the energy that exporting will actually sell (everything above the export stop SOC) instead of everything above the floor, which included about 0.8 kWh that is never sold.
- The dashboard shows when each automation starts, and the start SOC is saved in the decision history.

## 1.5.0

### Changed
- The suggested export price is now set so the whole surplus is sold in the best-priced forecast slots that can carry it at the export power limit (`Optimizer:ExportPowerLimitKw`, default 5 kW). A larger surplus gets a lower threshold, so it is not left unsold, and a small one still waits for the peak. Before, the price was set from a single best window whatever the surplus.
- Forecast prices are discounted by distance: none up to 4 hours, then a smooth ramp to 20% at 10 hours and beyond. A day of data showed far-ahead overnight prices coming in 10-25% below the forecast. The ramp avoids sudden steps between neighbouring slots.
- The daytime house load assumed in the battery floor drops from 1.5 kW to 1.0 kW. The measured load without the hot water element is 0.9-1.2 kW, and the element is now reserved separately, so the old value counted it twice and held back exports.
- The default `hot_water_kwh_per_deg_c` drops from 0.2 to 0.12, from measured heating (0.095-0.13 kWh per degree). If you saved a value in the add-on options, change it there; the new default does not replace a saved value.

### Added
- Temporary AI failures (HTTP 429, 500, 502, 503, 504) are retried up to 3 times, after 5, 15 and 30 seconds, before the cycle is recorded as an error. Three of 50 runs overnight failed with 503 "high demand".

## 1.4.1

### Fixed
- The battery floor now reserves the energy still needed to heat the hot water tank to 60 C (`Minimal`) whenever `Full` is not allowed, and the energy to reach 80 C when it is. Before this, nothing was reserved outside the 11:00-16:00 window or when `Full` was refused, so the battery could be exported just before the hot water started. The reserve stops at 16:30, when heating stops, and uses the live tank temperature and `hot_water_kwh_per_deg_c`.

## 1.4.0

### Added
- Hot water heats to 80 C (`Full`) on days with enough solar. The system allows `Full` only between 11:00 and 16:00, with the battery at 25% or more, and when the 18:00 battery target (60%) still holds after deducting the energy needed to heat the tank to 80 C. Otherwise the tank stays on `Minimal` (60 C). `Full` is also allowed whenever the import price is negative.
- `{{hotWaterFull}}` placeholder and a `hot_water_full_ok` line in the computed values (YES or NO, with the reason), also saved in the decision history.
- `hot_water_kwh_per_deg_c` add-on option (default 0.2): kWh needed to warm the tank by 1 C.

### Changed
- The code enforces the `Full` decision: the model's `Full` becomes `Minimal` when the check says NO, and `Full` is set when it says YES.
- While `Full` is allowed, the energy for heating is reserved in the battery floor, so exports cannot use it.
- The old rules that forced `Off` at 60 C or more and capped `Full` at 55 C are removed (`Minimal` now stops at 60 C and `Full` at 80 C).

## 1.3.2

### Added
- Hot water control: reads the tank temperature sensor and writes the hot water mode (`Off`, `Minimal`, `Full`) to an `input_select` entity.
- `{{hotWaterTemp}}` placeholder, plus help text for all computed placeholders, in the prompt editor.
- Copy Prompt button on the dashboard to copy the latest prompt to the clipboard.
- Computed values sent to the model: `floorKwh`, `surplusKwh`, `bestWindow` and `suggestedExportPrice`.

### Changed
- Export override now uses the suggested export price and sets the export stop SoC to the floor plus 2%.
- Feed-in spikes above $1.00 keep the model's values, with the export stop SoC kept at 20% or higher.
- Battery floor is time-aware: it is based on remaining solar before 18:00 and on the expected overnight load after 18:00.

### Fixed
- Duplicate 10:00 timestamp in the Amber price lists.
- Export price falls back to 9.99 (clamped to the maximum export price) when the floor or suggested price cannot be parsed.

## 1.3.1

- Previous release.
