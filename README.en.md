<p align="center">
  <img src="./Branding/logo-1024.png" width="22%" alt="ServerIsland Logo">
</p>
<p align="center">
  <a href="./README.md">简体中文</a>
  &nbsp;·&nbsp;
  <strong>English</strong>
  &nbsp;·&nbsp;
  <a href="https://zhyan0603.github.io/ServerIsland/">Website</a>
  &nbsp;·&nbsp;
  <a href="https://zhyan0603.github.io/ServerIsland/manual.html">Guide</a>
  &nbsp;·&nbsp;
  <a href="https://github.com/zhyan0603/ServerIsland/releases/latest">Download</a>
  &nbsp;·&nbsp;
  <a href="./CONTRIBUTING.md">Contributing</a>
</p>
<p align="center">
  <a href="https://github.com/zhyan0603/ServerIsland/releases"><img src="https://img.shields.io/github/v/release/zhyan0603/ServerIsland?label=Version&style=flat-square&color=brightgreen" alt="Version"></a>
  <a href="./LICENSE"><img src="https://img.shields.io/badge/License-GPL--3.0-blue?style=flat-square" alt="License"></a>
  <a href="https://github.com/zhyan0603/ServerIsland/releases/latest"><img src="https://img.shields.io/badge/macOS-14%2B-black?style=flat-square&logo=apple" alt="macOS 14+"></a>
  <a href="https://github.com/zhyan0603/ServerIsland/releases/latest"><img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=flat-square" alt="Windows 10 / 11"></a>
  <a href="https://github.com/zhyan0603/ServerIsland/releases/latest"><img src="https://img.shields.io/badge/Linux-x64-FCC624?style=flat-square&logo=linux&logoColor=black" alt="Linux x64"></a>
  <a href="https://github.com/zhyan0603/ServerIsland/releases"><img src="https://img.shields.io/github/downloads/zhyan0603/ServerIsland/total?style=flat-square&color=red&label=Downloads" alt="Downloads"></a>
  <a href="https://github.com/zhyan0603/ServerIsland/stargazers"><img src="https://img.shields.io/github/stars/zhyan0603/ServerIsland?style=flat-square&color=yellow&label=Stars" alt="Stars"></a>
  <a href="https://github.com/zhyan0603/ServerIsland/graphs/contributors"><img src="https://img.shields.io/github/contributors/zhyan0603/ServerIsland?style=flat-square&color=brightgreen&label=Contributors" alt="Contributors"></a>
</p>

<p style="text-align: justify;"><strong>ServerIsland</strong> puts your remote computations in the MacBook notch — or on your desktop as a draggable Tako pet, compact menu-bar / tray counters, or a full Workbench window across macOS, Windows and Linux. It watches Slurm and PBS clusters and plain Linux servers over SSH and shows your jobs, GPUs and the <em>live progress</em> of VASP, LAMMPS, GPUMD, NEP and more in a Dynamic-Island-style panel, plus a built-in <strong>AgentIsland</strong> mode for local and remote AI coding agent usage and live sessions — with nothing installed on the server. It is built for people who spend their days in computational materials science, chemistry and physics, and are tired of typing <code>squeue</code> and <code>tail -f</code> every twenty minutes.</p>

<p align="center">
  <a href="https://zhyan0603.github.io/ServerIsland/"><img src="./docs/hero-en.png" width="100%" alt="ServerIsland: the collapsed notch, a 'NEP training finished' alert, and the expanded panel with one card per server"></a>
</p>
<p align="center">▶ <a href="https://zhyan0603.github.io/ServerIsland/manual.html#video-guide">Watch the 3-minute video tour</a></p>

## Features

- **Every Server at a Glance**: Hover the notch to see one card per server — running / pending counts, CPU, memory and GPUs. Idle servers fold into a single line, with three display modes across macOS, Windows and Linux: **Notch / Island**, **Desktop Pet**, and **Menu Bar / Tray-Only** (custom metric order, completed time window, completion highlight pulse, and optional pop-up on errors).
- **Full Workbench & Copy Diagnostics for AI**: Open a dedicated Workbench window for card/list overviews, single-host dashboards, a **Finish Schedule** Gantt timeline & 7/14/28-day calendar, Light/Dark/System themes, quick filters and keyboard shortcuts. Click **For AI** on Job Details or failed History error tails to copy clean Markdown diagnostics with zero extra SSH calls.
- **Built-in AgentIsland**: Flip a switch in the header to view local (CC Switch / local logs) and remote (read-only SSH) AI coding agent token usage, 24h / 7d / 30d trends, model cost and performance, plus live sessions and plan checklists for Claude Code, Codex, OpenCode, Antigravity and more.
- **Real Progress, Not Just "RUNNING"**: Detects NEP, WPT, HyFF, TorchNEP, MACE, DeePMD-kit, GPUMD, VASP and LAMMPS from the job's working directory and shows progress, speed and ETA, plus loss curves, VASP relaxation energy / max-force curves and NEB barrier profiles.
- **Slurm and PBS Done Right**: Job arrays as one segmented bar, pending reasons in plain words, free CPUs / GPUs / DCUs per Slurm partition (sortable by GPU / CPU with a Free Only filter), and 7 days of cross-server history with working folders and failure log previews. PBS Pro, OpenPBS and Torque work too.
- **Only What You Care About**: Limit a server to jobs and processes under certain folders, e.g. `~/projects/LLZO`.
- **Alerts You Can Hear**: A notch pop-up with distinct sounds for success and failure, plus configurable stalled-job alerts (30m – 4h) — it can tell a clean finish from an early exit even without Slurm accounting. Alert for starred jobs only, set quiet hours, and toggle Agent desktop alerts per event (hover to jump straight to Sessions).
- **On Your Phone, Too**: Supports both **WeChat ClawBot (personal WeChat QR scan)** and **WeCom group bot webhooks** in parallel, sending detailed alerts from your computer when starred (or all) jobs finish or fail — your phone never connects to the servers, and credentials live only in the system keychain / credential store.
- **What It Cost**: Set a price per partition and see estimated costs per job, per day and per month from what the scheduler allocated.
- **Your Own Programs, Too**: Write a custom rule (a file name + a keyword or regex) and test it against a real directory right from Settings.
- **Zero Footprint**: No agent, no daemon, no root. One SSH channel per server per poll, reusing a single connection; your `~/.ssh/config` just works — or type the address, user, port and key into Settings if you never wrote one.
- **Any Login**: Key, password, key + password, or one-time codes, optionally through one or more jump hosts — each hop asks and reports errors on its own.
- **Safe by Default**: Cancelling is off unless enabled per server, and then needs a long press, a confirmation and a server-side re-check. Passwords and one-time codes are typed into a native dialog and not stored by default; tick “Remember” to keep a password in the system keychain (one-time codes are never stored).
- **Tako**: Pixel art in the notch and menu bar, plus a draggable desktop pet in **Mint Gummy (2.5D)** or **2D Pixel** style with Small / Medium / Large sizes, gaze following, drag bounce, double-click spin, built-in status props, a right-click menu and optional left/right Edge Auto-Peek.

## Supported Software

| Software | Detected from | What you see |
|---|---|---|
| **NEP / GNEP** | `loss.out` + `nep.in` / `gnep.in` | generation, losses, speed, ETA, loss curve |
| **WPT** | `nep.in` + `loss.out` | Epochs and error curves |
| **HyFF** | `metrics.jsonl` + training logs | Epochs, batch progress and loss curves |
| **TorchNEP** | `loss.out` with a `# epoch  loss …` header | epochs, errors, speed, ETA, error curves |
| **MACE** | `logs/*.log` | epoch / `max_num_epochs`, validation errors and curves |
| **DeePMD-kit** | `lcurve.out` + log / `input.json` | steps, energy / force errors, E / F / V curves (TensorFlow and PyTorch) |
| **GPUMD** | `run.in` + `neighbor.out` / `thermo.out` | steps, speed, ETA |
| **VASP** | `INCAR` + `OSZICAR` + `OUTCAR` | MD as a percentage · relaxation ionic steps, energy & max-force curves (EDIFFG) · NEB barrier profile · SCF electronic steps |
| **LAMMPS** | `log.lammps` | steps of the last `run`; `Total wall time` marks a clean finish |
| **Anything else** | a custom rule | any *current / total* your program writes, e.g. `epoch 37/100` |

Detection only reads file tails. If anything doesn't look as expected, ServerIsland shows **nothing rather than a wrong number**. Missing your package? [Adding a detector](./CONTRIBUTING.md) is a great first contribution.

## Desk Display

Want your jobs on your desk? The **ServerIsland Display** is a 2.16-inch AMOLED touch screen that comes with its firmware installed — plug it in over USB and it pairs with ServerIsland on your computer: job progress, server resources, costs, AI usage and Claude Code / Codex / OpenCode / Antigravity status at a glance, with a chime when something needs you. USB and Bluetooth on Mac / Windows, USB on Linux; still nothing to install on your servers.

<table>
  <tr>
    <td width="33%" align="center"><img src="./site/assets/display/desk.jpg" alt="The display next to a laptop"></td>
    <td width="33%" align="center"><img src="./site/assets/display/ring.jpg" alt="Job progress ring"></td>
    <td width="33%" align="center"><img src="./site/assets/display/alerts.jpg" alt="Alert when an agent needs you"></td>
  </tr>
</table>

<table>
  <tr>
    <td width="150" align="center"><img src="./site/assets/display/xianyu-qr.png" width="140" alt="Xianyu QR code"></td>
    <td><b>Get one on Xianyu (闲鱼)</b>, China's marketplace app: scan the code with the Xianyu app; price and stock are on the listing.<br>More pictures and specs on the <a href="https://zhyan0603.github.io/ServerIsland/#display">website</a>; setup in the <a href="https://zhyan0603.github.io/ServerIsland/manual.html#display">User Guide</a>.<br><sub>Images are renders with demo data. The display firmware isn't open source yet; the computer side is part of ServerIsland, free and open source.</sub></td>
  </tr>
</table>

## Installation

Download the package for your platform from **[Releases](https://github.com/zhyan0603/ServerIsland/releases/latest)**. No account, no extra runtime, and nothing to install on your servers.

| Platform | Download | Requirements |
|---|---|---|
| **macOS** | `ServerIsland-x.y.z.dmg` | macOS 14+, Apple silicon or Intel |
| **Windows** | `ServerIsland-x.y.z-win-x64.zip` | Windows 10 / 11, 64-bit |
| **Linux** | `ServerIsland-x.y.z-linux-x64.tar.gz` | x64, X11 or XWayland, a system tray |

- **macOS**: open the DMG and drag **ServerIsland** into Applications. It isn't notarized by Apple, so the first launch is blocked once: on macOS 15+, open it, then click **Open Anyway** in *System Settings → Privacy & Security*; on macOS 14, Control-click the app and choose **Open**.
- **Windows**: unzip anywhere and double-click `ServerIsland.exe`. If you see "Windows protected your PC", click **More info → Run anyway**.
- **Linux**: `tar xzf ServerIsland-*.tar.gz && ./ServerIsland`. On GNOME, install the AppIndicator extension so the tray icon shows up.

macOS, Windows and Linux all support switching between **Notch / Island**, the draggable **Desktop Pet Tako** (Mint Gummy / 2D Pixel), and **Menu Bar / Tray-Only** mode (*Settings → General → Display Mode*), plus opening the standalone **Workbench** window anytime.

## Usage

1. On first launch, the settings window opens. Click **Add Server** and pick hosts from your `~/.ssh/config`.
2. Choose **Slurm**, **PBS** or **Direct** for each server (or let ServerIsland detect it).
3. That's it — hover the notch (or the island / Tako on Windows and Linux).

Want to look around first? Start the demo with fake servers: `open /Applications/ServerIsland.app --args --demo` on macOS, `ServerIsland.exe --demo` on Windows, `./ServerIsland --demo` on Linux.

The **[User Guide](https://zhyan0603.github.io/ServerIsland/manual.html)** covers logins with passwords / one-time codes, alerts, AgentIsland, phone push, cost estimates, the desk display, custom progress rules and troubleshooting; the **[Feature Tour](https://zhyan0603.github.io/ServerIsland/features.html)** explains everything ServerIsland does.

<details>
<summary><b>Report progress from your own scripts</b></summary>

Besides custom rules, any script can write a one-line JSON file to `~/.serverisland/progress/<name>.json` on the server:

```json
{"name": "train", "progress": 0.62, "message": "epoch 62/100", "jobid": "8812044"}
```

Entries with a `jobid` are merged into that Slurm job. [`remote/si-progress`](./remote/si-progress) is a ready-made helper:

```bash
si-progress train 0.42 "epoch 3/10"
si-progress train done
```
</details>

## How It Works

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="./docs/architecture-dark.png">
    <img src="./docs/architecture-light.png" width="860" alt="How ServerIsland works: the Mac polls each server over one SSH channel; the server runs a short read-only bash script and answers with plain-text sections">
  </picture>
</p>

On macOS and Linux, ServerIsland uses the system `ssh` with a shared connection and `BatchMode=yes`; on Windows it keeps one connection per server with a built-in SSH client that reads your `~/.ssh/config` and `known_hosts`. Either way it never hangs on a password prompt in the background, and it backs off exponentially on errors so it never trips fail2ban. Slurm sees one `squeue -u $USER` per poll and a single `sacct` when a job leaves the queue. Everything stays on your computer — no account, no cloud, no telemetry.

## Screenshots

<table>
  <tr>
    <td width="50%" align="center"><img src="./docs/screenshots/en/expanded.png" alt="The expanded panel with one card per server"><br><sub><b>Every server at a glance</b> — one card per server; idle ones fold into a line</sub></td>
    <td width="50%" align="center"><img src="./docs/screenshots/en/alerts.png" alt="A finished alert and a failed alert"><br><sub><b>Alerts</b> — one sound when a job finishes, another when it fails</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="./docs/screenshots/en/agents.png" alt="AgentIsland usage dashboard with today, 7d and model breakdown"><br><sub><b>AgentIsland usage</b> — local &amp; remote tokens, model cost, cache hit &amp; speed</sub></td>
    <td width="50%" align="center"><img src="./docs/screenshots/en/agents-sessions.png" alt="AgentIsland live sessions and task plans"><br><sub><b>AgentIsland sessions</b> — live status across tools, plan checklists &amp; copy resume</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="./docs/screenshots/en/detail-nep.png" alt="NEP training detail with a live loss curve"><br><sub><b>NEP training</b> — progress, ETA, a live loss curve and the log tail</sub></td>
    <td width="50%" align="center"><img src="./docs/screenshots/en/detail-vasp-relax.png" alt="VASP relaxation with energy and max-force curves"><br><sub><b>VASP relaxation</b> — energy and max force against your EDIFFG target</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="./docs/screenshots/en/detail-neb.png" alt="VASP NEB energy profile and barrier"><br><sub><b>VASP NEB</b> — the energy profile and how the barrier converges</sub></td>
    <td width="50%" align="center"><img src="./docs/screenshots/en/partitions.png" alt="Free CPUs and GPUs per Slurm partition"><br><sub><b>Free resources</b> — where can my job start right now?</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="./docs/screenshots/en/history.png" alt="History of finished jobs with their folders"><br><sub><b>7-day history</b> — finished jobs, exit codes and their folders</sub></td>
    <td width="50%" align="center"><img src="./docs/screenshots/en/settings-rule-editor.png" alt="Custom progress rule editor with a Test button"><br><sub><b>Custom rules</b> — a file and a keyword, then hit Test</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="./docs/screenshots/en/settings-host.png" alt="Server settings: type, connection, jump host and login"><br><sub><b>Any login</b> — key, password, one-time code, jump hosts</sub></td>
    <td width="50%" align="center"><img src="./docs/screenshots/en/windows-pet.png" alt="Tako on a Windows desktop with the floating panel"><br><sub><b>Windows &amp; Linux</b> — a virtual island, or Tako on your desktop</sub></td>
  </tr>
</table>

## Contributing

Bug reports, ideas and pull requests are welcome, in English or Chinese — see [CONTRIBUTING.md](./CONTRIBUTING.md), which also explains how to build from source. The developer docs ([`AGENTS.md`](./AGENTS.md), [`references/`](./references/)) cover the architecture, the remote script protocol and how to add a new simulation package. If ServerIsland saves you a few `ssh` round-trips a day, a ⭐ helps others find it.

## Contact

Questions, feedback or ideas? Please [open an issue](https://github.com/zhyan0603/ServerIsland/issues) so others can find the answer too, or email **Zihan Yan** at [yanzihan@westlake.edu.cn](mailto:yanzihan@westlake.edu.cn).

## Acknowledgements

Notch interaction inspired by [Pulse](https://github.com/jsattler/Pulse), [claude-island](https://github.com/farouqaldori/claude-island), [open-vibe-island](https://github.com/Octane0411/open-vibe-island) and [boring.notch](https://github.com/TheBoredTeam/boring.notch). Agent-free SSH monitoring ideas from [VRAMRadar](https://github.com/XinbaoQiao/VRAMRadar), [NVBeacon](https://github.com/jaein4722/NVBeacon) and [RemoteGPU-Bar](https://github.com/ZeyuuuChen/RemoteGPU-Bar). NEP / GPUMD progress logic follows [GPUMDkit](https://github.com/zhyan0603/GPUMDkit).

## License

Copyright © 2026 Zihan Yan and ServerIsland contributors. ServerIsland is free software released under the [GNU General Public License v3.0](./LICENSE): you may use, modify and redistribute it, and any modified version you distribute must also be open source under the GPL.
