<p align="center">
  <img src="./Branding/logo-1024.png" width="22%" alt="ServerIsland Logo">
</p>
<p align="center">
  <strong>简体中文</strong>
  &nbsp;·&nbsp;
  <a href="./README.en.md">English</a>
  &nbsp;·&nbsp;
  <a href="https://zhyan0603.github.io/ServerIsland/">官网</a>
  &nbsp;·&nbsp;
  <a href="https://zhyan0603.github.io/ServerIsland/manual.html">使用手册</a>
  &nbsp;·&nbsp;
  <a href="https://github.com/zhyan0603/ServerIsland/releases/latest">下载</a>
  &nbsp;·&nbsp;
  <a href="./CONTRIBUTING.md">参与贡献</a>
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

<p style="text-align: justify;"><strong>ServerIsland</strong> 把你的远程计算装进 MacBook 的刘海里，也可以变成可拖动的桌面小章鱼、精简的状态栏 / 托盘计数，或展开成独立的工作台窗口（macOS、Windows、Linux 均支持）。它通过 SSH 查看 Slurm、PBS 集群和普通 Linux 服务器，把作业、GPU 占用，以及 VASP、LAMMPS、GPUMD、NEP 等软件的<em>实时进度</em>放进一个"灵动岛"式的面板，并内置一键切换的 <strong>AgentIsland</strong> 面板用于查看本机与远端 AI 编程助手的 Token 用量与实时会话——服务器上什么都不用装。它为每天和计算材料、计算化学、计算物理打交道的人而做，让你不用再每隔二十分钟敲一遍 <code>squeue</code> 和 <code>tail -f</code>。</p>

<p align="center">
  <a href="https://zhyan0603.github.io/ServerIsland/"><img src="./docs/hero-zh.png" width="100%" alt="ServerIsland：收起的刘海、“NEP 训练完成”提醒，以及每台服务器一张卡片的展开面板"></a>
</p>
<p align="center">▶ <a href="https://zhyan0603.github.io/ServerIsland/manual.html#video-guide">观看 3 分钟视频教程</a></p>

## 功能

- **一眼看完所有服务器**：鼠标移到刘海上，每台服务器一张卡片：运行数、排队数、CPU、内存、GPU。空闲的机器自动合并成一行；支持**刘海 / 灵动岛**、**桌面小章鱼**与**纯状态栏 / 托盘**三种显示方式（状态栏支持自定义指标顺序、完成时间窗、完成薄荷绿呼吸动效与异常自动弹窗）。
- **独立工作台（Workbench）与一键排障给 AI**：从刘海或菜单栏打开大屏工作台，支持卡片 / 列表总览、单机仪表盘、**预计完成排期**（甘特时间轴与 7/14/28 天日历）、浅色 / 深色 / 跟随系统主题与快捷筛选 / 快捷键；在任务详情与失败历史里点一下「给 AI」，即可零额外 SSH 复制结构化 Markdown 排障上下文。
- **内置 AgentIsland**：点一下顶部切换，在同一个刘海里查看本机（CC Switch / 本地日志）和远端服务器（只读 SSH）的 AI 编程助手 Token 用量、24 小时 / 7 天 / 30 天趋势、模型费用与性能，以及 Claude Code、Codex、OpenCode、Antigravity 等工具的实时会话和计划进度。
- **真实进度，而不只是 "RUNNING"**：按工作目录里的文件识别 NEP、WPT、HyFF、TorchNEP、MACE、DeePMD-kit、GPUMD、VASP、LAMMPS，显示进度、速度和剩余时间，还有 loss 曲线，VASP 结构优化的能量 / 最大力曲线与 NEB 能垒图。
- **好好对待 Slurm 和 PBS**：数组作业合并成一条分段进度条；排队原因翻译成人话；按需查看 Slurm 各分区的空闲 CPU / GPU / DCU（支持按 GPU / CPU 排序和仅看有空闲）；保留 7 天跨服务器历史记录，带工作目录和失败日志末尾预览。PBS Pro、OpenPBS、Torque 也支持。
- **只看你关心的**：可以让一台服务器只显示某些目录（比如 `~/projects/LLZO`）下的作业和进程。
- **听得见的提醒**：刘海弹窗，成功和失败是两种提示音，进度长时间不动（30 分钟 – 4 小时可调）也能发卡住提醒；就算集群没开作业记录，也能分辨正常结束还是提前退出。支持只提醒关注的任务、勿扰时段，以及可分项勾选的 Agent 桌面提醒（弹窗悬停直达会话页）。
- **手机上也能收到**：同时支持**微信龙虾 Bot（个人微信扫码绑定）**与**企业微信群机器人 Webhook** 两条推送渠道，关注的任务（或全部任务）结束、失败时由电脑发送详细消息，手机不连服务器；凭据只存系统钥匙串 / 凭据库。
- **花了多少钱**：按分区填单价，按调度系统分配的资源估算每个作业、每天、每月的费用。
- **你自己的程序也行**：写一条自定义规则（文件名 + 关键字或正则），在设置里就能对着服务器上的真实目录当场测试。
- **服务器上零负担**：不装 agent、不跑守护进程、不要 root。每台机器每轮一个 SSH 通道，并复用同一条连接；`~/.ssh/config` 照常生效，没写过也可以在设置里直接填地址、用户名、端口和私钥。
- **各种登录方式**：密钥、密码、密钥 + 密码、动态口令都支持；可以经过一级或多级跳板机，每一跳分别询问、分别报错。
- **默认就安全**：取消任务默认关闭，要按服务器单独打开；打开后也要长按、二次确认，执行前还会在服务器上再核对一次。密码 / 动态口令用原生对话框输入，默认不保存；勾选“记住密码”时只存进系统钥匙串（动态口令从不保存）。
- **Tako**：刘海和菜单栏住着像素小章鱼，桌面小章鱼还提供**薄荷软糖（2.5D）**与 **2D 像素**两种风格、小 / 中 / 大三档尺寸、视线跟随、拖拽回弹、双击转圈、内置状态道具，以及左右边缘贴边半隐藏。

## 支持的计算软件

| 软件 | 判断依据 | 你能看到 |
|---|---|---|
| **NEP / GNEP** | `loss.out` + `nep.in` / `gnep.in` | 代数、各项 loss、速度、剩余时间、loss 曲线 |
| **WPT** | `nep.in` + `loss.out` | epoch、误差曲线 |
| **HyFF** | `metrics.jsonl` + 训练日志 | epoch、batch 进度、损失曲线 |
| **TorchNEP** | 表头是 `# epoch  loss …` 的 `loss.out` | epoch、各项误差、速度、剩余时间、误差曲线 |
| **MACE** | `logs/*.log` | epoch / `max_num_epochs`、验证集误差和曲线 |
| **DeePMD-kit** | `lcurve.out` + 日志 / `input.json` | 步数、能量 / 力误差、E / F / V 曲线（TensorFlow 和 PyTorch 后端） |
| **GPUMD** | `run.in` + `neighbor.out` / `thermo.out` | 步数、速度、剩余时间 |
| **VASP** | `INCAR` + `OSZICAR` + `OUTCAR` | MD 显示百分比 · 结构优化显示离子步、能量与最大力曲线（EDIFFG） · NEB 显示能垒图 · 单点显示电子步 |
| **LAMMPS** | `log.lammps` | 最后一段 `run` 的步数；以 `Total wall time` 判断正常结束 |
| **其他程序** | 自定义规则 | 程序输出的任意"当前 / 目标"，比如 `epoch 37/100` |

识别只读文件末尾；只要有一处和预期不一致，就**宁可不显示，也不给你一个错的数字**。你的软件不在列表里？[新增一种识别](./CONTRIBUTING.md)是很好的第一个贡献。

## 桌面副屏

想把任务进度放在桌上随时看？**ServerIsland 桌面副屏**是一块 2.16 寸 AMOLED 触摸小屏，已刷好固件，插上 USB 就能和电脑上的 ServerIsland 连起来：任务进度、服务器资源、费用、AI 用量、Claude Code / Codex / OpenCode / Antigravity 的状态一眼看清，需要你出手时"叮咚"一声。Mac / Windows 支持 USB 和蓝牙，Linux 支持 USB；服务器上同样什么都不用装。

<table>
  <tr>
    <td width="33%" align="center"><img src="./site/assets/display/desk.jpg" alt="桌面副屏放在笔记本旁边"></td>
    <td width="33%" align="center"><img src="./site/assets/display/ring.jpg" alt="任务进度环"></td>
    <td width="33%" align="center"><img src="./site/assets/display/alerts.jpg" alt="Agent 需要确认时的提醒"></td>
  </tr>
</table>

<table>
  <tr>
    <td width="150" align="center"><img src="./site/assets/display/xianyu-qr.png" width="140" alt="闲鱼二维码"></td>
    <td><b>在闲鱼上购买</b>：打开闲鱼 App 扫一扫左边的二维码，价格和库存以闲鱼页面为准。<br>更多图片和参数见<a href="https://zhyan0603.github.io/ServerIsland/#display">官网</a>，怎么连接见<a href="https://zhyan0603.github.io/ServerIsland/manual.html#display">使用手册</a>。<br><sub>图片为渲染效果图，屏幕上是演示数据。副屏固件暂不开源；电脑端的支持就在 ServerIsland 里，免费开源。</sub></td>
  </tr>
</table>

## 安装

从 **[Releases](https://github.com/zhyan0603/ServerIsland/releases/latest)** 下载对应平台的安装包即可：免费、不需要账号、不需要另装运行环境，服务器上也什么都不用装。

| 平台 | 下载 | 要求 |
|---|---|---|
| **macOS** | `ServerIsland-x.y.z.dmg` | macOS 14 及以上，Apple 芯片或 Intel |
| **Windows** | `ServerIsland-x.y.z-win-x64.zip` | Windows 10 / 11，64 位 |
| **Linux** | `ServerIsland-x.y.z-linux-x64.tar.gz` | x64，X11 或 XWayland，需要系统托盘 |

- **macOS**：打开 DMG，把 **ServerIsland** 拖进"应用程序"。App 没有经过 Apple 公证，第一次打开会被拦一下：macOS 15 及以后，先打开一次，再到 *系统设置 → 隐私与安全性* 点 **仍要打开**；macOS 14 按住 Control 点 App，选 **打开**。
- **Windows**：解压到任意位置，双击 `ServerIsland.exe`。如果出现"Windows 已保护你的电脑"，点 **更多信息 → 仍要运行**。
- **Linux**：`tar xzf ServerIsland-*.tar.gz && ./ServerIsland`。GNOME 需要装 AppIndicator 扩展才能看到托盘图标。

macOS、Windows 和 Linux 都支持在 *设置 → 通用 → 显示方式* 中切换“刘海 / 灵动岛”、可拖动的“桌面小章鱼 Tako”（薄荷软糖 / 2D 像素）和“状态栏 / 仅托盘”三种形态，也可随时打开独立的“工作台”大屏窗口。

## 使用

1. 第一次启动会打开设置。点 **添加服务器**，从 `~/.ssh/config` 里勾选机器。
2. 为每台机器选择 **Slurm**、**PBS** 或 **直连**（也可以自动检测）。
3. 完成，把鼠标移到刘海上看看（Windows / Linux 上是屏幕顶部的灵动岛或桌面上的 Tako）。

想先看看效果？用几台假服务器启动演示模式：macOS 上 `open /Applications/ServerIsland.app --args --demo`，Windows 上 `ServerIsland.exe --demo`，Linux 上 `./ServerIsland --demo`。

**[使用手册](https://zhyan0603.github.io/ServerIsland/manual.html)** 介绍了密码 / 动态口令登录、提醒、AgentIsland、推送到手机、估算费用、桌面副屏、自定义进度规则和常见问题；**[功能详解](https://zhyan0603.github.io/ServerIsland/features.html)** 介绍了 ServerIsland 能做的每一件事。

<details>
<summary><b>让自己的脚本上报进度</b></summary>

除了自定义规则，脚本也可以往服务器的 `~/.serverisland/progress/<名称>.json` 写一行 JSON：

```json
{"name": "train", "progress": 0.62, "message": "epoch 62/100", "jobid": "8812044"}
```

带 `jobid` 的条目会合并到对应的 Slurm 作业上；`status` 填 `done` 或 `failed` 会触发提醒。[`remote/si-progress`](./remote/si-progress) 是现成的小工具：

```bash
si-progress train 0.42 "epoch 3/10"
si-progress train done
```
</details>

<details>
<summary><b>常见问题</b></summary>

- **非交互 shell 里找不到 `squeue`**：App 会自动从 `~/.bashrc` 等文件补全 PATH；还不行就在"连接后先执行"里写 `module load slurm`。
- **命令跑不通**：每条远程命令都能在设置里修改，"测试连接"会显示原始输出。
- **没收到提醒**：看诊断日志（设置 → 通用 → 文件与诊断 → 打开诊断日志），每次轮询、每个任务结束、每次提醒发没发都有记录。
</details>

## 工作原理

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="./docs/architecture-zh-dark.png">
    <img src="./docs/architecture-zh-light.png" width="860" alt="ServerIsland 的工作原理：Mac 每轮通过一个 SSH 通道查看服务器，服务器运行一段只读 bash 脚本，返回分段的纯文本">
  </picture>
</p>

在 macOS 和 Linux 上，ServerIsland 使用系统自带的 `ssh`，复用同一条连接并开启 `BatchMode=yes`；在 Windows 上，它用内置的 SSH 为每台服务器保持一条连接，读取你的 `~/.ssh/config` 和 `known_hosts`。无论哪种方式，后台都不会卡在等密码上；出错时指数退避，不会触发 fail2ban。对 Slurm 来说，每轮只有一次 `squeue -u $USER`，作业离开队列时再调用一次 `sacct`。一切都留在你的电脑上：没有账号、没有云端、不收集任何数据。

## 截图

<table>
  <tr>
    <td width="50%" align="center"><img src="./docs/screenshots/zh/expanded.png" alt="展开的面板，每台服务器一张卡片"><br><sub><b>一眼看完所有服务器</b>：每台一张卡片，空闲的合并成一行</sub></td>
    <td width="50%" align="center"><img src="./docs/screenshots/zh/alerts.png" alt="完成提醒和失败提醒"><br><sub><b>提醒</b>：完成和失败各有一种提示音</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="./docs/screenshots/zh/agents.png" alt="AgentIsland 用量总览：今日、7 天与按模型统计"><br><sub><b>AgentIsland 用量</b>：本机与远端 Token、模型费用、缓存命中与性能</sub></td>
    <td width="50%" align="center"><img src="./docs/screenshots/zh/agents-sessions.png" alt="AgentIsland 实时会话与计划进度"><br><sub><b>AgentIsland 会话</b>：多工具实时状态、计划清单与一键复制恢复命令</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="./docs/screenshots/zh/detail-nep.png" alt="NEP 训练详情和实时 loss 曲线"><br><sub><b>NEP 训练</b>：进度、剩余时间、实时 loss 曲线和日志末尾</sub></td>
    <td width="50%" align="center"><img src="./docs/screenshots/zh/detail-vasp-relax.png" alt="VASP 结构优化的能量和最大力曲线"><br><sub><b>VASP 结构优化</b>：能量和最大力，虚线是 EDIFFG 目标</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="./docs/screenshots/zh/detail-neb.png" alt="VASP NEB 能垒图和能垒收敛"><br><sub><b>VASP NEB</b>：能垒图，以及能垒怎么收敛</sub></td>
    <td width="50%" align="center"><img src="./docs/screenshots/zh/partitions.png" alt="Slurm 各分区的空闲 CPU 和 GPU"><br><sub><b>分区空闲资源</b>：我的作业现在能在哪儿跑？</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="./docs/screenshots/zh/history.png" alt="历史记录：结束的作业和工作目录"><br><sub><b>7 天历史</b>：结束的作业、退出码和工作目录</sub></td>
    <td width="50%" align="center"><img src="./docs/screenshots/zh/settings-rule-editor.png" alt="自定义识别规则和测试按钮"><br><sub><b>自定义规则</b>：填好文件和关键字，点“测试”</sub></td>
  </tr>
  <tr>
    <td width="50%" align="center"><img src="./docs/screenshots/zh/settings-host.png" alt="服务器设置：类型、连接方式、跳板机和认证方式"><br><sub><b>各种登录方式</b>：密钥、密码、动态口令、跳板机</sub></td>
    <td width="50%" align="center"><img src="./docs/screenshots/zh/windows-pet.png" alt="Windows 桌面上的小章鱼和浮动面板"><br><sub><b>Windows / Linux</b>：虚拟灵动岛，或者桌面小章鱼</sub></td>
  </tr>
</table>

## 参与贡献

欢迎提 Bug、提想法、发 Pull Request，中英文都可以，见 [CONTRIBUTING.md](./CONTRIBUTING.md)（从源码构建的方法也在那里）。开发文档（[`AGENTS.md`](./AGENTS.md)、[`references/`](./references/)）介绍了架构、远端脚本协议，以及怎样新增一种计算软件。如果 ServerIsland 每天帮你省下几次 `ssh`，点个 ⭐ 能让更多人看到它。

## 联系

有问题、反馈或想法？欢迎[提 Issue](https://github.com/zhyan0603/ServerIsland/issues)，这样其他人也能看到答案；也可以发邮件给 **Zihan Yan**：[yanzihan@westlake.edu.cn](mailto:yanzihan@westlake.edu.cn)。

## 致谢

刘海交互参考了 [Pulse](https://github.com/jsattler/Pulse)、[claude-island](https://github.com/farouqaldori/claude-island)、[open-vibe-island](https://github.com/Octane0411/open-vibe-island)、[boring.notch](https://github.com/TheBoredTeam/boring.notch)；免装 agent 的 SSH 监控参考了 [VRAMRadar](https://github.com/XinbaoQiao/VRAMRadar)、[NVBeacon](https://github.com/jaein4722/NVBeacon)、[RemoteGPU-Bar](https://github.com/ZeyuuuChen/RemoteGPU-Bar)。NEP / GPUMD 的进度判断参考了 [GPUMDkit](https://github.com/zhyan0603/GPUMDkit)。

## 许可证

Copyright © 2026 Zihan Yan and ServerIsland contributors. ServerIsland 是自由软件，按 [GNU 通用公共许可证第 3 版（GPL-3.0）](./LICENSE) 发布：你可以自由使用、修改和再分发；分发修改后的版本时，也必须以 GPL 公开全部源码。
