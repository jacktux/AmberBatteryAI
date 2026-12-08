# Amber Battery AI Optimizer

Every option has a name and description on the add-on Configuration tab (`translations/en.yaml`). Highlights:

- **Entities**: battery, price, solar, grid, hot water, master switch and decision sensor entity IDs. Optional ones may be left at their defaults.
- **Export**: `min/max_export_price`, `min/max_export_stop_soc`, `max_export_power_watts`.
- **Import / grid buying**: `max_import_price` caps every price the add-on will pay (cheap, stretch, look-ahead, force). `cheap_import_price` and `stretch_import_price` (0 = off) choose when to buy; `look_ahead_buy_enabled` buys only the needed energy in the cheapest slots. `max_power_watts` is the import power limit and `grid_buy_power_watts` the buy rate.
- **Price watcher**: `price_watch_*` start an early run when live prices move away from the forecast.
- **AI**: `ai_authority` is off, shadow (log only) or on.
- **Automation deployment**: `deploy_automations` (off by default) pushes the bundled Home Assistant automations (the `id` of each automation is set in the bundled file, so existing ones with that ID are updated in place) on each start and reloads automations. It creates the Force car helpers, `input_boolean.hot_water_reached_80_today` and `input_boolean.pv_export_limit_override` when missing, logs other missing helpers, never duplicates an existing automation with the same name, and does not overwrite one you edited unless the bundled version changed. The PV override starts off; when on it releases the PV limit and may allow negative-price exports. With deployment off, it is optional: create a Toggle helper named `PV export limit override` in Settings > Devices & services > Helpers, with icon `mdi:solar-power`, and leave it off. Use `automation_entity_overrides` (`old.entity=new.entity`, comma separated) to adapt entity IDs not covered by an add-on option; check the add-on log for what was deployed.
- **Car**: `ev_*` options let the add-on steer the Node-RED solar-grab threshold from the car priority helper.

The prompt is editable on the dashboard; see `CONFIGURABLE_PROMPT.md` for placeholders.