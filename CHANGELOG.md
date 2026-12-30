# Changelog

## v0.8.3 — 2026-12-30

- **Slurm queue counts**. Jobs now stay in the pending count when the scheduler includes a pipe character in the reason. Job names, elapsed time and time limits stay in their correct columns.
- **GPUMD job status**. When accounting data is unavailable, a sparse `neighbor.out` or a step counter reset between runs no longer causes a false failure report.
- **DeepSeek Harness** ([#13](https://github.com/zhyan0603/ServerIsland/pull/13)). AgentIsland tracks token usage and remote sessions for `dsh` and avoids counting cached sessions twice.
- **Background work**. ServerIsland skips unchanged session files, batches history and billing writes, and pauses unnecessary Workbench and display timers. Windows and Linux update refresh indicators without rebuilding the entire panel.
- **Reliability**. Improved SSH timeout handling, reconnects after sleep, and recovery from locked or incomplete log files. The macOS refresh button retains its original icon and animation.

## v0.8.2 — 2026-12-28

- **AgentIsland master toggle, default priority & auto-switch control (macOS, Windows & Linux)**:
  - Turn **AgentIsland** on or off in *Settings → Agents* (or via the island title pill right-click menu). When disabled, all AgentIsland entry points (island switch pill, collapsed wings / header dots, desktop pet menu, menu bar / tray items, Workbench sidebar & `⌘/Ctrl+5`, remote agent toggle, and Agent phone push) are hidden and local/remote background polling and alerts stop completely while preserving existing hooks and preferences.
  - Added **Default Priority** (`Prefer ServerIsland` by default, `Prefer AgentIsland`, or `Remember Last`) and a separate **Auto-Switch When Idle** toggle (off by default; legacy `"auto"` configs migrate safely to `Prefer ServerIsland` with auto-switch off).
- **Job Details refresh button fix (macOS, Windows & Linux)**: clicking the refresh button on a job's details page now also refreshes that server's snapshot (updating solver progress, Loss, ETA, status, costs, and job array elements) and reloads loss/energy curves immediately, and fixes live array-element lookup.

## v0.8.1 — 2026-12-27

- **macOS notch symmetry fix**: removed the automatic left-shift collapsed layout so the collapsed island always stays symmetrically centered around the hardware notch instead of falsely shifting left due to macOS status-bar layer windows.
- **Docs & website**: updated `README.md`, `README.en.md` and the website (home page, user guide and feature tour) to cover Workbench, Finish Schedule, Copy Diagnostics for AI, WeChat ClawBot QR push, Menu Bar / Tray-Only display mode, and Mint Gummy Tako.

## v0.8.0 — 2026-12-26

- **Mint Gummy Tako Desktop Pet (macOS, Windows & Linux)**
  - Choose `Mint Gummy` or `2D Pixel` in Settings or the pet’s right-click menu. The new 2.5D style has a rounded silhouette, soft highlights and short waving arms. Tako looks toward the pointer, tilts when dragged, bounces on landing and spins when petted, and rotates between built-in status props (server rack lights when running, amber hourglass when queued, checkmark printer on completion, and sparking rack on failure) alongside keyboard/coffee/sleep/star poses. The notch and menu bar keep their original pixel art.
  - Added desktop pet **size presets** (`Small` / `Medium` / `Large`), **right-click context menu** (Open Workbench, Switch ServerIsland ↔ AgentIsland, Refresh Now, Pet Tako, Style/Size/Edge Auto-Peek/Display Mode, Settings), and optional **Edge Auto-Peek** (tucks halfway off left/right screen edges when idle and slides out on hover, pin, or alerts).
- **WeChat ClawBot (iLink) phone push channel (macOS, Windows & Linux)** ([#10](https://github.com/zhyan0603/ServerIsland/pull/10)): bind personal WeChat via QR scan alongside WeCom webhooks, with credentials stored only in the system keychain / credential store and an inline QR renderer.
- **Menu Bar / Tray-Only display mode (macOS, Windows & Linux)** ([#11](https://github.com/zhyan0603/ServerIsland/pull/11)): compact status counters with configurable completed time window and optional pop-up on job failures or server errors.
- **Workbench Phase 2 & productivity upgrades (macOS, Windows & Linux)**:
  - Light / Dark / System workbench theme switcher, `< Parent / Title` breadcrumb back navigation, upgraded server tiles (status accent bar, hover quick actions, multi-GPU array, focus jobs preview), single-host dashboard (`WorkbenchHostView`), and **Finish Schedule** Gantt timeline & 7/14/28-day calendar view.
  - **Copy Diagnostics for AI**: one-click `For AI` button on Job Details and failed History error tails to copy clean Markdown diagnostics (job metadata, solver progress, and log/error tail) with zero extra SSH calls.
  - **Quick filter pills & keyboard ergonomics**: one-tap `All` / `Solvers` / `Overrun` / `Failed` chips in Workbench All Jobs, persisted Cards/List overview preference, saved Workbench window bounds on Windows/Linux, and in-window shortcuts (`⌘/Ctrl+F` search, `⌘/Ctrl+R` or `F5` refresh, `⌘/Ctrl+1–5` views, `Esc` / `⌘[` / `Alt+←` back).
  - Consistent load-based memory gauge tinting across Overview and single-host views, and clearer `WeCom` vs `WeChat ClawBot` section headings in Phone Push settings.
- **Cross-platform idle CPU optimization**: on-demand `IslandWindow` timers (stopped when collapsed/hidden) and shared `PetView` animation clock with static brush caching.

## v0.7.0 — 2026-12-22

- **Torque compatibility** ([#9](https://github.com/zhyan0603/ServerIsland/issues/9)): fall back to plain-text qstat output when `-x` returns XML, restoring job details, final states and log paths. Thanks to @yyttrcchj for the report and suggested fix.
- **Training progress**: track WPT and HyFF training, including loss curves and HyFF batch progress.
- **AgentIsland**: choose the startup mode, refresh local and remote sessions, and compare usage over 24 hours, 7 days or 30 days. Improved model pricing, performance statistics and notification controls.
- **Cluster monitoring**: sort Slurm partitions by GPU/DCU or CPU availability, filter out busy partitions and configure stalled-job alerts from 30 minutes to 4 hours.
- **Tako**: added new poses and animations on macOS, Windows and Linux.

## v0.6.0 — 2026-12-08

- **AgentIsland mode & AI coding-agent tracking**:
  - Switch the island / desktop pet between **ServerIsland** and **AgentIsland** (`ServerIsland ⇆ AgentIsland`), showing AI token usage, 7-day trend, per-model/per-tool breakdowns, and live **Antigravity**, **Claude Code**, **Codex**, and **OpenCode** sessions with expandable plan checklists (`completed` / `in_progress` / `pending`).
  - **Local & remote collection**: read-only remote SSH scanning (`SI_ASIG` unchanged-file skip cache, 8-day window) merges with local CC Switch logs or read-only local JSONL fallbacks; `agy` is normalized into `Antigravity` without duplicate entries or per-tool filter menus.
  - **Automatic model pricing**: reads local CC Switch `model_pricing` (including `display_name` aliases and cache invalidation), `proxy_request_logs` (with per-model `total_cost_usd` fallback when split cost columns are zero), and `usage_daily_rollups`, matching provider prefixes, dates (`YYYYMMDD`/`YYYYMM`/`YYMM`), and release/effort qualifiers (e.g., `step-5` ↔ `step-5-preview`, `-xhigh`, `-tiered-high`, `(Medium)`) while never confusing distinct pricing tiers (`mini`/`flash`/`pro`), showing `—` cleanly when unmatched.
  - **Desktop & phone alerts**: per-event Agent desktop alert checkboxes (*Needs your confirmation*, *Response finished*, *Error*) under *Settings → Agent*, Agent Tako rendered in Agent toast pop-ups, context-aware toast expansion (hovering an Agent toast opens AgentIsland straight to the **Sessions** tab, while server toasts open ServerIsland), and external display (`DisplayLink`) AI usage sync merging local and remote totals.
- **macOS Desktop Pet mode**: macOS users can now choose **Desktop Pet** in *Settings → General → Show as* alongside the notch island, with transparent Tako sprites and a floating pet panel.
- **Partitions sort & filter**: Slurm **Partitions** page adds GPU/DCU vs CPU sort toggle (on clusters with accelerators) and a **Free Only** filter toggle.
- **Cross-server 7-day history & summary**: **All Jobs** now toggles between **Active** and **History**, merging recent 7-day records across all servers with outcome/host/search filters and a live summary strip (completed, failed, pass rate %, total duration, and total estimated cost when billing is enabled).
- **Failure log tail preview**: When a Slurm/PBS job or monitored app run confirms failure or timeout, ServerIsland fetches the last few non-empty lines from stderr/stdout once in the background and renders a copyable, expandable error preview directly inside **History** and **All Jobs** (with zero extra idle polling).
- **Configurable stalled job alerts**: Alerts when a tracked computational run stops producing new output, with configurable threshold presets (`30m / 1h / 2h / 4h`, default `30m`), plus Antigravity direct session/stalled tracking and richer session details.
- **Cross-platform (`cross/` Windows / Linux)**: Full parity for AgentIsland, remote agent parsing, CC Switch pricing matching, granular Agent alerts, context-aware toast expand, configurable stalled alerts, partition sort/filter, cross-server history + summary bar, failure log tail previews, and external display usage merging.

## v0.5.0 — 2026-11-08

- **Phone push via WeCom** (Settings → Phone Push, off by default): paste a WeCom group bot's webhook and ServerIsland posts job alerts to your phone — in WeCom, or in WeChat with WeCom's WeChat plugin. By default only starred jobs push, so star the jobs you care about before you step away; you can also push all jobs or follow the island's alert settings, and pick Finished / Failed / Unknown / Started, server warnings and coding-agent alerts. Detailed messages include the job ID, partition, resources, run time against the limit, start and end times, the failure reason, app progress, the folder (last two levels, without your username) and the cost; Brief keeps just the title and server. Alerts within 10 seconds are merged, quiet hours are respected (failures can still go through), and the key lives only in the system keychain / credential store (Windows Credential Manager, Secret Service on Linux). Your phone never connects to your servers, and nothing is sent while the computer sleeps.
- **External display (ESP32)** (Settings → General → Extensions, off by default): mirror job status, alerts, AI usage and coding-agent sessions on a small ESP32 AMOLED screen over USB, or Bluetooth on the Mac and Windows. A new Display page in Settings syncs the board's own settings (face, rotation, brightness, night hours, sounds…), deadlines and weather. The display firmware is not public yet. Linux connects over USB only for now.
- **Coding-agent alerts**: Claude Code and OpenCode (one-click hooks / plugin, existing configuration kept and backed up) and Codex (reads its session logs, nothing to install) — "needs your input" and "done" alerts on the display.
- **DeePMD-kit training progress** (TensorFlow and PyTorch backends): steps from `lcurve.out`, the target from the log's "Start to train N steps" (so `num_epochs` works) or `numb_steps`, energy / force errors in the job row, and an E / F / V loss curve on the details page
- **AI usage** from CC Switch's local database (read-only): today, 7 and 30 days, models and tools.
- **Cost estimates** (Settings → Billing, off by default): set a price per GPU-hour, core-hour or node-hour for each Slurm / PBS partition (or read the partitions from the server), and ServerIsland estimates what each job costs from the resources the scheduler allocated. A coin button in the island header opens a Costs page — today, this month, last month, per day, per partition and the most expensive jobs; job details and History show costs too. Each running job's allocation is queried once (GPUs a job asked for are counted even if the cluster doesn't track `gres/gpu` in accounting); nothing changes on your servers when billing is off. Today and this month include running jobs up to the latest refresh. On the external display, the Info face's fourth card shows today's cost, and server and job pages show costs too. These are estimates — your provider's bill is what counts.
- **Mac: ⌘V, ⌘C, ⌘A and ⌘Z now work in Settings text fields** (the app had no Edit menu, so pasting only worked from the right-click menu); ⌘W closes the Settings window.

## v0.4.0 — 2026-10-21

- **Star jobs**: click the ☆ next to a job's name (it appears on hover), use the right-click menu, or the star on its details page. Starred jobs stay at the top, survive restarts, and are unstarred automatically when they end. Job arrays are starred as a whole.
- **All jobs across servers**: a new list button in the island header opens every server's jobs on one page — search by name, ID, folder or server, filter by status, server or starred only. Back from a job's details returns to the same filtered list.
- **Finer alerts** (Settings → General → Alerts): alert for all jobs (default) or starred jobs only, and turn Started / Finished / Failed / Unknown alerts on or off separately. Muted servers still stay silent; disk alerts and watched processes are not affected by the starred-only setting.
- **Quiet hours** (Settings → General → Alerts, off by default): no sounds or island pop-ups during the hours you pick; system notifications still arrive silently
- **Import / export settings** (Settings → General → Files & Diagnostics): move all your servers and settings to another computer, including between the Mac and Windows / Linux versions. Replacing backs up your current settings first; passwords are never included.
- **TorchNEP and MACE** progress and loss curves; NEP reads the new GPUMD `loss.out` header lines and charge / dipole column layouts, and its curve no longer folds back when a training run is resumed
- **Safer self-updates on Windows / Linux**: a failed swap restores every file, and only the files the update renamed are cleaned up afterwards

## v0.3.0 — 2026-10-19

- **One-click updates**: "Update to v…" downloads the new version, checks its SHA-256 against GitHub, replaces the app and reopens it (macOS, Windows and Linux). Updating from v0.2.0 or earlier still has to be done by hand once.
- **Reorder servers**: drag them in the Settings sidebar or right-click → Move to Top / Up / Down / Bottom; the island uses the same order
- **Terminal button** on every server card in the island: one click opens an ssh session (reusing the kept-alive connection)
- **Lighter on your servers**: one `squeue` / `qstat` call per refresh instead of three, one pass over your processes, one fewer `nvidia-smi`; disk usage is checked every 5 minutes; VASP / LAMMPS / GPUMD / custom-rule folders whose files haven't changed aren't re-read
- **History** kept for 7 days (was 24 hours) with each job's folder, copy and "Open in Terminal"; jobs that ended while ServerIsland was closed are recorded on the next launch; Clear History in Settings
- **Choose the screen** the island shows on (Settings → General)
- **DCU / NPU / MLU** in the partition view; a clear `chmod 600` hint when ssh rejects a private key because of its permissions
- **VASP**: VTST-aware max force; NEB energy profile and barrier
- Faster tooltips; a Quit button in Settings

## v0.2.0 — 2026-10-18

- **Windows and Linux** versions (virtual island at the top of the screen, or a desktop pet; tray icon)
- **PBS clusters** (PBS Pro / OpenPBS / Torque): jobs, arrays, pending reasons, final states, hold-to-cancel with `qdel`
- **More ways to log in**: key, password, key + password, or one-time code; enter the address, user, port and key file without `~/.ssh/config`; jump hosts (multi-hop, each hop asks and reports errors on its own)
- **Remember password** (off by default): stored only in the macOS Keychain / Windows Credential Manager / Linux keyring, used to reconnect automatically
- **Only these folders**: limit a server to jobs and processes under given directories
- **VASP relaxations**: max-force curve next to the energy curve, with the EDIFFG target as a dashed line
- **Diagnostic log retention** (7 days by default) and a Clear Log button
- **Check for Updates** in Settings → General, plus an optional daily check that tells you when a new release is on GitHub

## v0.1.0 — 2026-10-17

First public release.

- One card per server in the notch: running / pending counts, CPU, memory and GPUs; idle servers fold into one line
- Slurm: jobs, job arrays as segmented bars, plain-language pending reasons, free resources per partition, 24-hour history (`sacct` with a local fallback)
- Direct servers: filtered processes, GPU processes, watch any PID
- Progress, speed and ETA for NEP / GNEP, GPUMD, VASP and LAMMPS; loss and energy curves in job details
- Custom progress rules with a read-only Test button
- Alerts with distinct sounds for finished and failed jobs; per-server mute and pause
- Job details with live log tail; opt-in, long-press-and-confirm cancelling with a server-side re-check
- Password / OTP clusters via a native dialog, with connection keep-alive
- English and Chinese UI
