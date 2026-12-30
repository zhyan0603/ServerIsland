using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using ServerIsland.Core;
using ServerIsland.Desktop.Ui;
using static ServerIsland.Core.Lang;
using static ServerIsland.Desktop.Ui.Kit;

namespace ServerIsland.Desktop.Island;

/// 菜单（MenuFlyout / 右键菜单）。打开期间通知刘海不要收起。
public static class Menus
{
    public sealed record Entry(string Title, Action? Action = null, bool Checked = false, bool Header = false, bool Separator = false);

    public static Entry Sep => new("", Separator: true);

    static List<object> Build(IEnumerable<Entry> entries)
    {
        var items = new List<object>();
        foreach (var e in entries)
        {
            if (e.Separator) { items.Add(new Separator()); continue; }
            var mi = new MenuItem { Header = e.Title, IsEnabled = !e.Header };
            if (!e.Header)
            {
                mi.ToggleType = MenuItemToggleType.CheckBox;
                mi.IsChecked = e.Checked;
            }
            if (e.Action is { } a) mi.Click += (_, _) => a();
            items.Add(mi);
        }
        return items;
    }

    public static void Show(Control anchor, IEnumerable<Entry> entries, IslandState? state)
    {
        var f = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedLeft };
        foreach (var i in Build(entries)) f.Items.Add(i);
        if (state != null)
        {
            state.MenusOpen++;
            f.Closed += (_, _) =>
            {
                state.MenusOpen = Math.Max(0, state.MenusOpen - 1);
                if (state.MenusOpen == 0) state.OnInteractionIdle();
            };
        }
        f.ShowAt(anchor);
    }

    public static ContextMenu Context(IEnumerable<Entry> entries, IslandState? state)
    {
        var m = new ContextMenu();
        foreach (var i in Build(entries)) m.Items.Add(i);
        foreach (var i in m.Items.OfType<MenuItem>()) i.ToggleType = MenuItemToggleType.None;
        if (state != null)
        {
            m.Opened += (_, _) => state.MenusOpen++;
            m.Closed += (_, _) =>
            {
                state.MenusOpen = Math.Max(0, state.MenusOpen - 1);
                if (state.MenusOpen == 0) state.OnInteractionIdle();
            };
        }
        return m;
    }
}

public sealed class CardActions
{
    public Action Login = () => { };
    public Action Refresh = () => { };
    public Action<RemoteJob> OpenJob = _ => { };
    public Action History = () => { };
    public Action Picker = () => { };
    public Action AllJobs = () => { };
    public Action Partitions = () => { };
    public Action SwitchToDirect = () => { };
    public Action TogglePause = () => { };
    public Action<int?> SetInterval = _ => { };
    public Action ToggleMute = () => { };
    public Action TerminalLogin = () => { };
    public Action Terminal = () => { };
    /// 关注 / 取消关注某个任务；Starred 是这台服务器上关注的任务号（关注的任务排在前面）。
    public Action<RemoteJob> ToggleStar = _ => { };
    public HashSet<string> Starred = [];
    public int GlobalInterval = 60;
    public bool GlobalAuto = true;
    public bool LoggingIn;
    public bool CanTerminalLogin = true;
}

public static class HostCardView
{
    public static readonly int[] Presets = [15, 30, 60, 120, 300, 600];

    public static string IntervalLabel(int s)
    {
        if (s < 60) return L($"{s} 秒", $"{s} s");
        if (s % 60 == 0) return L($"{s / 60} 分钟", $"{s / 60} min");
        return L($"{s / 60} 分 {s % 60} 秒", $"{s / 60} min {s % 60} s");
    }

    public static string ShortInterval(int s) => s < 60 ? $"{s}s" : s % 60 == 0 ? $"{s / 60}m" : $"{s}s";

    public static Control Build(HostConfig host, HostSnapshot snap, CardActions a, IslandState state)
    {
        var p = IslandLayout.Parts(host, snap);
        var col = new StackPanel { Orientation = Orientation.Vertical };
        col.Children.Add(Header(host, snap, a, state).Hgt(IslandLayout.CardHeader));
        Control Gap() => new Control { Height = IslandLayout.SectionGap };

        if (p.Paused)
        {
            col.Children.Add(Gap());
            var text = snap.LastUpdate is { } lu
                ? LiveT(() => L($"自动刷新已暂停 · 数据停在 {Format.Relative(lu)}", $"Auto refresh paused · data from {Format.Relative(lu)}"), 10.5, color: Hue.Amber.WithAlpha(0.9))
                : T(L("自动刷新已暂停 · 不会连接这台服务器", "Auto refresh paused · not contacting this server"), 10.5, color: Hue.Amber.WithAlpha(0.9));
            col.Children.Add(Row(6,
                new Icon("pause", 10, Hue.Amber.WithAlpha(0.9).B()),
                Fill(text),
                LinkButton("refresh", L("刷新一次", "Refresh Once"), Hue.Cyan, a.Refresh),
                LinkButton("play", L("恢复", "Resume"), Hue.Mint, a.TogglePause)).Hgt(IslandLayout.EmptyRow));
        }
        if (p.Problem) { col.Children.Add(Gap()); col.Children.Add(ProblemRow(host, snap, a).Hgt(IslandLayout.ProblemRow)); }
        if (p.Connecting)
        {
            col.Children.Add(Gap());
            col.Children.Add(H(6, new MiniSpinner(9), T(L("正在连接…", "Connecting…"), 11, color: Hue.Tertiary)).Hgt(IslandLayout.EmptyRow));
        }
        if (p.Metrics) { col.Children.Add(Gap()); col.Children.Add(Metrics(host, snap).Hgt(IslandLayout.MetricsRow).Op(host.Paused ? 0.45 : 1)); }
        if (p.Warnings > 0)
        {
            col.Children.Add(new Control { Height = 6 });
            foreach (var w in snap.Warnings)
            {
                bool missing = IsMissingSqueue(w, host);
                var row = Row(5,
                    new Icon("warningFill", 9, Hue.Amber.WithAlpha(0.85).B()),
                    Fill(T(missing ? L("这台机器上没有 squeue，可能不是 Slurm 集群", "squeue not found — check Environment settings") : w, 10, color: Hue.Amber.WithAlpha(0.85)).Middle()),
                    missing
                        ? new Clickable(a.SwitchToDirect)
                        {
                            CornerRadius = new CornerRadius(100), Padding = new Thickness(7, 1.5),
                            Normal = Hue.Amber.WithAlpha(0.2), Hover = Hue.Amber.WithAlpha(0.3),
                            Child = T(L("改为直连服务器", "Switch to Direct"), 9.5, FontWeight.Bold, Hue.Amber),
                        }.Tip(L("如果是集群但 squeue 不在 PATH 里，请改在 设置 → 环境 → 连接后先执行 里加 module load slurm",
                                "If Slurm is installed but not on PATH, add e.g. module load slurm under Settings → Environment → Run First"))
                        : null);
                col.Children.Add(row.Hgt(IslandLayout.WarningRow).Tip(w + L("\n可以在 设置 → 高级 里调整", "\nAdjust under Settings → Advanced")));
            }
        }
        if (p.JobRows > 0)
        {
            col.Children.Add(Gap());
            var jobsCol = new StackPanel { Spacing = state.Workbench ? 0 : IslandLayout.JobGap };
            var jobs = MonitorEngine.StarredFirst(snap.Jobs, j => a.Starred.Contains(j.Id)).AsEnumerable();
            if (state.Workbench)
            {
                var search = new JobsFilter(Query: state.WorkbenchQuery);
                jobs = jobs.Where(j => search.Matches(j, false, host.DisplayName));
                jobsCol.Children.Add(WorkbenchHeader());
            }
            else jobs = jobs.Take(IslandLayout.MaxJobs);
            foreach (var job in jobs)
            {
                if (state.Workbench) jobsCol.Children.Add(new Border { Height = 1, Background = Hue.Hairline.B() });
                if (job.State == JobState.Completed)
                    jobsCol.Children.Add(state.Workbench
                        ? WorkbenchRow(job, null, null).Margin(6, 0, 6, 0).Hgt(49)
                        : JobRow(job, host.Kind, null, false, null).Hgt(IslandLayout.JobRow));
                else jobsCol.Children.Add(JobRowButton(job, host.Kind, host.Paused || snap.Health.IsProblem ? null : snap.LastUpdate, () => a.OpenJob(job), state,
                        a.Starred.Contains(job.Id), () => a.ToggleStar(job))
                    .Hgt(state.Workbench ? 49 : IslandLayout.JobRow).Op(host.Paused || snap.Health.IsProblem ? 0.45 : 1));
            }
            col.Children.Add(jobsCol);
        }
        if (p.More > 0 && !state.Workbench)
        {
            col.Children.Add(new Control { Height = 4 });
            var more = new Clickable(a.AllJobs)
            {
                Child = H(4, T(L($"还有 {p.More} 个任务，查看全部", $"{p.More} more — show all"), 10, FontWeight.Medium, Hue.Cyan.WithAlpha(0.9)),
                          new Icon("chevronRight", 9, Hue.Cyan.WithAlpha(0.9).B(), 3)),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(32, 0, 0, 0),
            };
            col.Children.Add(more.Hgt(IslandLayout.MoreRow));
        }
        if (p.EmptyJobs)
        {
            col.Children.Add(Gap());
            col.Children.Add(H(6, new Icon("moon", 10, Hue.Tertiary.B()),
                T(host.Kind.IsScheduler() ? L("队列里没有你的作业", "No jobs in the queue") : L("空闲中 · 没有在跑的任务", "Idle · nothing running"), 11, color: Hue.Tertiary))
                .Hgt(IslandLayout.EmptyRow));
        }

        var card = new Border
        {
            Padding = new Thickness(state.Workbench ? 16 : IslandLayout.CardPad),
            Height = state.Workbench ? double.NaN : IslandLayout.CardHeight(p),
            CornerRadius = new CornerRadius(16),
            Background = Hue.IsLight ? Hue.Card.B() : Hue.Vertical(Hue.W(0.075), Hue.W(0.035)),
            BorderBrush = Hue.IsLight ? Hue.CardBorder.B() : Hue.Vertical(Hue.W(0.14), Hue.W(0.03)),
            BorderThickness = new Thickness(Hue.IsLight ? 1 : 0.6),
            Child = col,
            ClipToBounds = true,
        };
        if (state.Workbench && Hue.IsLight)
            card.BoxShadow = new BoxShadows(new BoxShadow { Blur = 12, OffsetY = 2, Color = Hue.CardShadow });
        return card;
    }

    static Control LinkButton(string icon, string title, Color c, Action action) => new Clickable(action)
    {
        Child = H(3, new Icon(icon, 9.5, c.B(), 2.6), T(title, 10, FontWeight.SemiBold, c)),
        Padding = new Thickness(2, 0),
    };

    /// squeue / qstat 不存在（command not found / 未找到命令 / 退出码 127）。注意：用来匹配服务器输出，不能翻译。
    public static bool IsMissingSqueue(string w, HostConfig host)
    {
        if (!(host.Kind == HostKind.Slurm && w.StartsWith("squeue")) && !(host.Kind == HostKind.Pbs && w.StartsWith("qstat"))) return false;
        var l = w.ToLowerInvariant();
        return l.Contains("not found") || w.Contains("未找到") || l.Contains("no such file") || w.Contains("127");
    }

    static Control Header(HostConfig host, HostSnapshot snap, CardActions a, IslandState state)
    {
        var status = host.Paused ? L("已暂停自动刷新", "Auto refresh paused") : snap.Health.Kind switch
        {
            HealthKind.Ok => L("上次连接成功", "Last connection succeeded"),
            HealthKind.Unknown => L("等待首次刷新", "Waiting for the first refresh"),
            _ => snap.Health.Message,
        };
        var left = new ShrinkRow(7, 1,
            StatusDot(host.Paused ? Hue.Tertiary : Hue.For(snap.Health), 6.5).Tip(status),
            T(host.DisplayName, state.Workbench ? 15 : 13, FontWeight.SemiBold).Middle()
                .Tip(host.DisplayName == host.Alias ? host.DisplayName : $"{host.DisplayName} · {host.Alias}"),
            KindBadge(host.Kind).Tip(host.Kind.Label()),
            snap.RunningCount + snap.PendingCount > 0 ? JobCountChips(snap.RunningCount, snap.PendingCount, host.Paused) : null);

        var buttons = H(0,
            state.Workbench ? SmallIconButton("refresh", L("刷新这台服务器", "Refresh this server"), a.Refresh) : null,
            host.Kind == HostKind.Direct
                ? SmallIconButton("eye", L("从高负载进程中挑选要监听的进程", "Pick a busy process to watch"), a.Picker)
                : host.Kind == HostKind.Slurm
                    ? SmallIconButton("grid", L("分区空闲资源（按需查询 sinfo）", "Free partition resources (sinfo, on demand)"), a.Partitions, size: 10)
                    : null,
            SmallIconButton("terminal", L("在终端中打开这台服务器（ssh 登录）", "Open this server in a terminal (ssh)"), a.Terminal),
            SmallIconButton("history", L("历史记录：结束的任务、目录", "History: finished jobs and their folders"), a.History),
            IntervalMenu(host, a, state),
            SmallIconButton(host.Paused ? "play" : "pause",
                host.Paused ? L("恢复自动刷新", "Resume auto refresh") : L("暂停自动刷新（知道这台机器没有任务时用；仍可手动刷新）", "Pause auto refresh (manual refresh still works)"),
                a.TogglePause, host.Paused ? Hue.Amber : Hue.Tertiary, 9.5),
            SmallIconButton(host.Muted ? "bellSlash" : "bell",
                host.Muted ? L("取消静音", "Unmute") : L("静音这台服务器（不弹提示、不发通知、不响铃）", "Mute this server (no pop-ups, notifications or sounds)"),
                a.ToggleMute, host.Muted ? Hue.Amber : Hue.Tertiary));

        var right = H(7, buttons);
        var hostId = host.Id;
        var spinner = new MiniSpinner(10) { IsVisible = snap.IsRefreshing };
        if (state.IsHostRefreshing is { } queryRefresh)
            RefreshScope.Register(() => spinner.IsVisible = queryRefresh(hostId));
        right.Children.Add(spinner);
        if (snap.LastUpdate is { } t) right.Children.Add(LiveT(() => Format.Relative(t), 10, color: Hue.Tertiary)
            .Tip(L("上次刷新 ", "Last refresh ") + t.ToString("G")));
        if (snap.Latency is { } lat) right.Children.Add(T($"{(int)(lat * 1000)}ms", 10, color: Hue.Tertiary).Tip(L("本次查询耗时（含 SSH 往返）", "Query time incl. SSH round trip")));
        return Row(6, Fill(left), right);
    }

    static Control IntervalMenu(HostConfig host, CardActions a, IslandState state)
    {
        string label;
        if (host.Paused) label = L("暂停", "paused");
        else if (host.Interval == null && !a.GlobalAuto) label = L("手动", "manual");
        else label = ShortInterval(host.Interval ?? a.GlobalInterval);
        Clickable? b = null;
        b = new Clickable(() =>
        {
            var entries = new List<Menus.Entry>
            {
                new(L("跟随全局", "Global") + "（" + (a.GlobalAuto ? IntervalLabel(a.GlobalInterval) : L("仅手动", "manual")) + "）", () => a.SetInterval(null), host.Interval == null),
                Menus.Sep,
            };
            entries.AddRange(Presets.Select(s => new Menus.Entry(L($"每 {IntervalLabel(s)}", $"Every {IntervalLabel(s)}"), () => a.SetInterval(s), host.Interval == s)));
            Menus.Show(b!, entries, state);
        })
        {
            Height = 18,
            Padding = new Thickness(5, 0),
            CornerRadius = new CornerRadius(100),
            BorderBrush = Hue.W(0.12).B(),
            BorderThickness = new Thickness(1),
            Child = T(label, 9.5, FontWeight.SemiBold, host.Paused ? Hue.Tertiary.WithAlpha(0.6) : Hue.Tertiary),
            Margin = new Thickness(2, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        return b.Tip(L("这台服务器的轮询间隔", "Refresh interval for this server"));
    }

    static Control Metrics(HostConfig host, HostSnapshot snap)
    {
        var m = snap.Metrics;
        var row = H(16);
        if (host.ShowCPU && m.CpuPercent is { } cpu)
        {
            var help = string.Join(" · ", new[] { m.Cores is { } c ? L($"{c} 核", $"{c} cores") : null, m.Load1 is { } l ? L($"负载 {l:0.00}", $"load {l:0.00}") : null }.Where(s => s != null));
            row.Children.Add(MetricChip("CPU", cpu / 100, $"{(int)Math.Round(cpu)}%", help));
        }
        if (host.ShowMemory && m.MemoryFraction is { } f)
        {
            var used = Format.Bytes(m.MemoryUsed ?? 0);
            row.Children.Add(MetricChip(L("内存", "MEM"), f, $"{used[..^1]}/{Format.Bytes(m.MemoryTotal ?? 0)}", L($"已用 {Format.Percent(f)}", $"{Format.Percent(f)} used")));
        }
        if (host.ShowGPU && snap.Gpus.Count > 0)
        {
            if (snap.Gpus.Count <= 2) foreach (var g in snap.Gpus) row.Children.Add(GPUDetailChip(g, snap.Gpus.Count > 1));
            else row.Children.Add(GPUCells(snap.Gpus));
        }
        if (host.ShowDisk && snap.Disks.OrderByDescending(d => d.Fraction).FirstOrDefault() is { } d && d.Fraction >= 0.8)
            row.Children.Add(DiskChip(d, snap.Disks));
        return row;
    }

    static Control ProblemRow(HostConfig host, HostSnapshot snap, CardActions a)
    {
        bool isLogin = snap.Health.Kind == HealthKind.NeedsLogin;
        var msg = snap.Health.Message;
        var items = new List<object?>
        {
            new Icon(isLogin ? "key" : "wifiAlert", 12, (isLogin ? Hue.Amber : Hue.Coral).B(), 2.4),
            Fill(T(msg, 11.5, color: Hue.Secondary).Tip(msg)),
        };
        if (snap.LastUpdate is DateTime sample)
            items.Add(LiveT(() => L("上次成功 ", "Last OK ") + Format.Relative(sample), 10, color: Hue.Amber));
        if (isLogin)
        {
            if (a.LoggingIn)
            {
                items.Add(new MiniSpinner(10));
                items.Add(T(L("等待输入…", "Waiting…"), 10.5, color: Hue.Amber));
            }
            else
            {
                items.Add(PillButton(L("登录…", "Log In…"), Hue.Amber, a.Login)
                    .Tip(L($"弹出对话框输入密码 / 动态口令；连接会在后台保持（{host.KeepAlive.Label()}）", $"Enter your password / OTP in a dialog; the connection is kept for {host.KeepAlive.Label()}")));
                if (a.CanTerminalLogin) items.Add(SmallIconButton("terminal", L("改用终端登录", "Log in via Terminal"), a.TerminalLogin));
            }
        }
        items.Add(PillButton(L("重试", "Retry"), Hue.Secondary, a.Refresh));
        return Row(8, [.. items]);
    }

    // MARK: - 任务行

    /// 可点击的任务行：悬停高亮，点击查看详情。onStar 为 null 时不能关注（数组里的单个元素）。
    /// 关注按钮（星）是行里单独的按钮，它先处理点击并标记为已处理，不会同时打开详情。
    public static Control JobRowButton(RemoteJob job, HostKind kind, DateTime? sampledAt, Action action, IslandState? state,
                                       bool starred = false, Action? onStar = null)
    {
        var chevron = new Icon("chevronRight", 9, Hue.Tertiary.B(), 3) { IsVisible = false, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, -4, 0) };
        Control? star = onStar == null ? null : StarToggle(starred, onStar);
        bool table = state is { Workbench: true, Page.Kind: PageKind.List or PageKind.Jobs };
        if (star != null) star.IsVisible = table || starred;
        var grid = new Grid();
        grid.Children.Add(table ? WorkbenchRow(job, sampledAt, star) : JobRow(job, kind, sampledAt, starred, star));
        grid.Children.Add(chevron);
        var b = new Clickable(action)
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(6, 0),
            Margin = new Thickness(-6, 0),
            Normal = Colors.Transparent,
            Hover = Hue.W(0.07),
            Child = grid,
        };
        b.HoverChanged = h => { chevron.IsVisible = h; if (star != null) star.IsVisible = table || h || starred; };
        var entries = new List<Menus.Entry> { new(L("查看详情和日志", "Details & Log"), action) };
        if (onStar != null) entries.Add(new(starred ? L("取消关注", "Unstar") : L("关注", "Star"), onStar));
        entries.Add(Menus.Sep);
        if (job.Source != JobSource.ProgressFile)
            entries.Add(new(job.Source == JobSource.Process ? L("复制 PID", "Copy PID") : L("复制作业号", "Copy Job ID"), () => _ = Ui.Clipboard.SetText(b, job.Id)));
        entries.Add(new(L("复制名称", "Copy Name"), () => _ = Ui.Clipboard.SetText(b, job.Name)));
        if (job.Source == JobSource.Process && job.Detail.Length > 0)
            entries.Add(new(L("复制完整命令", "Copy Full Command"), () => _ = Ui.Clipboard.SetText(b, job.Detail)));
        b.ContextMenu = Menus.Context(entries, state);
        return b;
    }

    public static Control WorkbenchHeader()
    {
        TextBlock Label(string text, TextAlignment align = TextAlignment.Left)
        {
            var tb = T(text, 11, FontWeight.Medium, Hue.Secondary);
            tb.TextAlignment = align;
            return tb;
        }
        return Row(12, Fill(Label(L("任务", "Job")).Margin(22, 0, 0, 0)),
            Label(L("状态", "State")).W(82), Label(L("进度", "Progress")).W(168),
            Label(L("已运行", "Elapsed"), TextAlignment.Right).W(78),
            Label(L("预计剩余", "Est. left"), TextAlignment.Right).W(72)).Hgt(29);
    }

    // 工作台区分实际进度与已运行时间，不用时限推算百分比。
    static Control WorkbenchRow(RemoteJob job, DateTime? sampledAt, Control? star)
    {
        var color = Hue.For(job.State);
        var number = job.Source == JobSource.ProgressFile ? "" : (job.Source == JobSource.Process ? "PID " : "#") + job.Id;
        var info = job.State == JobState.Pending ? job.Partition ?? job.Detail : DetailText(job);
        var title = V(3, T(job.Name, 13, FontWeight.Medium).Middle().Tip(job.Name),
            Row(6, T(number, 10, color: Hue.Tertiary, mono: true), Fill(T(info, 11, color: Hue.Secondary).Tip(info))));
        Control progress;
        if (job.Array is { } a)
            progress = Row(8, Fill(new ArrayBar { Array = a, BarHeight = 5 }), T($"{a.Done + a.Failed}/{a.Total}", 11.5)).Tip(ArrayBar.Legend(a));
        else if (job.Progress is { } p)
            progress = Row(8, Fill(new SlimBar { Fraction = Math.Clamp(p, 0, 1), BarHeight = 5, Fill = Hue.Progress }),
                T(Format.Percent(p), 11.5, FontWeight.Medium, Hue.Mint));
        else progress = job.State == JobState.Pending
            ? T(PendingReason.Explain(job.Reason)?.Short ?? "—", 11.5, color: Hue.Amber)
            : T("—", 11.5, color: Hue.Secondary);
        Control state = job.Array != null && job.RunningUnits > 0 && job.PendingUnits > 0
            ? V(2, T(L($"{job.RunningUnits} 运行中", $"{job.RunningUnits} running"), 11, FontWeight.Medium, Hue.Mint),
                T(L($"{job.PendingUnits} 排队中", $"{job.PendingUnits} pending"), 11, FontWeight.Medium, Hue.Amber))
                .VA(VerticalAlignment.Center).Tip(ArrayBar.Legend(job.Array))
            : Capsule(T(job.State.Label(), 11, FontWeight.Medium, color), color.WithAlpha(0.1), 7, 3);
        var elapsed = LiveT(() => LiveElapsed(job, sampledAt) is double e ? Format.Duration(e) : "—", 11.5);
        elapsed.TextAlignment = TextAlignment.Right;
        var eta = T(sampledAt != null && job.Eta is double left ? Format.ShortDuration(left) : "—",
            11.5, color: Warning(job, sampledAt) == null ? Hue.Secondary : Hue.Amber);
        eta.TextAlignment = TextAlignment.Right;
        return Row(12, Fill(Row(6, star, Fill(title)).VA(VerticalAlignment.Center)),
            new Border { Child = state.HA(HorizontalAlignment.Left), Width = 82 }, progress.W(168),
            elapsed.W(78), eta.W(72).Tip(RightText(job, sampledAt)));
    }

    /// 任务行上的关注开关：实心琥珀色星 = 已关注；悬停在行上时显示空心星。
    public static Control StarToggle(bool on, Action action)
    {
        var icon = new Icon(on ? "starFill" : "star", 10, (on ? Hue.Amber : Hue.Tertiary).B());
        var c = new Clickable(action)
        {
            CornerRadius = new CornerRadius(100), Width = 16, Height = 16,
            Normal = Colors.Transparent, Hover = Hue.W(0.12),
            Child = icon,
        };
        c.HoverChanged = h => { icon.Brush = (on || h ? Hue.Amber : Hue.Tertiary).B(); icon.InvalidateVisual(); };
        return c.Tip(on ? L("取消关注", "Unstar") : L("关注：排在前面，可以只提醒关注的任务", "Star: keep it on top; alerts can be limited to starred jobs"));
    }

    /// 只读的关注标记（离屏预览等不能点的地方）。
    public static Control StarMark() => new Icon("starFill", 10, Hue.Amber.B()) { Width = 16 };

    /// 运行中的任务在两次采样之间本地继续计时，看起来是"活"的。
    static double? LiveElapsed(RemoteJob job, DateTime? sampledAt)
    {
        if (job.Elapsed is not { } e) return null;
        if (job.State == JobState.Running && sampledAt is { } t) return e + Math.Max(0, (DateTime.Now - t).TotalSeconds);
        return e;
    }

    static double? LiveFraction(RemoteJob job, DateTime? sampledAt)
    {
        if (job.Progress is { } p) return Math.Clamp(p, 0, 1);
        if (LiveElapsed(job, sampledAt) is { } e && job.Limit is { } l && l > 0) return Math.Min(e / l, 1);
        return null;
    }

    public static Control JobRow(RemoteJob job, HostKind kind, DateTime? sampledAt, bool starred = false, Control? star = null)
    {
        var nameHelp = job.Detail.Length == 0 || job.Detail == job.Name ? job.Name : $"{job.Name}\n{job.Detail}";
        var idHelp = job.Source == JobSource.Process ? L("右键可复制 PID", "Right-click to copy the PID")
                                                   : L("右键可复制作业号", "Right-click to copy the job ID");
        var line1 = new ShrinkRow(6, 0, T(job.Name, 12, FontWeight.Medium).Middle().Tip(nameHelp));
        if (job.Watched) line1.Children.Add(new Icon("eyeFill", 10, Hue.Mint.B()).Tip(L("手动监听的进程", "Watched process")));
        if (job.Array != null) line1.Children.Add(T(L($"数组 #{job.Id}", $"array #{job.Id}"), 9.5, FontWeight.SemiBold, Hue.Violet, mono: true).Tip(idHelp));
        else if (job.Source != JobSource.ProgressFile) line1.Children.Add(T(job.Source == JobSource.Slurm ? $"#{job.Id}" : $"pid {job.Id}", 9.5, color: Hue.Tertiary, mono: true).Tip(idHelp));
        if (star != null) line1.Children.Add(star);
        else if (starred) line1.Children.Add(StarMark());
        var right = LiveT(() => RightText(job, sampledAt), 10.5, FontWeight.Medium, Warning(job, sampledAt) != null ? Hue.Amber : job.HasRealProgress ? Hue.Mint : Hue.Secondary);
        var help = ProgressHelp(job, sampledAt);
        var top = Row(6, Fill(line1), right.Tip(help));

        Control bottom;
        if (job.Array is { } a)
        {
            bottom = Row(10, Fill(new ArrayBar { Array = a, BarHeight = 4 }.Tip(ArrayBar.Legend(a))), ArrayStatusText(a).W(210).Tip(ArrayBar.Legend(a)));
        }
        else if (job.State == JobState.Pending)
        {
            var r = PendingReason.Explain(job.Reason);
            bool act = r?.NeedsAction == true;
            var c = act ? Hue.Coral.WithAlpha(0.9) : Hue.Amber.WithAlpha(0.8);
            bottom = H(4, act ? new Icon("warningFill", 9, c.B()) : null, T(PendingText(job, r), 10, act ? FontWeight.SemiBold : FontWeight.Normal, c)).Tip(r?.Long ?? job.Detail);
        }
        else
        {
            var bar = new SlimBar
            {
                Fraction = LiveFraction(job, sampledAt),
                Fill = Warning(job, sampledAt) != null ? Hue.Amber.B() : job.HasRealProgress ? Hue.Progress : Hue.TimeProgress,
                BarHeight = job.HasRealProgress ? 4 : 2,
            };
            if (job.State == JobState.Completed)
            {
                var start = DateTime.UtcNow;
                var initial = bar.Fraction ?? 0;
                Avalonia.Threading.DispatcherTimer.Run(() => {
                    double t = Math.Clamp((DateTime.UtcNow - start).TotalSeconds / 0.5, 0, 1);
                    bar.Fraction = initial + (1 - initial) * t;
                    bar.InvalidateVisual();
                    return t < 1;
                }, TimeSpan.FromMilliseconds(32));
            }
            else LiveScope.Register(() => { var f = LiveFraction(job, sampledAt); if (f != bar.Fraction) { bar.Fraction = f; bar.InvalidateVisual(); } });
            var detail = T(DetailText(job), 10, color: Hue.Secondary).Tip(DetailText(job));
            detail.TextAlignment = TextAlignment.Right;
            bottom = Row(10, Fill(bar.Tip(help)), detail.W(210));
        }
        var type = job.Array != null ? L("数组作业", "Job array") : job.App?.Title ?? (job.Source switch
        {
            JobSource.Process => L("进程", "Process"),
            JobSource.ProgressFile => L("进度文件", "Progress file"),
            _ => kind.Badge(),
        });
        return Row(10, Icon(job).Tip($"{type} · {job.State.Label()}"), Fill(V(6, top, bottom).VA(VerticalAlignment.Center)));
    }

    static string ProgressHelp(RemoteJob job, DateTime? sampledAt)
    {
        if (job.Array is { } array) return ArrayBar.Legend(array);
        var elapsed = LiveElapsed(job, sampledAt);
        if (job.Limit is double limit && job.Progress == null)
        {
            var duration = L("时限 ", "Time limit ") + Format.Duration(limit);
            if (job.State == JobState.Pending || elapsed == null) return duration;
            return L("已运行 ", "Elapsed ") + Format.Duration(elapsed.Value) + " · " + duration
                + L("\n进度条表示已用时限比例", "\nThe bar shows the share of the time limit used");
        }
        if (job.Progress is double p)
            return (job.App?.Title ?? L("上报进度", "Reported progress")) + " · " + Format.Percent(p)
                + (job.Eta is double eta ? L(" · 预计剩余 ", " · Estimated time left ") + Format.Duration(eta) : "");
        return elapsed != null ? L("已运行 ", "Elapsed ") + Format.Duration(elapsed.Value) : job.State.Label();
    }

    static Control Icon(RemoteJob job)
    {
        var c = Hue.For(job.State);
        var name = job.State switch
        {
            JobState.Pending => "hourglass",
            JobState.Completing => "arrowDown",
            JobState.Completed => "check",
            JobState.Failed or JobState.Timeout => "xmark",
            JobState.Cancelled => "minus",
            JobState.Other => "question",
            _ => job.Array != null ? "stack" : job.App != null ? "atom" : job.Source switch
            {
                JobSource.Slurm => "bolt",
                JobSource.Process => "terminal",
                _ => "chart",
            },
        };
        return new Border
        {
            Width = 22, Height = 22,
            CornerRadius = new CornerRadius(11),
            Background = c.WithAlpha(0.15).B(),
            Child = new Icon(name, 11, c.B(), 2.8) { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    static string PendingText(RemoteJob job, PendingReason? r)
    {
        if (r == null) return job.Detail.Length == 0 ? L("等待调度", "Waiting") : job.Detail;
        // detail 形如 "(Priority) · a100"：保留分区
        var last = job.Detail.Split(" · ").Last();
        var partition = last.StartsWith('(') ? null : last;
        return string.Join(" · ", new[] { r.Short, partition }.Where(s => !string.IsNullOrEmpty(s)));
    }

    static string? Warning(RemoteJob job, DateTime? sampledAt)
    {
        if (job.State != JobState.Running || job.Array != null) return null;
        if (job.OverrunSamples >= 3 && job.Overrun is double extra)
            return L("预计超出 ", "Over by ") + Format.ShortDuration(extra);
        if (job.Limit is double limit && limit > 0 && LiveElapsed(job, sampledAt) is double e && e >= limit * 0.9)
            return L("时限剩余 ", "Limit left ") + Format.ShortDuration(Math.Max(0, limit - e));
        return null;
    }

    static string RightText(RemoteJob job, DateTime? sampledAt)
    {
        if (job.State == JobState.Completed) return "100%";
        if (Warning(job, sampledAt) is string warning) return warning;
        if (job.Array is { } a) return L($"完成 {a.Done + a.Failed}/{Math.Max(a.Total, 1)}", $"{a.Done + a.Failed}/{Math.Max(a.Total, 1)} done");
        if (job.State == JobState.Pending) return job.Limit is { } l ? L("上限 ", "limit ") + Format.Duration(l) : job.State.Label();
        var live = LiveElapsed(job, sampledAt);
        if (job.Progress is { } p)
        {
            var s = Format.Percent(p);
            if (job.Eta is { } eta) s += L(" · 约剩 ", " · ~") + Format.ShortDuration(eta);
            else if (job.App != null) { }   // 计算软件：还没有两次采样，暂时不估算
            else if (live is { } e && p > 0.01 && p < 1) s += L(" · 约剩 ", " · ~") + Format.ShortDuration(e * (1 - p) / p);
            return s;
        }
        if (live is { } el) return job.Limit is double lim && lim > 0 ? Format.Duration(el) + L(" · 时限已用 ", " · limit used ") + Format.Percent(Math.Min(1, el / lim)) : Format.Duration(el);
        return job.State.Label();
    }

    static string DetailText(RemoteJob job)
    {
        if (!string.IsNullOrEmpty(job.Message)) return job.Message;
        if (job.Source == JobSource.Process)
        {
            var parts = new List<string>();
            if (job.GpuMemoryMB is { } g) parts.Add(L("显存 ", "VRAM ") + Format.Bytes(g * 1_048_576));
            if (job.CpuPercent is { } c) parts.Add($"CPU {(int)c}%");
            if (job.MemoryBytes is { } m) parts.Add(L("内存 ", "MEM ") + Format.Bytes(m));
            return string.Join(" · ", parts);
        }
        return job.Detail;
    }

    /// 数组状态文字，颜色和 ArrayBar 的分段一致：运行蓝、排队灰、失败红。
    public static Control ArrayStatusText(ArrayInfo a)
    {
        var parts = new List<(string, Color)>();
        if (a.Running.Count > 0) parts.Add((L($"运行 {a.Running.Count}", $"{a.Running.Count} running"), Hue.Cyan));
        if (a.Pending > 0) parts.Add((L($"排队 {a.Pending}", $"{a.Pending} pending"), Hue.Secondary));
        if (a.Failed > 0) parts.Add((L($"失败 {a.Failed}", $"{a.Failed} failed"), Hue.Coral));
        var tb = new TextBlock { FontSize = 10, FontFamily = Hue.Sans, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0) tb.Inlines!.Add(new Avalonia.Controls.Documents.Run(" · ") { Foreground = Hue.Tertiary.WithAlpha(0.6).B() });
            tb.Inlines!.Add(new Avalonia.Controls.Documents.Run(parts[i].Item1) { Foreground = parts[i].Item2.B() });
        }
        return tb;
    }

    // MARK: - 合并的空闲机器

    public static Control IdleHostsRow(List<(HostConfig Host, HostSnapshot Snap)> hosts, bool expanded, Action action)
    {
        var names = H(10);
        foreach (var (h, s) in hosts)
            names.Children.Add(H(4, h.Paused ? new Icon("pause", 7, Hue.Tertiary.B()) : StatusDot(Hue.For(s.Health), 5),
                                 T(h.DisplayName, 11, color: Hue.Tertiary)).Tip(Summary(h, s)));
        var toggle = H(3, T(expanded ? L("收起", "Hide") : L("展开", "Show"), 10, FontWeight.Medium, Hue.Cyan.WithAlpha(0.85)),
                       new Icon(expanded ? "chevronUp" : "chevronDown", 8, Hue.Cyan.WithAlpha(0.85).B(), 3));
        var content = Row(8, new Icon("moon", 10.5, Hue.Tertiary.B()),
            T(L($"{hosts.Count} 台空闲", $"{hosts.Count} idle"), 11, FontWeight.SemiBold, Hue.Secondary),
            Fill(new Border { ClipToBounds = true, Child = names }), toggle);
        var b = new Clickable(action)
        {
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(IslandLayout.CardPad, 0),
            Normal = Hue.W(0.04),
            Hover = Hue.W(0.07),
            BorderBrush = Hue.W(0.08).B(),
            BorderThickness = new Thickness(0.6),
            Child = content,
        };
        return b.Tip(L("没有任务的机器合并在这里；可以在 设置 → 通用 里关闭", "Servers with no jobs are grouped here; turn off in Settings → General"));
    }

    static string Summary(HostConfig host, HostSnapshot snap)
    {
        if (host.Paused) return L($"{host.DisplayName} · 自动刷新已暂停", $"{host.DisplayName} · auto refresh paused");
        var m = snap.Metrics;
        var parts = new List<string> { host.DisplayName };
        if (m.CpuPercent is { } c) parts.Add($"CPU {(int)Math.Round(c)}%");
        if (m.MemoryFraction is { } f) parts.Add(L("内存 ", "MEM ") + Format.Percent(f));
        if (snap.Gpus.Count > 0) parts.Add($"GPU {snap.Gpus.Count(g => g.Utilization >= 10)}/{snap.Gpus.Count}" + L(" 在用", " busy"));
        return string.Join(" · ", parts);
    }
}
