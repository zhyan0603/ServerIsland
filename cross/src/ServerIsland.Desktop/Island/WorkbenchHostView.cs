using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ServerIsland.Core;
using ServerIsland.Core.Ssh;
using ServerIsland.Desktop.Platform;
using ServerIsland.Desktop.Ui;
using static ServerIsland.Core.Lang;
using static ServerIsland.Desktop.Ui.Kit;

namespace ServerIsland.Desktop.Island;

/// 工作台单台服务器大屏详情页：完整操作栏、逐卡 GPU 与系统资源监控、状态筛选与全量任务表。
/// 全部复用 MonitorEngine 已采集的快照，不额外发起 SSH 请求。与 Swift 版 WorkbenchHostView.swift 对应。
public sealed class WorkbenchHostView(MonitorEngine engine, ConfigStore store, IslandState state, ILoginPrompter prompter)
{
    static readonly int[] IntervalPresets = [15, 30, 60, 120, 300, 600];

    public Control Build(HostConfig host, HostSnapshot snap, string query, JobsStatus status, bool starredOnly,
                         Action<JobsStatus, bool, bool> onFilterChanged, Action<RemoteJob> onOpenJob)
    {
        var starred = store.Settings.StarredJobs.Where(s => s.HostID == host.Id).Select(s => s.JobID).ToHashSet();
        var filter = new JobsFilter(Query: query, Status: status, StarredOnly: starredOnly);
        var filteredJobs = MonitorEngine.StarredFirst(snap.Jobs, j => starred.Contains(j.Id))
            .Where(j => filter.Matches(j, starred.Contains(j.Id), host.DisplayName))
            .ToList();

        bool stale = host.Paused || snap.Health.IsProblem;
        var body = V(16);
        body.Children.Add(ActionBar(host, snap));
        if (host.Paused || snap.Health.IsProblem || snap.Warnings.Count > 0)
            body.Children.Add(NoticeBanner(host, snap));
        if (snap.LastUpdate != null && TelemetrySection(host, snap) is { } telemetry)
            body.Children.Add(telemetry);
        var jobsCard = JobsCard(host, snap, filteredJobs, starred, status, starredOnly, stale,
            () => onFilterChanged(JobsStatus.All, false, false), onOpenJob);
        body.Children.Add(jobsCard);
        body.Margin = new Thickness(0, 0, 0, 12);

        var scroll = WorkbenchWindow.ScrollArea(body);
        var restore = state.ListOffset;
        scroll.ScrollChanged += (_, _) => state.ListOffset = scroll.Offset;
        if (state.ScrollToHostJobs)
        {
            state.ScrollToHostJobs = false;
            Dispatcher.UIThread.Post(() =>
            {
                if (jobsCard.TranslatePoint(default, body) is { } pos)
                    scroll.Offset = new Vector(0, Math.Max(0, pos.Y - 4));
            }, DispatcherPriority.Loaded);
        }
        else
        {
            Dispatcher.UIThread.Post(() => scroll.Offset = restore, DispatcherPriority.Loaded);
        }

        if (!(host.WatchJobs && snap.LastUpdate != null)) return scroll;

        var filters = WorkbenchWindow.JobFilters(engine, [(host, snap)], filter, next =>
        {
            bool scrollToJobs = (next.Status != JobsStatus.All && next.Status != status) || (next.StarredOnly && !starredOnly);
            onFilterChanged(next.Status, next.StarredOnly, scrollToJobs);
        });
        if (stale) filters.Opacity = 0.65;
        var grid = new Grid { RowDefinitions = new RowDefinitions("62,16,*") };
        Grid.SetRow(scroll, 2);
        grid.Children.Add(filters);
        grid.Children.Add(scroll);
        return grid;
    }

    // —— 顶部状态与专属操作栏 ——

    Control ActionBar(HostConfig host, HostSnapshot snap)
    {
        var accent = host.Paused ? Hue.Tertiary : Hue.For(snap.Health);
        var meta = H(8);
        if (snap.Latency is { } latency)
            meta.Children.Add(T($"{(int)(latency * 1000)} ms", 12, FontWeight.Medium, Hue.Secondary));
        if (snap.LastUpdate is { } updated)
        {
            if (snap.Latency != null) meta.Children.Add(T("·", 12, color: Hue.Tertiary));
            bool stale = host.Paused || snap.Health.IsProblem;
            var prefix = stale ? L("上次数据 ", "Last sample ") : L("更新于 ", "Updated ");
            meta.Children.Add(LiveT(() => prefix + Format.Relative(updated), 12, FontWeight.Medium, Hue.Secondary));
        }

        var actions = H(6);
        if (snap.Health.Kind == HealthKind.NeedsLogin)
        {
            if (engine.LoggingIn.Contains(host.Id))
                actions.Children.Add(new MiniSpinner(14));
            else
                actions.Children.Add(ActionPill(L("登录…", "Log In…"), "key", () => _ = engine.Login(host, prompter), Hue.Amber, prominent: true));
        }
        actions.Children.Add(ActionPill(L("终端", "Terminal"), "terminal", () => Shell.OpenShellInTerminal(host)));
        if (host.Kind == HostKind.Slurm)
            actions.Children.Add(ActionPill(L("分区", "Partitions"), "grid", () => { state.ReturnPage = null; state.Page = new IslandPage(PageKind.Partitions, host.Id); }));
        else if (host.Kind == HostKind.Direct)
            actions.Children.Add(ActionPill(L("监听进程", "Watch"), "eye", () => { state.ReturnPage = null; state.Page = new IslandPage(PageKind.Picker, host.Id); }));
        actions.Children.Add(ActionPill(L("历史", "History"), "history", () => { state.ReturnPage = null; state.Page = new IslandPage(PageKind.History, host.Id); }));
        actions.Children.Add(HostIntervalMenu(host));
        actions.Children.Add(IconButton(host.Paused ? "play" : "pause",
            host.Paused ? L("恢复自动刷新", "Resume Auto Refresh") : L("暂停自动刷新", "Pause Auto Refresh"),
            () => engine.SetPaused(host.Id, !host.Paused), active: host.Paused, activeTint: Hue.Amber));
        actions.Children.Add(IconButton(host.Muted ? "bellSlash" : "bell",
            host.Muted ? L("取消静音", "Unmute") : L("静音这台服务器", "Mute this server"),
            () => engine.ToggleMute(host.Id), active: host.Muted, activeTint: Hue.Amber));

        var row = Row(10, StatusDot(accent, 8), KindBadge(host.Kind), Fill(meta), actions);
        var card = WorkbenchPanel(row, 14, 0);
        card.Padding = new Thickness(16, 11);
        return card;
    }

    static Clickable ActionPill(string title, string icon, Action action, Color? tint = null, bool prominent = false)
    {
        var c = tint ?? Hue.Text;
        var fg = prominent ? c : Hue.Text;
        return new Clickable(action)
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 0),
            Height = 27,
            Normal = prominent ? c.WithAlpha(0.16) : Hue.Surface,
            Hover = prominent ? c.WithAlpha(0.24) : Hue.SurfaceStrong,
            BorderBrush = (prominent ? c.WithAlpha(0.35) : Hue.Hairline).B(),
            BorderThickness = new Thickness(0.75),
            Child = H(5, new Icon(icon, 11, fg.B(), 2.4), T(title, 11.5, FontWeight.Medium, fg)),
        };
    }

    Control HostIntervalMenu(HostConfig host)
    {
        string text;
        if (host.Paused) text = L("暂停", "Paused");
        else
        {
            int s = host.Interval ?? store.Settings.DefaultInterval;
            text = host.Interval == null && !store.Settings.AutoRefresh ? L("手动", "Manual")
                : s < 60 ? $"{s}s" : (s % 60 == 0 ? $"{s / 60}m" : $"{s}s");
        }
        var fg = host.Paused ? Hue.Amber : Hue.Text;
        Clickable? btn = null;
        btn = new Clickable(() =>
        {
            var menu = new ContextMenu();
            void Add(string label, bool check, Action onClick)
            {
                var mi = new MenuItem { Header = (check ? "✓  " : "    ") + label };
                mi.Click += (_, _) => onClick();
                menu.Items.Add(mi);
            }
            var globalLabel = store.Settings.AutoRefresh ? HostCardView.IntervalLabel(store.Settings.DefaultInterval) : L("仅手动", "manual");
            Add(L("跟随全局", "Global") + $"（{globalLabel}）", host.Interval == null, () => engine.SetHostInterval(host.Id, null));
            menu.Items.Add(new Separator());
            foreach (var sec in IntervalPresets)
            {
                var captured = sec;
                Add(L($"每 {HostCardView.IntervalLabel(sec)}", $"Every {HostCardView.IntervalLabel(sec)}"), host.Interval == sec,
                    () => engine.SetHostInterval(host.Id, captured));
            }
            menu.Open(btn!);
        })
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 0),
            Height = 27,
            Normal = host.Paused ? Hue.Amber.WithAlpha(0.14) : Hue.Surface,
            Hover = host.Paused ? Hue.Amber.WithAlpha(0.22) : Hue.SurfaceStrong,
            BorderBrush = (host.Paused ? Hue.Amber.WithAlpha(0.32) : Hue.Hairline).B(),
            BorderThickness = new Thickness(0.75),
            Child = H(4, new Icon(host.Paused ? "pause" : "timer", 10.5, fg.B(), 2.4), T(text, 11.5, FontWeight.Medium, fg)),
        };
        return btn.Tip(L("这台服务器的轮询间隔", "Refresh interval for this server"));
    }

    // —— 异常 / 暂停 / 警告提示 ——

    Control NoticeBanner(HostConfig host, HostSnapshot snap)
    {
        var col = V(8);
        if (host.Paused)
        {
            col.Children.Add(new Border
            {
                Background = Hue.Amber.WithAlpha(0.08).B(),
                BorderBrush = Hue.Amber.WithAlpha(0.24).B(),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 10),
                Child = Row(10, new Icon("pause", 13, Hue.Amber.B()),
                    Fill(T(L("已暂停这台服务器的自动刷新，可随时手动刷新或恢复。", "Auto refresh is paused for this server. Refresh manually or resume anytime."), 12, color: Hue.Secondary)),
                    ActionPill(L("恢复刷新", "Resume"), "play", () => engine.SetPaused(host.Id, false), Hue.Mint, prominent: true)),
            });
        }
        if (snap.Health.IsProblem)
        {
            bool isLogin = snap.Health.Kind == HealthKind.NeedsLogin;
            var tint = isLogin ? Hue.Amber : Hue.Coral;
            var msg = snap.Health.Message;
            col.Children.Add(new Border
            {
                Background = tint.WithAlpha(0.09).B(),
                BorderBrush = tint.WithAlpha(0.26).B(),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 10),
                Child = Row(10, new Icon(isLogin ? "key" : "wifiAlert", 13, tint.B()),
                    Fill(new TextBlock { Text = msg, FontFamily = Hue.Sans, FontSize = 12, FontWeight = FontWeight.Medium, Foreground = tint.B(), TextWrapping = TextWrapping.Wrap, MaxLines = 2 }),
                    isLogin
                        ? ActionPill(L("登录…", "Log In…"), "key", () => _ = engine.Login(host, prompter), Hue.Amber, prominent: true)
                        : ActionPill(L("重试连接", "Retry"), "refresh", () => engine.Refresh(host.Id), Hue.Coral, prominent: true)),
            });
        }
        foreach (var w in snap.Warnings)
        {
            col.Children.Add(new Border
            {
                Background = Hue.Amber.WithAlpha(0.07).B(),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 8),
                Child = Row(8, new Icon("warning", 12, Hue.Amber.B()),
                    Fill(new TextBlock { Text = w, FontFamily = Hue.Sans, FontSize = 11.5, Foreground = Hue.Secondary.B(), TextWrapping = TextWrapping.Wrap, MaxLines = 2 })),
            });
        }
        return col;
    }

    // —— 资源面板（系统 + 逐卡 GPU） ——

    Control? TelemetrySection(HostConfig host, HostSnapshot snap)
    {
        var m = snap.Metrics;
        bool hasSystem = (host.ShowCPU && m.CpuPercent != null)
            || (host.ShowMemory && m.MemoryFraction != null)
            || (host.ShowDisk && snap.Disks.Count > 0);
        bool hasGpu = host.ShowGPU && snap.Gpus.Count > 0;
        if (!hasSystem && !hasGpu) return null;

        Control? sys = hasSystem ? SystemCard(host, snap) : null;
        Control? gpu = hasGpu ? GpuCard(snap) : null;
        if (sys != null && gpu != null && state.WideWorkbench)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("340,14,*") };
            sys.VerticalAlignment = VerticalAlignment.Stretch;
            gpu.VerticalAlignment = VerticalAlignment.Stretch;
            Grid.SetColumn(gpu, 2);
            g.Children.Add(sys);
            g.Children.Add(gpu);
            return g;
        }
        if (sys != null && gpu != null) return V(14, sys, gpu);
        return sys ?? gpu;
    }

    Control SystemCard(HostConfig host, HostSnapshot snap)
    {
        var m = snap.Metrics;
        var col = V(14);
        var head = Row(8, T(L("系统资源", "System Resources"), 14, FontWeight.SemiBold), Spacer,
            m.Cores is { } cores ? T(L($"{cores} 核", $"{cores} cores"), 11, FontWeight.Medium, Hue.Secondary) : null,
            m.Load1 is { } load ? T(L($"负载 {load:0.00}", $"Load {load:0.00}"), 11, FontWeight.Medium, Hue.Secondary) : null);
        col.Children.Add(head);

        if (host.ShowCPU && m.CpuPercent is { } cpu)
            col.Children.Add(ResourceRow("CPU", cpu / 100, $"{(int)Math.Round(cpu)}%",
                m.Cores is { } c ? L($"{c} 核", $"{c} cores") : "", Hue.Load(cpu / 100)));
        if (host.ShowMemory && m.MemoryFraction is { } mem)
            col.Children.Add(ResourceRow(L("内存", "Memory"), mem, Format.Percent(mem),
                $"{Format.Bytes(m.MemoryUsed ?? 0)} / {Format.Bytes(m.MemoryTotal ?? 0)}", Hue.Load(mem)));
        if (host.ShowDisk && snap.Disks.Count > 0)
        {
            col.Children.Add(new Border { Height = 1, Background = Hue.Hairline.B() });
            var disks = V(8);
            foreach (var d in snap.Disks)
            {
                var free = Format.Bytes(Math.Max(0, d.TotalKB - d.UsedKB) * 1024);
                var tint = d.Fraction >= store.Settings.DiskWarnThreshold ? Hue.Coral : (d.Fraction >= 0.8 ? Hue.Amber : Hue.Blue);
                disks.Children.Add(ResourceRow(d.Mount, d.Fraction, Format.Percent(d.Fraction), L("剩 ", "free ") + free, tint, monoLabel: true));
            }
            col.Children.Add(disks);
        }
        return WorkbenchPanel(col, 16, 16);
    }

    static Control ResourceRow(string label, double fraction, string primary, string detail, Color tint, bool monoLabel = false)
    {
        var lbl = T(label, monoLabel ? 11.5 : 12, FontWeight.Medium, Hue.Secondary, mono: monoLabel);
        if (monoLabel) lbl.Head();
        return V(5,
            Row(8, Fill(lbl.Tip(label)),
                detail.Length > 0 ? T(detail, 11, color: Hue.Tertiary) : null,
                T(primary, 13, FontWeight.SemiBold)),
            new SlimBar { Fraction = Math.Clamp(fraction, 0, 1), Fill = tint.B(), BarHeight = 5 });
    }

    Control GpuCard(HostSnapshot snap)
    {
        int busy = snap.Gpus.Count(g => g.Utilization > 5 || g.MemoryFraction > 0.1);
        var busyColor = busy == snap.Gpus.Count ? Hue.Amber : Hue.Mint;
        var head = Row(8, T(L("GPU 状态", "GPUs"), 14, FontWeight.SemiBold),
            Capsule(T(L($"{busy}/{snap.Gpus.Count} 使用中", $"{busy}/{snap.Gpus.Count} busy"), 11.5, FontWeight.Medium, busyColor), busyColor.WithAlpha(0.12), 7, 2),
            Spacer,
            snap.Gpus.FirstOrDefault() is { } first ? T(GPUStat.ShortName(first.Name), 11.5, FontWeight.Medium, Hue.Secondary) : null);

        int cols = snap.Gpus.Count > 1 ? 2 : 1;
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10 };
        for (int c = 0; c < cols; c++) grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        int rows = (snap.Gpus.Count + cols - 1) / cols;
        for (int r = 0; r < rows; r++) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (int i = 0; i < snap.Gpus.Count; i++)
        {
            var item = GpuItem(snap.Gpus[i], snap.Gpus.Count == 1 || snap.Gpus[i].Name != snap.Gpus[0].Name);
            Grid.SetRow(item, i / cols);
            Grid.SetColumn(item, i % cols);
            grid.Children.Add(item);
        }
        return WorkbenchPanel(V(12, head, grid), 16, 16);
    }

    static Control GpuItem(GPUStat gpu, bool showName)
    {
        double util = Math.Clamp(gpu.Utilization / 100, 0, 1);
        double vram = Math.Clamp(gpu.MemoryFraction, 0, 1);
        var top = Row(6, T($"GPU {gpu.Index}", 11, FontWeight.SemiBold, mono: true),
            showName ? Fill(T(GPUStat.ShortName(gpu.Name), 10.5, color: Hue.Tertiary)) : Spacer,
            gpu.Temperature is { } temp ? T($"{(int)temp}°C", 10.5, FontWeight.Medium, temp >= 80 ? Hue.Coral : Hue.Secondary) : null);
        var utilVal = T($"{(int)Math.Round(gpu.utilizationOrZero())}%", 11, FontWeight.SemiBold).W(36);
        utilVal.TextAlignment = TextAlignment.Right;
        var utilRow = Row(8, T(L("算力", "Util"), 10.5, color: Hue.Tertiary).W(40),
            Fill(new SlimBar { Fraction = util, Fill = Hue.Progress, BarHeight = 5 }),
            utilVal);
        var vramText = $"{gpu.MemoryUsedMB / 1024:0.0}/{gpu.MemoryTotalMB / 1024:0}G";
        var vramVal = T(vramText, 10.5, FontWeight.Medium, vram > 0.9 ? Hue.Amber : Hue.Secondary).MinW(56);
        vramVal.TextAlignment = TextAlignment.Right;
        var vramRow = Row(8, T(L("显存", "VRAM"), 10.5, color: Hue.Tertiary).W(40),
            Fill(new SlimBar { Fraction = vram, Fill = (vram > 0.9 ? Hue.Amber : Hue.Violet).B(), BarHeight = 5 }),
            vramVal);
        return new Border
        {
            Padding = new Thickness(11),
            CornerRadius = new CornerRadius(11),
            Background = Hue.Surface.B(),
            BorderBrush = Hue.Hairline.B(),
            BorderThickness = new Thickness(0.75),
            Child = V(7, top, utilRow, vramRow),
        };
    }

    // —— 任务表 ——

    string EmptyMessage(HostConfig host, HostSnapshot snap)
    {
        if (!host.WatchJobs) return L("未开启任务监控", "Job monitoring is off");
        if (snap.Jobs.Count > 0) return L("没有匹配的任务", "No matching jobs");
        if (host.Paused || snap.Health.IsProblem) return L("暂无最新任务数据", "No current job data");
        if (snap.LastUpdate == null) return L("正在连接…", "Connecting…");
        return L("当前没有运行或排队的任务", "No active or pending jobs");
    }

    Control JobsCard(HostConfig host, HostSnapshot snap, List<RemoteJob> rows, HashSet<string> starred,
                     JobsStatus status, bool starredOnly, bool stale, Action clearFilters, Action<RemoteJob> onOpenJob)
    {
        var head = Row(10, T(L("任务列表", "Jobs"), 15, FontWeight.SemiBold),
            T(L($"{rows.Count} 条", $"{rows.Count} rows"), 12.5, FontWeight.Medium, Hue.Secondary),
            Spacer,
            status != JobsStatus.All || starredOnly ? ActionPill(L("清除筛选", "Clear Filters"), "xmark", clearFilters) : null);

        var col = V(0, head.Margin(0, 0, 0, 10), HostCardView.WorkbenchHeader());
        if (rows.Count == 0)
        {
            col.Children.Add(V(8, new PetView(PetMood.Idle, 28).HA(HorizontalAlignment.Center),
                T(EmptyMessage(host, snap), 12.5, color: Hue.Secondary).HA(HorizontalAlignment.Center))
                .Margin(0, 32, 0, 32));
        }
        else
        {
            foreach (var job in rows)
            {
                var captured = job;
                col.Children.Add(new Border { Height = 1, Background = Hue.Hairline.B() });
                col.Children.Add(HostCardView.JobRowButton(captured, host.Kind, stale ? null : snap.LastUpdate,
                    () => onOpenJob(captured), state, starred.Contains(captured.Id),
                    () => engine.ToggleStar(host.Id, captured)).Hgt(50).Op(stale ? 0.55 : 1));
            }
        }
        return WorkbenchPanel(col, 16, 18);
    }
}

static class GpuStatExt
{
    public static double utilizationOrZero(this GPUStat g) => double.IsFinite(g.Utilization) ? g.Utilization : 0;
}
