# Changelog

## 1.8.0 — 2026-12-20

### Added

- **`nt_data_export` / `POST /data/export`** (`addon/NT8Bridge.DataExport.cs`): exports bars already
  saved in NinjaTrader's repository/cache to CSV or JSON. One job runs at a time. `interval` accepts
  `minute:1..1440`, `tick:1` and `day:1`; dates are inclusive. The loader deliberately passes
  `LookupPolicies.Repository` without `Provider`, so a missing day never becomes a silent historical
  download. The export places no orders, touches no account and changes no chart. Files are streamed
  through a `.partial` sibling, include the export id and UTC queue timestamp and are never overwritten. Each completed
  export writes a provenance sidecar with rows, bytes, sha256, first/last bar time, machine and
  versions. Bar times are exactly what NinjaTrader's loaded Bars series returns. No timezone
  conversion is applied. `tick:1` and `minute:1` are day-chunked to bound memory. Output windows are
  disjoint calendar days while each repository query looks three days ahead, because CME evening rows
  stamped on one day can belong to a later trading session. The strict window clamp keeps those rows
  exactly once, including evening rows stamped on the inclusive end date, and a backward timestamp fails
  the export rather than silently writing corrupt data. Wider intervals use one request so bar boundaries
  do not change.

### Fixed

- **`POST /data/download` store verification used NinjaTrader's resolved symbol** (`NQH7`) instead of the
  requested contract folder (`NQ 03-27`). Downloads could write the correct `.ncd` files and still be reported
  as failed, then be downloaded again because skip detection looked in the wrong folder. The job now preserves
  the requested name for store verification and reports the resolved symbol separately as
  `instrumentResolved`.


## 1.7.0 — 2026-11-29

Python only: the AddOn is unchanged and still reports `addonVersion` 1.6.0.

### Added

- **`nt_nrd_book`** (`server/nt8_mcp/nrd_book.py`, local only): rebuilds the order book from
  Market Replay `.nrd` files, one snapshot per step (default 1 s), with the resting size at every
  depth level, and saves it as `.npz`. `nrd_book.grid` gives size per price, `nrd_book.shade` a
  heatmap shade. NinjaTrader need not run. Uses NinjaTrader's position ladder for both feed formats
  (checked against the file's own best bid / ask: 98% of seconds on a real ES session).

## 1.6.0 — 2026-10-23

### Added

- **`nt_workspace_switch`, `nt_workspace_open`, `nt_workspace_close`, `nt_workspace_save_as`** /
  `POST /workspace/{switch,open,close,saveAs}` (`addon/NT8Bridge.Workspace.cs`): switch, open, close
  and save-as a workspace with NinjaTrader's own `WorkspaceOptions` methods on the Control Center's
  thread — no menu, no dialog, no mouse. `open` takes any `<name>.xml` in the workspaces folder, also
  one the Workspaces menu does not list yet. `close` never passes `removing:true` (nothing is
  deleted) and answers NinjaTrader's own "Save Workspace" prompt for that workspace inside the
  process (button automation peer `Invoke`): No for `save:false`, Yes for `save:true`; `prompt`
  says which, and a prompt it cannot answer in ~10 s is a `504` left for the user. It refuses the
  only open workspace and a workspace whose Strategies-grid rows hold an enabled or running
  strategy. `saveAs` refuses an existing file without `overwrite:true` and, like the menu's Save As,
  renames the open workspace (`renamed`). Every route refuses while a modal is open and answers
  with a read-back (`active`, `open`, `observed`). Live-tested 2026-10-22 on 8.1.8.4: open, switch,
  saveAs, reload.

- **`nt_grid_disable`** / `POST /desk/gridDisable` (`addon/NT8BridgeDesk.cs`): disables ONE existing
  Strategies-grid row by strategyId with the grid's own `StrategyDisable`, and keeps the row, so
  `nt_grid_enable` can turn it back on (`nt_strategy_stop` removes the row). No flatten, no cancel
  of its own. Same gates as `nt_grid_enable`: Simulator/Playback only, allowlist, NT8 lock, dry run +
  signed one-shot confirm, `orders.enabled`. An already-disabled row answers `alreadyDisabled: true`
  and nothing runs. `before` / `after` show enabled, state, position and working orders.
  **`nt_grid_disable_all`** (MCP only) runs it over a list of ids under one MCP-signed confirm, with
  each row's own AddOn dry run + confirm.
- **`nt_editor_open`** / `POST /editor/open` (new `addon/NT8Bridge.Editor.cs`): opens the NinjaScript
  Editor as Control Center > New > NinjaScript Editor does, so `nt_compile_f5` no longer needs a human
  click. Idempotent; compiles, saves and closes nothing. `nt_compile_f5`'s no-editor error now says
  to call it first.
- **`NT8_MCP_REQUIRE_PUSHED=1`** (environment, off by default): `nt_install` and `nt_install_addon`
  refuse a file that is not in a git repo, not committed, or whose branch is not pushed, and copy
  nothing. For a desk where only pushed code may reach the live charts: `nt_check`, commit, push, install.

### Fixed

- **`nt_chart_reload`** / `POST /chart/{id}/reload` did nothing (8.1.8.4): it raised `Click` on a
  command-bound menu item, which runs no command. It now executes NinjaTrader's
  `ChartCommands.ReloadNinjaScript` routed command on the chart's thread and reports what it
  observed: `reloaded` (an instance replaced or its state changed), `before` / `after` per script,
  `statesSeen`, `settled`. New refusals (`409`): a modal is open, the chart has an enabled strategy
  (a reload restarts it), the command cannot execute. Verified live 2026-10-22 (8.1.8.4): an SMA
  went from `Finalized` to a new instance in `Historical`, via the menu item's Command.

### Changed

- **`nt_leg_decisions`** reads the last N dates per leg and uses CME session days for `noLineToday`.
  `NT8MCP_DECISIONS_DIR` overrides the decisions folder; the header line is optional, commas are
  allowed in `inputs`, and a missing or unreadable file is flagged per leg.

## 1.5.0 — 2026-09-30

### Sim desk

Tools for the day after a platform crash, when the Control Center Strategies grid comes back with
every strategy disabled, stale rows and orphaned working orders. The writes are Simulator/Playback
only, need `orders.enabled`, a dry run and a signed one-shot confirm, and the local NT8 lock. Full
contract: `docs/api/desk.md`.

- **`nt_desk_status`** (read): process start, the last Session Break, connections, expected legs
  vs enabled vs Realtime, duplicates, orphaned orders, trace age, and legs silent past their
  decision time.
- **`nt_cancel_orphans`**: cancels every working order whose owning strategy instance is dead,
  under one plan and one confirm.
- **`nt_grid_remove`**: removes one disabled, dead Strategies-grid row that this server did not
  start.
- **`nt_grid_enable`**: re-enables one existing row, only when its (strategy, account, instrument)
  is in the allowlist file `desk_legs.json` (outside the repository; no file = always refused) and
  no other row of the same (strategy, account) is enabled or alive.
- **`nt_desk_recover`**: restart recovery in one call. The dry run lists every allowlisted leg with
  no enabled/Realtime row and the one disabled, dead row it would enable; a leg with 0 or more than
  1 candidate rows is refused, never guessed. One confirm enables them all, then the grid is read
  again: only Realtime counts as enabled.
- **`nt_leg_decisions`** (read): the last lines of each leg's own decisions file
  (`nt8mcp\decisions\<strategy>_<account>.csv`, columns `date_et,time_et,decision,reason,inputs`).
  A leg with an optional `"decision_time": "HH:MM"` (ET) in `desk_legs.json` is flagged
  `noLineToday` past that time on a weekday with no line for today; `nt_desk_status` lists it under
  `silentLegs`.
- **`nt_crash_report`** (read): the trace lines before the last Session Break, and the Windows
  events 41/1074/6008/1000/1026 around it.
- **`nt_lock`**: takes, renews or releases the local NT8 lock (`nt8.lock`, holder + expiry,
  `NT8MCP_LOCK_FILE` overrides) that the three writes above need.
- **Strategy and owner ids.** `GET /strategies/running` rows carry `strategyId`, `liveState`,
  `instanceAlive` and `startedByBridge`. Order rows in `GET /account` and `GET /orders/status`, and
  the `/orders/cancel` plan, carry `ownerStrategyId`, `ownerState` and `ownerAlive`. A strategy
  owner reads `strategy <name> #<id> alive|dead`; when `GetOwnerStrategy()` answers null (a
  disabled, terminated instance) the owner is found in every instance's own `Orders`.
- New AddOn paths: `GET /desk/orphans`, `POST /desk/cancelOrphans`, `POST /desk/gridRemove`,
  `POST /desk/gridEnable`.

### Lint

- **`nt_lint`** (MCP and `scripts/nt_lint.py`, no AddOn needed): a static NinjaScript hazard scan.
  NT01 cross-instrument series in an indicator (use `BarsRequest`), NT02 market depth subscribed
  on a pool thread with no `Dispatcher.Run`, NT03 `Thread.Suspend/Resume/Abort`, NT04 file writes
  reached from a data event with no `State.Realtime` guard, NT04N any network call, NT05 strategy
  entries with no cancel of its own working orders when it leaves Realtime, NT06 unguarded `Print`
  in `OnBarUpdate`/`OnMarketData`, NT07 Process/Registry/Delete/Exit, NT08 synchronous
  `Dispatcher.Invoke` from a data event, NT09 invisible Unicode and encoded blobs. Comments and
  strings are blanked before the scan. Per finding: rule, line, severity, fix hint. See
  `docs/api/lint.md`.

### Match

- **`nt_match`** (MCP only, no new AddOn path): the NT8 trade match. Compares NinjaTrader's trades
  (an exported CSV/JSON, a status doc, a backtest id, a saved run, or a new `nt_backtest` run) with
  a research reference CSV, per entry. Scale-out rows are grouped into one entry. Pairs by session
  date + side (+ entry time within `entry_tol_min`), then checks the entry price, the exit type
  (target/stop/time/other) and the exit price within `price_tol_ticks`. Exit mismatches are
  checked on 1-minute bars (`bars_csv` or `nt_bars`) for a stop and a target inside one bar
  ("ambiguous"); 08:30/10:00/14:00 minutes are flagged. Returns % on date + side, % on full
  outcome with and without the ambiguous rows, a per-mismatch table and PASS/FAIL against a
  threshold (default 95%). Reference column names map through `columns`. See `docs/api/match.md`.

### Strategy start on Sim

- **`POST /strategy/start` takes `breakAtEod` and `tradingHours`.** `breakAtEod` (default `true`)
  sets the Strategies dialog's own "Break at EOD" — the same default a chartless backtest uses, so
  a live run builds the bars its backtest did; without it, 10/30/60-minute bars can drift off the
  hour after an early close. `tradingHours` names a trading hours template (for example
  `"CME US Index Futures ETH"`); omitted, the instrument's own applies, and an unknown name is a
  `400`. Both are in the signed plan and in the response; the plan also reports what the configured
  strategy reads them back as (`breakAtEodObserved`, `tradingHoursObserved`). MCP:
  `nt_strategy_start(..., break_at_eod=None, trading_hours=None)`.
- **A strategy run survives a NinjaScript recompile.** Every start and stop writes the active runs
  to `strategy_runs.json` under NinjaTrader's user data folder; the first `/strategy` call after a
  reload takes each one back under its original id, as long as an instance with that run's
  strategy id is still running on the same Simulator or Playback account (the provider check runs
  again — the file is never trusted on its own). A run that does not pass keeps its grid row and is
  disabled there by hand. `GET /strategy/running` rows gain `readopted`, and `breakAtEod` /
  `tradingHours` (what the run asked for) next to `barsBreakAtEod` / `barsTradingHours` (what the
  live bars were built with).
- **`nt_backtest` takes `break_at_eod`** ("Break at EOD"). Omitted, it is the chart's own setting
  with `chart=`, else `true`, what a new chart or a Strategy Analyzer series uses. The status doc
  echoes it as `breakAtEod`.

### Changed

- **`orders.enabled` does not expire.** The arming file for order entry, ATM strategies,
  strategies-on-Sim and the Playback controls stays armed until you delete it. `GET /orders/status`
  still reports `flagAgeHours`; `flagMaxAgeHours` is gone. `ops.enabled` is unchanged: ignored
  after 24 hours.
- **Order entry, ATM and strategy start/stop do not refuse because a connection is up.**
  `/orders/*`, `/atm/*`, `/strategy/start` and `/strategy/stop` never answer `409` for a live
  connection and never report `refusedLive`. The Simulator/Playback provider check keeps real money
  out of reach: it refuses every account a broker connection owns, whatever else is Connected. A
  broker connection is often the price feed of a Simulator account. `GET /orders/status` and
  `GET /atm/status` drop `postsRefused`; both still report `anyLive`. A bracket's exits after a
  fill are logged `bracketExits` / `bracketExitsPartial`, or `bracketDisarmed` when
  `orders.enabled` is absent; `bracketLiveConnection` is gone.
- **`POST /ops/flatten` flattens a Simulator or Playback account whatever connection is up.** Its
  live-connection guard applies only to a non-Simulator account (reachable only through
  `ops.live`); the account checks run first. `POST /ops/reconnect` is unchanged: refused while any
  such connection is up. `GET /ops/status` drops `postsRefused`.
- The Playback arming message reads `orders.enabled is absent`.

### Fixes

- **A strategy start is not reported as failed while it runs.** `POST /strategy/start` waits for
  the instance NinjaTrader really runs (it enables a copy of the one it is handed) before it
  answers; a fast load could answer `502 strategyUnverified` for a running strategy.
  `nt_strategy_start` and `nt_strategy_stop` wait up to 60 s for that answer.
- **`realtimeTrades` matches `realizedPnL`.** `GET /strategy/running` counts real-time trades from
  `TradesCount`, not from the in-memory trade collection, which stays empty for a live run.
- **Indicator plots in multi-series indicators.** `nt_indicators` reads plot values off
  `BarsArray[0]`: in a multi-series indicator `Bars` follows the series that updated last, so
  every value read null. Each plot also carries `last`, its newest valid point, because an
  `OnBarClose` indicator has no value on the forming bar.

### Known limitations

- `nt_grid_enable` re-enables an existing row. NinjaTrader keeps a re-enabled strategy on its old
  compiled code: after a recompile, remove the row and add the strategy again to run the new code.
- The Sim desk writes rely on NinjaTrader behaviour that is not documented (what
  `GetOwnerStrategy()` and a strategy's `Orders` return for a terminated instance, what
  `StrategyEnable` does with an existing row). Read `nt_desk_status` and the dry run before the
  first confirm.
- The NT8 lock is advisory, enforced in the MCP server. It coordinates agents that share one
  NinjaTrader; it is not a security gate, and the AddOn does not check it.
- `nt_match` compares exit prices as given: a reference that records a time exit at a different bar
  will differ.
- `nt_lint` is a pattern scan, not a compiler: it can miss a hazard built through indirection, and
  a finding can be a false alarm. Read each one.

## 1.4.0 — 2026-09-20

### Added

- **Order module: brackets, close, reverse, and manage-any-order.** `nt_order_bracket` sends an
  entry plus a stop and any number of targets under one plan and one confirm; exits are sized to
  the entry's real fill, not the requested quantity. `nt_position_close` and `nt_position_reverse`
  cancel one instrument's working orders on one account, then flatten it (`reverse` also enters
  the same quantity the other way). `nt_order_change` and `nt_order_cancel` now reach **any**
  working order on a Simulator/Playback account — a running strategy's stop, an ATM's target, a
  hand-placed order — and the plan names its owner (`module` / `strategy <name>` / `atm` /
  `manual`). **One OCO pair per target**, because NinjaTrader cancels every other live order in an
  OCO group when one fills or is cancelled: cancelling a target also cancels its own paired stop,
  never a sibling pair's. Caps raised to 10 contracts per order / 20 working orders per account /
  60 submits per minute, with config-file ceilings of 100 / 100 / 600. Full contract:
  `docs/api/orders.md`.
- **ATM strategies on Sim (opt-in, Simulator only)**: `nt_atm_templates`, `nt_atm_status`,
  `nt_atm_start`, `nt_atm_close`, `nt_atm_change` — one entry order under a saved ATM template,
  with NinjaTrader arming and managing that template's stop and target. Same gate chain as the
  order module. Full contract: `docs/api/atm.md`.
- **Strategies on Sim (opt-in)**: `nt_strategy_start` adds a strategy to NinjaTrader's own Control
  Center Strategies grid, enabled, on a Simulator/Playback account, so the user sees the row and
  can disable it by hand; `nt_strategy_stop` disables it and reports the position and working
  orders left behind (it does not flatten); `nt_strategy_runs` reads state, position, working
  orders and realized P&L for what this server started. Full contract: `docs/api/strategyrun.md`.
- **Playback control and the replay bench (opt-in)**: `nt_playback_seek`, `nt_playback_speed` and
  `nt_playback_run` (a bounded run job: from/to/speed, always pauses at the end) drive the Market
  Replay clock, gated by the same `orders.enabled` file, a Connected Playback connection, no
  exposure on any non-Playback account, and no modal dialog. Proven: 3 replay hours in 55 s at
  200x with a strategy running on Playback101, 19 fills collected. Full contract:
  `docs/api/playback.md`.
- **`nt_reconcile`**: pairs a backtest's trades with a Market Replay run's real fills and reports
  matched pairs (with price/time deltas), fills only on one side, and a plain verdict. A backtest
  stamps a trade at the bar's close time and a replay fill at the real time, so up to one bar of
  time difference is normal (`tolerance_seconds`); a large price difference points at the
  historical and replay stores holding different data for that day, not a fill-model bug. Full
  contract: `docs/api/reconcile.md`.
- **Chart control**: `nt_chart_indicator_add` / `nt_chart_indicator_remove` add or remove an
  indicator on a chart (remove of one this module did not add needs `force`); `nt_chart_set_series`
  changes a chart's instrument and/or bar period (refused with an enabled strategy attached);
  `nt_chart_scroll_to` moves the visible window to a time; `nt_trade_shot` scrolls to a trade's
  entry and screenshots it. None of these touch an account or need an arming file. Full contract:
  `docs/api/chartcontrol.md`.

### Changed

- 79 tools (57 + 22).
- README/API.md: the order module's summary no longer says "it changes and cancels only the
  orders it placed itself" — it can now manage any working order on a Simulator/Playback account,
  and the caps/ceilings numbers are updated to 10/20/60 and 100/100/600.
- `docs/api/playback.md` "Status": seek, speed and the run driver are exercised on NinjaTrader
  8.1.8.2 (see Added, above).
- `docs/api/chartcontrol.md` "Status": indicator add/remove and scroll are exercised on NinjaTrader
  8.1.8.2. A series change can be undone exactly with `restore`.

### Fixed

- **A single-series backtest with High fill resolution ended as `error` in 1.3.1** although the run
  had happened: the check after the run counted the fill series NinjaTrader adds for High as a
  second data series. Multi-series + High is now refused BEFORE the run, on a throwaway instance
  that counts only the series the strategy itself adds, so NinjaTrader never shows its dialog;
  single-series + High runs.
- Every dry run on a Playback account says when the replay is paused (`replayWarning`): nothing
  fills there until the replay clock moves.

- **Rollover warning on backtests.** A backtest of a dated futures contract whose window starts
  before that contract became the front month now carries a `rollover:` warning with the date.
  Observed with a broker data feed: the minute history stored for the December contract on a day
  before the rollover held the same prices as the September contract's, a calendar spread away
  from the December prices a Market Replay recording of that day held.
- The "connect a data provider" warning compared times and not dates, so it fired on every full
  day (a session ends before midnight). It now fires only when whole days are missing.

### Known limitations

- An order that was created but never sent (for example after a failed ATM start on a build
  before this one) stays in NinjaTrader's account as `Initialized` / `CancelPending` until
  NinjaTrader restarts. The exposure guards count it as a working order on purpose; restart
  NinjaTrader to clear it.
- `nt_chart_set_series(restore=True)` forgets the original series after a NinjaScript reload.
- A resting bracket's exits do not survive a NinjaScript reload: the bracket watcher is a static
  that a hot reload discards, so a resting entry submitted before a reload gets no exits.
- A part-filled resting entry is protected only once it reaches a terminal state (`Filled`,
  `Cancelled` or `Rejected`); one that part-fills and keeps resting is not protected until then.
- Strategies started by `nt_strategy_start` are not re-adopted by id after a NinjaScript reload:
  they keep running and keep their Control Center grid row, but `nt_strategy_stop` can no longer
  reach them by the id this server returned — disable them by hand in the grid instead.

## 1.3.1 — 2026-09-19

### Fixed

- **A backtest that never ran can no longer report `done`.** A strategy that never started, no
  bars loaded, or a multi-series strategy asked for High fill resolution ends as `state:"error"`
  with the reason (NinjaTrader's own dialog text when there is one). A continuous-contract name
  is refused with a `400` before the job is queued.
- Backtest `output` now holds the lines the run printed (read from the output ring by cursor);
  `null` plus `outputNote` when they could not be captured, never a false `[]`.
- `sharpe` and `profitFactor` are `null` on fewer than two trades.
- **`nt_optimize` and `nt_walkforward` model costs**: `slippage_ticks`, `commission_template`,
  `include_commission`, `fill_resolution*`, `fill_limit_on_touch` go to every inner backtest and
  are echoed in `costs`. A failed inner run is an error row, never a zero-profit result.
- **`nt_data_download` works on a broker data feed.** The historical fetch now uses the bars
  request a backtest makes (merge policy `DoNotMerge`); the earlier request returned no bars.
  A failure names the route it used.

### Added

- `equity` on every backtest: cumulative net profit per closed trade, by exit time.
- `nt_walkforward` / `nt_optimize`: `include_trades=False` by default and a compact per-window
  `table`; the response schema is in `docs/api/optimize.md`.
- `nt_analyze`: breakdowns by month (exit time), weekday, hour, side, MAE / MFE, streaks,
  drawdown with start / trough / recovery, time under water.
- Run registry: every finished `nt_backtest` is saved with its request, costs, data window and a
  hash of the strategy source. `nt_runs`, `nt_run`, `nt_run_compare`.
- `nt_api_search` / `nt_api`: real NinjaScript signatures by reflection on the loaded assemblies.
- `nt_data_probe`: how far back the connected provider serves an instrument.
- `nt_data_coverage` reports NinjaTrader's bars cache for the instrument's contract chain.
- `nt_status` adds an out-of-band check from Python (disk dates and installed files against the
  repo), so a stale AddOn cannot vouch for itself.

### Changed

- `/data/download` needs no arming file any more (a download moves no money). It is still
  refused without a real data provider connected and while any account has a position or a
  working order. 57 tools (50 + 7).

## 1.3.0 — 2026-09-19

### Added

- **Order entry on Simulator and Playback accounts only**, as its own opt-in module
  (`addon/NT8BridgeOrders.cs`), disarmed by default: `GET /orders/status`, `POST /orders/submit`,
  `POST /orders/change`, `POST /orders/cancel`, and the tools `nt_order_submit`, `nt_order_change`,
  `nt_order_cancel`. Market, Limit, StopMarket and StopLimit; one account, one instrument, one
  order per call. Full contract: `docs/api/orders.md`.
- Its gates: the arming file `orders.enabled` (24 h, separate from `ops.enabled` in both
  directions); accounts judged by provider, never by name, with the Backtest account refused;
  refused while any order-routing connection to a real broker is up; dry run, then a signed,
  single-use, 30-second confirm over the exact plan; caps of 2 contracts per order, 5 working
  orders per account and 6 orders per minute, adjustable through `nt8mcp\orders.config.json` up to
  the code ceilings 10 / 20 / 30; change and cancel only for orders the module placed; an audit
  line for every armed call in `nt8mcp\orders.jsonl`, written before a confirmed action runs.
- **There is no live-account switch** in the order module: it never reads `ops.live`.
- `scripts/smoke.d/91-orders.sh`: disarmed-state checks only; it never arms and never submits.

### Changed

- README: "Why there is no order entry (yet)" is now "Order entry: Simulator only, off by
  default". 50 tools (47 + 3).

### Known limitations

- A NinjaScript reload clears the orders-per-minute count. The other two caps read live state.
- No brackets, ATM strategies or OCO orders.

## 1.2.0 — 2026-09-19

Merge of read-only and dev-loop capability from
[`eman007/cli-nt-bridge`](https://github.com/eman007/cli-nt-bridge) (MIT). See `NOTICE` for
attribution and `docs/api/*.md` for the full contract of each item below.

### Added

- `nt8` CLI entry point (`nt8 <tool> --k v ...`) over the existing MCP tool functions; bare `nt8`
  prints the tool list. Exit codes: `0` did it, `1` could not reach the AddOn, `2` refused/unknown
  tool.
- `GET /data/coverage` (`nt_data_coverage`): which days the local `tick`/`minute`/`day`/`replay`
  stores actually hold for an instrument, before running a backtest or a download against it.
- `POST /backtest` gains `fillResolution`, `fillResolutionType`/`Value`, `slippageTicks`,
  `commissionTemplate`, `includeCommission`, `fillLimitOnTouch`, `maxTrades`, each read back and
  echoed so a job document says what it actually ran with.
- `/health` hardening (`pid`, `assemblyBuiltUtc`, `standingModal`, …), `GET /ntstatus`
  (`nt_status`, is the running assembly newer than the newest `.cs` on disk), `GET /compat`
  (`nt_compat`, the reflection-resolution table for every member this repo binds by name).
- `GET /feedhealth` (`nt_feedhealth`): last-tick age per instrument, using
  `Instrument.HasSeenMarketData` to tell "never ticked" from "feed went dark" — no subscription
  is created.
- `GET /connections` (`nt_connections`): the union of configured and actually-running
  connections (including brokerage logins, which a configured-only read misses), each with a
  `dropClass` (`connected`/`user`/`inadvertent`/`failed`) computed from
  `ConnectionStatusUpdate`, not guessed from the account name.
- `nt_nrd_export`: offline `.nrd` (Market Replay) decoder to Parquet, with its integrity
  cross-check, truncated-file salvage and atomic commit intact. Needs the `parquet` extra
  (`numpy`, `pyarrow`).
- `POST /compile` (`nt_compile`) and `POST /compile?reload=1` (`nt_reload_assembly`, a separate
  tool on purpose, never a flag): compiles the whole `bin\Custom` tree through NinjaTrader's own
  Roslyn compiler with no NinjaScript Editor window open, returning structured
  `{file,line,column,code,message}` instead of a screenshot. The reload form refuses while a
  live order-routing connection is up; the tool exposes no way to override that. The F5 +
  Editor-window path (`nt_compile_f5`) is kept as the cold-start fallback.
- `GET /output` (event ring, `nt_output`) and `GET /nt-log` (`nt_log`): both read from an
  in-process ring fed by `Output.OutputEvent`/`Cbi.Log.LogEvent`, so they answer in milliseconds
  with the Output window closed or the UI thread wedged. The old window-scrape behaviour is kept
  as `nt_output_window`, a fallback for when the ring is empty.
- `nt_report`: equity curve, underwater drawdown and a trade-P&L histogram as a one-page PDF (or
  stats alone), computed from a finished backtest's own trade list. Needs the `report` extra
  (`matplotlib`).
- `GET /workspace` (`nt_workspace`): every window the AddOn can see, with each chart's
  indicators/strategies and their `State`, so a silently-disabled strategy is visible without
  opening the chart.
- `GET /strategies/running` (`nt_strategies_running`): reads the Control Center's Strategies grid
  (population a chart walk cannot see) by reflection, `?materialize=1` to force the tab into the
  visual tree and restore the user's tab afterwards.
- `GET /templates` and `nt_backtest(..., template=...)`: NinjaTrader's own saved strategy
  templates as defaults for a backtest, so instrument/dates/inputs cannot drift from what the GUI
  runs.
- `nt_windows` gains geometry (`hwnd`, position, size, minimized/maximized); an in-AddOn
  `POST /screenshot` (`nt_shot`, `nt_window_shot`) captures a window with `PrintWindow` without
  fronting or restoring it. `scripts/shot.ps1` is kept as the fallback for the rare window
  `PrintWindow` cannot read.
- `GET /executions` and `GET /performance` (`nt_executions`, `nt_performance`): real fills and
  round-trip performance for a live/Sim account, with a labelled commission reconstruction when
  NinjaTrader's own per-fill commission reads back 0.
- `nt_optimize` / `nt_walkforward`: a Python grid loop and date-sliced walk-forward over the
  existing, proven `/backtest` — zero new NinjaTrader surface, same numbers as a Strategy-Analyzer
  run.
- `POST /data/download` (opt-in): downloads Market Replay and historical tick/minute/day data on
  its own worker thread. Gated by an arming flag plus a real-data-connection precondition plus an
  exposure check (refuses while any account but Backtest has an open position or a working
  order).
- `GET /playback` (`nt_playback`, read side only): whether the Market Replay transport is
  connected, loaded, parked or running, and optional bounded coverage scanning.
- Opt-in, disarmed-by-default ops module (see "Ops module" in `README.md` and
  `docs/api/ops.md`): `nt_flatten` (the only order-touching MCP tool in this repository), plus
  two local, non-MCP processes (`python -m nt8_mcp.watch`, a naked-position watchdog with a
  quantity/side protective-stop test; `python -m nt8_mcp.connwatch` / `python -m nt8_mcp.restart`,
  a connection guardian and a restart CLI).
- Test suite: `fake_addon.py` fixture, `.cs` load-vs-compile fixtures (never installed into
  `bin\Custom`), a scripted-clock poll-loop test, and a CLI exit-path test per outcome.

### Changed

- `Ui<T>()` throws on a dispatcher timeout instead of silently returning `default(T)`, which used
  to serialize as an indistinguishable document of zeros and nulls.
- `nt_install`'s generated-region strip now anchors on the real `#region` marker with a regex and
  writes a `.bak` first, instead of truncating a file at the first substring match of a header
  comment.
- `/health.standingModal`: reports a blocking `MessageBox` by title instead of leaving every
  caller to time out guessing why the UI thread will not answer.
- Account/feed read quick wins: per-position `unrealized` P&L, `CancelSubmitted` counted as a
  working order, and a null-on-failure discipline (`SafeStr`/`SafeInt`/`SafeNum`) so a failed read
  degrades to `null`, never a misleading `0`.
- Bridge reload survival: the AddOn restarts itself on `State.Configure`, not only from a Control
  Center window event, with a bounded rebind retry and a reseeded window/chart registry, so a hot
  reload after installing a `.cs` file no longer leaves the bridge dead or serving stale statics.

### Fixed

- `GET /account?name=X` read failures now degrade to `null`, never a misleading `0`; a `404` is
  returned for an unknown account name instead of a bare `500`.
- `/backtest`'s `DateTimeKind` handling no longer silently collapses every intraday
  `/executions`/`/performance` pull to a ~3-day in-memory window.
- `POST /backtest`'s 202 body always echoes the literal `"state":"queued"` instead of re-reading
  job state, which could already have moved to `running`/`done` by the time the HTTP thread read
  it.
- `JGetStr`/`JGetBool`/`JGetInt` now throw a validation error (400) when a key is present with the
  wrong JSON type, instead of silently returning a default that could run a backtest with the
  wrong settings and report a plausible but wrong summary.
- Backtest job lifecycle races: terminal state transitions are compare-and-set so a cancel or
  timeout firing at the same moment as a normal finish can no longer relabel an already-settled
  result; `finishedAt` is now set before the state flip so a reader can never observe `state:done`
  with `finishedAt:null`.
- `GET /strategies` now tears down each probe instance instead of leaking one un-finalized
  strategy per call.

### Security

- Opt-in, disarmed-by-default ops module: every `/ops/*` endpoint answers `403` until an arming
  file is created, acts on Simulator accounts only unless a second file is present, runs as a dry
  run unless the caller returns a signed, time-boxed confirm string, and writes an audit log. See
  `docs/api/ops.md`.

### Known limitations / not included

- **No order entry.** A deliberate choice for 1.2: this tool feeds an assistant a lot of unvetted
  text (output, logs, third-party add-ons), and it runs inside the NinjaTrader desktop with access to
  every account. Planned: Simulator-only order entry as its own opt-in module, off by default, behind
  the same gates as the ops module. See "Why there is no order entry (yet)" in `README.md`.

- **No Strategy Analyzer automation (`/analyze`).** A real Optimize/WalkForward run driven
  through the Strategy Analyzer window is not implemented — it would overwrite the user's own
  Strategy Analyzer tab for numbers `nt_optimize`/`nt_walkforward` already produce over the
  `/backtest` path.
- **Playback is read-only.** There is no seek or speed control, and there will not be one:
  writing NinjaTrader's replay speed property *is* the play button, so a tool that could read the
  speed could also, by the same call, start the replay. `nt_playback` remains read-only.
- **No out-of-band staleness check in the Python client yet.** `nt_status` (`GET /ntstatus`) is
  self-referential — the code answering "is the assembly stale" is the code being asked about —
  so it cannot be its own interlock. The only out-of-band check today is the `startedAt`
  comparison inside the reload path; nothing yet independently reads `NinjaTrader.Custom.dll`'s
  mtime or the newest `.cs` on disk from outside the AddOn.
- `nt_reload_assembly` has no `force` argument to override its 409-while-live refusal.
- `nt_shot` has no `hwnd` argument (use `nt_window_shot(hwnd=...)` instead).
