using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ServerIsland.Core;
using ServerIsland.Desktop.Platform;
using ServerIsland.Desktop.Ui;
using static ServerIsland.Core.Lang;
using static ServerIsland.Desktop.Ui.Kit;

namespace ServerIsland.Desktop.Island;

/// 展开面板里的二级页面（与 Swift 版 IslandPages.swift 对应）。每个页面固定高 IslandLayout.PageHeight。
public sealed partial class IslandPages(MonitorEngine engine, IslandState st)
{
    void Back() => st.Page = IslandPage.List;

    /// 详情页的返回：从全部任务页打开时回到那里。
    void BackFromJob()
    {
        var to = st.ReturnPage ?? IslandPage.List;
        st.ReturnPage = null;
        st.Page = to;
    }

    Control PageHeader(string title, string subtitle, Action onBack, Control? trailing)
    {
        if (st.Workbench)
            return Row(10, Fill(T(subtitle, 12, color: Hue.Secondary).Middle()), trailing).Hgt(28);
        var titles = V(1, T(title, 13.5, FontWeight.SemiBold).Middle(), T(subtitle, 10.5, color: Hue.Tertiary).Middle());
        return Row(10, IconButton("chevronLeft", L("返回", "Back"), onBack), Fill(titles), trailing).Hgt(30);
    }

    /// 宽度 / 高度固定的页面骨架：标题行 + 若干行（其中 star 行占满剩余高度）。
    static Grid Rows(string spec, params Control[] children)
    {
        var g = new Grid { RowDefinitions = new RowDefinitions(spec), Height = IslandLayout.PageHeight };
        int r = 0;
        foreach (var c in children)
        {
            Grid.SetRow(c, r);
            g.Children.Add(c);
            r += 2;
        }
        return g;
    }

    ScrollViewer Scroll(Control content, bool indicators = false, bool inset = false) =>
        st.Workbench && !inset ? WorkbenchWindow.ScrollArea(content) : new()
    {
        Content = content,
        VerticalScrollBarVisibility = indicators ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
    };

    static Control Centered(string text, double top = 40) =>
        T(text, 11.5, color: Hue.Tertiary).HA(HorizontalAlignment.Center).Margin(0, top, 0, 0);

    static Control Loading(double top = 40) => new MiniSpinner(14).HA(HorizontalAlignment.Center).Margin(0, top, 0, 0);

    // MARK: - 任务详情

    public Control JobDetail(HostConfig host, RemoteJob job, DateTime? sampledAt, bool stillListed, Action<RemoteJob> openElement)
    {
        var s = st.StateFor(() => new JobDetailState());
        if (!s.Started && job.Array == null && !PreviewMode)
        {
            s.Started = true;
            _ = DetailLoop(host, job, s);
        }
        string kindText = job.Array != null ? L($"数组作业 #{job.Id}", $"Job array #{job.Id}")
            : job.Source == JobSource.Slurm ? L($"作业 #{job.Id}", $"Job #{job.Id}")
            : job.Source == JobSource.Process ? $"PID {job.Id}" : L("进度文件", "Progress file");
        var trailing = H(6);
        // 数组里的单个元素不能单独关注（关注的是整个数组）
        if (job.Array != null || job.ArrayJobID == null)
        {
            bool starred = engine.IsStarred(host.Id, job.Id);
            trailing.Children.Add(IconButton(starred ? "starFill" : "star",
                starred ? L("取消关注", "Unstar") : L("关注：排在前面，可以只提醒关注的任务", "Star: keep it on top; alerts can be limited to starred jobs"),
                () => engine.ToggleStar(host.Id, job), active: starred, activeTint: Hue.Amber));
        }
        if (job.Source != JobSource.ProgressFile)
            trailing.Children.Add(CopyButton(job.Id, job.Source == JobSource.Process ? L("复制 PID", "Copy PID") : L("复制作业号", "Copy job ID"),
                                             job.Source == JobSource.Process ? "PID" : L("作业号", "Job ID")));
        trailing.Children.Add(CopyButton(DebugContext.Format(host, job, s.Detail),
            L("复制排障上下文（作业信息、软件进度与日志末尾），可直接粘贴给 AI 排查",
              "Copy diagnostics (job info, solver progress, and log tail) to paste into an AI assistant"),
            L("给 AI", "For AI"), "sparkles"));
        var sc = Hue.For(job.State);
        trailing.Children.Add(Capsule(T(job.State.Label(), 10, FontWeight.Bold, sc), sc.WithAlpha(0.15), 7, 2.5));
        bool spinning = s.Loading || engine.Snapshots.GetValueOrDefault(host.Id)?.IsRefreshing == true;
        trailing.Children.Add(IconButton("refresh", L("刷新任务状态、详情与曲线", "Refresh job status, details & curves"),
            () => _ = RefreshDetail(host, job, s), spinning: spinning));
        var header = PageHeader(job.Name, $"{host.DisplayName} · {kindText}" + (stillListed ? "" : L(" · 已不在列表中", " · no longer listed")), BackFromJob, trailing);

        if (job.Array is { } a)
        {
            if (CostText(host, job) is { } ct)
                return Rows("Auto,8,Auto,8,*,10,30", header,
                    H(6, new Icon(Billing.IconFor(engine.Store.Settings.Currency), 11, Hue.Secondary.B(), 1.8), T(ct, 10.5, color: Hue.Secondary)),
                    ArrayOverview(job, a, openElement), DangerZone(host, job, sampledAt, stillListed, s));
            return Rows("Auto,10,*,10,30", header, ArrayOverview(job, a, openElement), DangerZone(host, job, sampledAt, stillListed, s));
        }
        var parts = new List<Control> { header, Fields(host, job, s) };
        var spec = "Auto,10,Auto,10";
        bool expanded = s.ExpandedChart is int selected && selected >= 0 && selected < s.Curves.Count;
        if (s.Curves.Count > 0)
        {
            var charts = new Grid { ColumnDefinitions = new ColumnDefinitions(expanded ? "*" : string.Join(",8,", s.Curves.Select(_ => "*"))) };
            for (int i = 0; i < s.Curves.Count; i++)
            {
                if (expanded && s.ExpandedChart != i) continue;
                int index = i;
                if (!s.ChartSelections.TryGetValue(i, out var selection)) s.ChartSelections[i] = selection = new();
                var c = CurveChart.Build(s.Curves[i], !expanded && s.Curves.Count > 1, selection, expanded, () => {
                    s.ExpandedChart = expanded ? null : index;
                    st.RequestRebuild();
                });
                Grid.SetColumn(c, expanded ? 0 : i * 2);
                charts.Children.Add(c);
            }
            parts.Add(expanded ? charts : charts.Hgt(104));
            if (!expanded) spec += ",Auto,10";
        }
        if (!expanded) parts.Add(LogBox(host, s));
        parts.Add(DangerZone(host, job, sampledAt, stillListed, s));
        spec += ",*,10,30";
        return Rows(spec, [.. parts]);
    }

    public static bool PreviewMode => Preview.PreviewRenderer.Active;

    RemoteJob LiveJob(Guid hostId, RemoteJob fallback)
    {
        var snap = engine.Snapshots.GetValueOrDefault(hostId);
        return snap?.Jobs.FirstOrDefault(x => x.Id == fallback.Id)
            ?? snap?.Jobs.Where(x => x.Array != null).SelectMany(x => x.Array!.Running).FirstOrDefault(x => x.Id == fallback.Id)
            ?? fallback;
    }

    async Task DetailLoop(HostConfig host, RemoteJob job, JobDetailState s)
    {
        // 打开期间每 4 秒刷新一次日志末尾；曲线（增量）每 20 秒一次。离开页面自动停止。
        int tick = 0;
        while (!s.Disposed)
        {
            await LoadDetail(host, job, s);
            if (tick % 5 == 0)
                await LoadCurves(host, job, s);
            tick++;
            try { await Task.Delay(4000, s.Token); } catch { return; }
        }
    }

    async Task RefreshDetail(HostConfig host, RemoteJob job, JobDetailState s)
    {
        if (PreviewMode) return;
        // 同时刷新该服务器快照（更新进度、Loss、状态、费用与数组元素）以及详情日志与曲线。
        engine.Refresh(host.Id);
        if (job.Array != null) { st.RequestRebuild(); return; }
        await LoadDetail(host, job, s);
        await LoadCurves(host, job, s);
    }

    async Task LoadDetail(HostConfig host, RemoteJob job, JobDetailState s)
    {
        s.LoadingCount++;
        s.Loading = true;
        st.RequestRebuild();
        try
        {
            var d = await engine.FetchDetail(host, LiveJob(host.Id, job));
            if (s.Disposed) return;
            s.Detail = d;
        }
        finally
        {
            s.LoadingCount = Math.Max(0, s.LoadingCount - 1);
            s.Loading = s.LoadingCount > 0;
            if (!s.Disposed) st.RequestRebuild();
        }
    }

    async Task LoadCurves(HostConfig host, RemoteJob job, JobDetailState s)
    {
        var live = LiveJob(host.Id, job);
        if (live.App is not { } app || AppCurves.SourcesFor(app).Count == 0) return;
        s.LoadingCount++;
        s.Loading = true;
        st.RequestRebuild();
        try
        {
            var c = await engine.FetchCurves(host, app);
            if (!s.Disposed) s.Curves = c;
        }
        finally
        {
            s.LoadingCount = Math.Max(0, s.LoadingCount - 1);
            s.Loading = s.LoadingCount > 0;
            if (!s.Disposed) st.RequestRebuild();
        }
    }

    /// 计算软件识别到的信息，排在服务器字段前面。
    static List<(string, string)> AppFields(RemoteJob job)
    {
        if (job.State == JobState.Pending && PendingReason.Explain(job.Reason) is { } r)
            return [(L("排队原因", "Pending reason"), r.Short + "：" + r.Long.Replace("\n", " "))];
        if (job.App is not { } a) return [];
        var f = new List<(string, string)> { (L("软件", "Software"), a.Title) };
        if (a.IsTraining) f.Clear();
        if (!a.IsTraining && a.Current is { } c)
        {
            var p = AppProgress.Compact(c) + (a.Total is { } t ? " / " + AppProgress.Compact(t) : "") + " " + a.Unit;
            if (a.Fraction is { } fr) p += $"（{Format.Percent(fr)}）";
            if (!a.HasTarget)
            {
                p += a.Kind switch
                {
                    AppKind.Gpumd => L("，run.in 无 run 步数", ", no run steps in run.in"),
                    AppKind.Nep or AppKind.Gnep or AppKind.Wpt => L("，未设目标按默认值", ", default target"),
                    AppKind.TorchNep or AppKind.Mace or AppKind.Hyff => L("，没读到总 epoch", ", total epochs unknown"),
                    AppKind.DeepMd => L("，没读到总步数", ", total steps unknown"),
                    AppKind.Vasp => a.Vasp == VaspMode.Relax ? L("（收敛前不知道总步数）", " (total unknown until converged)") : "",
                    _ => "",
                };
            }
            f.Add((L("进度", "Progress"), p));
        }
        if (!a.IsTraining && a.Rate is { } rate) f.Add((L("速度", "Speed"), AppProgress.Compact(rate) + L($" {a.Unit}/秒", $" {a.Unit}/s")));
        if (!a.IsTraining && a.Eta is { } eta) f.Add((L("预计剩余", "ETA"), Format.Duration(eta)));
        if (a.UpdatedAt is { } u) f.Add((L("输出更新", "Last output"), Format.Relative(u)));
        if (a.EndMarker is { } m) f.Add((L("结束标记", "End marker"), m ? L("已正常结束", "finished normally") : L("还没有出现", "not yet")));
        if (a.Neigh is { } n)
            f.Add((L("近邻", "Neighbors"), L($"径向 {n.RadialActual}/{n.RadialMax} · 角向 {n.AngularActual}/{n.AngularMax}",
                                              $"radial {n.RadialActual}/{n.RadialMax} · angular {n.AngularActual}/{n.AngularMax}")));
        if (a.Losses.Count > 0 && (!a.IsTraining || a.Losses.Count > 4))
            f.Add(("Loss", string.Join(" · ", a.Losses.Where(l => l.Label is not ("L1" or "L2")).Select(l => $"{l.Label} {AppProgress.Sci(l.V)}"))));
        f.Add((L("工作目录", "Directory"), a.Dir));
        return f;
    }

    Control Fields(HostConfig host, RemoteJob job, JobDetailState s)
    {
        var all = AppFields(job);
        if (job.App?.Eta != null) all.RemoveAll(kv => kv.Item1 == L("速度", "Speed") || kv.Item1 == L("预计剩余", "ETA"));
        // 费用整行显示（见下面的 longKeys），不会因为字段太多被截掉
        if (CostText(host, job) is { } cost) all.Insert(0, (L("费用", "Cost"), cost));
        foreach (var kv in s.Detail?.Fields ?? []) if (!all.Any(x => x.Item1 == kv.Key)) all.Add((kv.Key, kv.Value));
        var longKeys = new HashSet<string> { L("命令", "Command"), L("工作目录", "Directory"), L("资源", "Resources"), L("节点", "Nodes"), "Loss", L("费用", "Cost"),
                                             L("近邻", "Neighbors"), L("进度", "Progress"), L("排队原因", "Pending reason") };
        var shortF = all.Where(x => !longKeys.Contains(x.Item1)).Take(job.App == null ? 8 : 10).ToList();
        var wide = all.Where(x => longKeys.Contains(x.Item1)).ToList();

        var col = V(5);
        if (job.App is { IsTraining: true } train)
        {
            col.Children.Add(Row(10, T(train.Title, 12, FontWeight.SemiBold),
                Fill(T(train.TrainingPosition, 12, FontWeight.SemiBold, Hue.Cyan)),
                T(train.Fraction is double f ? (train.HasTarget ? "" : "≈ ") + Format.Percent(f) : "", 12, FontWeight.SemiBold, Hue.Mint)));
            if (train.Fraction is double fraction)
                col.Children.Add(new SlimBar { Fraction = fraction, Fill = Hue.Progress, BarHeight = 4 });
            var metrics = train.Losses.Where(x => x.Label is not ("L1" or "L2")).Take(4).ToArray();
            if (metrics.Length > 0)
                col.Children.Add(Row(6, metrics.Select((x, index) => (object)Fill(V(2,
                    T(AppProgress.Sci(x.V), 15, FontWeight.SemiBold, index == 0 ? Hue.Mint : Hue.Text).HA(HorizontalAlignment.Center),
                    T(x.Label, 10, color: Hue.Secondary).HA(HorizontalAlignment.Center)))).ToArray()));
            if (train.SpeedLabel is string speed)
                col.Children.Add(Row(6, T(L("速度 ", "Speed ") + speed, 10, color: Hue.Secondary), Spacer,
                    T(train.HasTarget && train.Eta is double left ? L("预计剩余 ", "ETA ") + Format.Duration(left) : "",
                        10, color: job.OverrunSamples >= 3 ? Hue.Amber : Hue.Secondary)));
        }
        else if (job.App is { Eta: double eta, Rate: double rate, Fraction: double progress } app)
        {
            Control Metric(string label, string value, Color color) => V(2,
                T(value, 15, FontWeight.SemiBold, color).HA(HorizontalAlignment.Center),
                T(label, 10, color: Hue.Secondary).HA(HorizontalAlignment.Center));
            col.Children.Add(Row(6, Fill(Metric(L("进度", "Progress"), Format.Percent(progress), Hue.Mint)),
                Fill(Metric(L("速度", "Speed"), AppProgress.Compact(rate) + $" {app.Unit}/s", Hue.Text)),
                Fill(Metric(L("预计剩余", "ETA"), Format.Duration(eta), job.OverrunSamples >= 3 ? Hue.Amber : Hue.Text))));
        }
        if (s.Detail?.Error is { } err)
            col.Children.Add(H(6, new Icon("warningFill", 11, Hue.Amber.B()), T(err, 11, color: Hue.Amber)));
        else if (s.Detail == null)
            col.Children.Add(H(6, new MiniSpinner(10), T(L("正在从服务器读取…", "Loading from server…"), 11, color: Hue.Tertiary)));
        if (shortF.Count > 0)
        {
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,14,*"), RowSpacing = 5 };
            int rows = (shortF.Count + 1) / 2;
            for (int i = 0; i < rows; i++) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (int i = 0; i < shortF.Count; i++)
            {
                var row = FieldRow(shortF[i].Item1, shortF[i].Item2);
                Grid.SetRow(row, i / 2);
                Grid.SetColumn(row, i % 2 == 0 ? 0 : 2);
                grid.Children.Add(row);
            }
            col.Children.Add(grid);
        }
        foreach (var (k, v) in wide) col.Children.Add(FieldRow(k, v));
        // 字段很多时卡片内部滚动，给下面的日志留出空间。
        var sv = Scroll(col, indicators: true);
        sv.MaxHeight = s.Curves.Count > 0 ? 138 : 196;
        return RoundedCard(sv, 12, Hue.Card, 10);
    }

    static Control FieldRow(string k, string v)
    {
        var value = new SelectableTextBlock
        {
            Text = v, FontSize = 10.5, FontFamily = Hue.Mono, Foreground = Hue.Secondary.B(),
            TextTrimming = TextTrimming.PrefixCharacterEllipsis, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center,
        }.Tip(v);
        bool copy = k == L("工作目录", "Directory") || k == L("命令", "Command") || k == L("节点", "Nodes");
        return Row(8, T(k, 10, FontWeight.Medium, Hue.Tertiary).W(58), Fill(value), copy ? CopyButton(v, L("复制", "Copy ") + k) : null);
    }

    Control LogBox(HostConfig host, JobDetailState s)
    {
        var log = s.ShowStderr ? s.Detail?.Stderr : s.Detail?.Stdout;
        var header = H(6, T(L("日志末尾", "Log tail"), 10.5, FontWeight.SemiBold, Hue.Secondary));
        if (s.Detail?.Stderr != null)
        {
            header.Children.Add(Segment("stdout", !s.ShowStderr, () => { s.ShowStderr = false; st.RequestRebuild(); }));
            header.Children.Add(Segment("stderr", s.ShowStderr, () => { s.ShowStderr = true; st.RequestRebuild(); }));
        }
        var right = H(6);
        if (log?.Path is { } path)
        {
            header.Children.Add(T(path, 9.5, color: Hue.Tertiary, mono: true).Head().Tip(path).W(Math.Min(220, path.Length * 6.2)));
            header.Children.Add(CopyButton(path, L("复制日志路径", "Copy log path")));
            header.Children.Add(CopyButton($"ssh {host.Alias} " + RemoteScript.ShellQuote("tail -f " + RemoteScript.ShellQuote(path)),
                L("复制一条可以在本机终端里实时查看日志的命令", "Copy a command to follow this log from your terminal"), "tail -f"));
        }
        if (s.Detail?.Fields.FirstOrDefault(f => f.Key == L("工作目录", "Directory")).Value is { Length: > 0 } dir)
            right.Children.Add(SmallIconButton("terminal", L("在终端中打开（ssh 到工作目录）", "Open in Terminal (ssh to the directory)"),
                () => Shell.OpenShellInTerminal(host, dir)));

        var lines = new StackPanel { Spacing = 1, Margin = new Thickness(8) };
        if (log is { Lines.Count: > 0 })
        {
            foreach (var line in log.Lines)
                lines.Children.Add(new SelectableTextBlock
                {
                    Text = line.Length == 0 ? " " : line, FontSize = 10, FontFamily = Hue.Mono, Foreground = Tint(line).B(),
                    TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis,
                });
        }
        else
        {
            lines.Children.Add(T(log?.Note ?? (s.Detail == null ? "" : L("（日志为空）", "(empty log)")), 10.5, color: Hue.Tertiary));
        }
        if (st.Workbench) lines.Margin += new Thickness(0, 0, 14, 0);
        var scroll = Scroll(lines, indicators: true, inset: true);
        // 行数变了就滚到最底；没变时保留用户的滚动位置。
        int count = log?.Lines.Count ?? 0;
        bool jump = count != s.LastLogCount;
        var restore = s.LogOffset;
        s.LastLogCount = count;
        scroll.ScrollChanged += (_, _) => s.LogOffset = scroll.Offset;
        Dispatcher.UIThread.Post(() => { if (jump) scroll.ScrollToEnd(); else scroll.Offset = restore; }, DispatcherPriority.Loaded);
        var box = new Border
        {
            Background = Hue.W(0.04).B(),
            BorderBrush = Hue.Hairline.B(),
            BorderThickness = new Thickness(0.5),
            CornerRadius = new CornerRadius(10),
            Child = scroll,
            ClipToBounds = true,
        };
        var g = new Grid { RowDefinitions = new RowDefinitions("Auto,6,*") };
        g.Children.Add(Row(6, Fill(new Border { ClipToBounds = true, Child = header }), right));
        Grid.SetRow(box, 2);
        g.Children.Add(box);
        return g;
    }

    static Control Segment(string title, bool on, Action action) => new Clickable(action)
    {
        CornerRadius = new CornerRadius(100),
        Padding = new Thickness(6, 2),
        Normal = Hue.W(on ? 0.14 : 0),
        Hover = Hue.W(on ? 0.18 : 0.08),
        Child = T(title, 9.5, FontWeight.SemiBold, on ? Hue.Text : Hue.Tertiary, mono: true),
    };

    /// 报错行标红，便于一眼看到。
    public static Color Tint(string line)
    {
        var l = line.ToLowerInvariant();
        if (l.Contains("error") || l.Contains("traceback") || l.Contains("exception") || l.Contains("out of memory") || l.Contains("killed") || l.Contains("fatal") || l.Contains("oom-kill") || l.Contains("oom_kill"))
            return Hue.Coral.WithAlpha(0.9);
        if (l.Contains("warn")) return Hue.Amber.WithAlpha(0.85);
        if (l.Contains("general timing and accounting") || l.Contains("total wall time:") || l.Contains("finished successfully")) return Hue.Mint;
        return Hue.Secondary;
    }

    // MARK: 取消

    Control DangerZone(HostConfig host, RemoteJob job, DateTime? sampledAt, bool stillListed, JobDetailState s)
    {
        bool cancellable = job.Source != JobSource.ProgressFile && job.State.IsActive() && stillListed;
        if (!cancellable) return new Control();
        if (!host.AllowCancel)
        {
            var link = new Clickable(st.OpenSettings) { Child = T(L("打开设置", "Open Settings"), 10.5, FontWeight.Medium, Hue.Cyan) };
            var lockIcon = new Icon("lock", 10, Hue.Tertiary.B()) { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) };
            link.VerticalAlignment = VerticalAlignment.Center;
            link.Margin = new Thickness(6, 0, 0, 0);
            var hint = T(L($"如需在这里取消任务，请先在设置中为「{host.DisplayName}」开启「允许取消任务」", $"To cancel jobs here, enable “Allow Cancelling” for {host.DisplayName} in Settings"), 10.5, color: Hue.Tertiary);
            DockPanel.SetDock(lockIcon, Dock.Left);
            DockPanel.SetDock(link, Dock.Right);
            return new DockPanel { LastChildFill = true, Children = { lockIcon, link, hint } };
        }
        switch (s.Stage)
        {
            case CancelStageKind.Idle:
                var title = job.Array != null ? L("按住以取消整个数组", "Hold to cancel array")
                    : job.Source == JobSource.Slurm ? L("按住以取消作业", "Hold to cancel job") : L("按住以终止进程", "Hold to stop process");
                return Row(0, Spacer, new HoldToConfirm(title, Hue.Coral, 1.5, () => { s.Stage = CancelStageKind.Confirm; s.Force = false; st.RequestRebuild(); }, st));
            case CancelStageKind.Confirm:
                return ConfirmRow(host, job, sampledAt, s);
            case CancelStageKind.Running:
                return Row(6, Spacer, new MiniSpinner(10), T(L("正在执行…", "Running…"), 11, color: Hue.Secondary));
            default:
                var o = s.Outcome!;
                var msg = o.Done
                    ? H(5, new Icon("check", 11, Hue.Mint.B(), 3), T(o.Message, 11, color: Hue.Mint))
                    : H(5, new Icon("warningFill", 11, Hue.Amber.B()), T(L($"没有执行：{o.Message}", $"Not executed: {o.Message}"), 11, color: Hue.Amber));
                Control? force = s.WasTerm && o.Done && job.Source == JobSource.Process
                    ? new HoldToConfirm(L("仍未退出？按住强制结束", "Still running? Hold to force kill"), Hue.Coral, 2, () => { s.Stage = CancelStageKind.Confirm; s.Force = true; st.RequestRebuild(); }, st)
                    : null;
                return Row(8, Fill(msg), force);
        }
    }

    Control ConfirmRow(HostConfig host, RemoteJob job, DateTime? sampledAt, JobDetailState s)
    {
        var cmd = s.Force ? $"kill -KILL {job.Id}" : job.Source == JobSource.Slurm ? $"{host.Kind.CancelCommand()} {job.Id}" : $"kill -TERM {job.Id}";
        var target = job.Array is { } a
            ? L($"整个数组「{job.Name}」（运行 {a.Running.Count} + 排队 {a.Pending} 个元素）", $"the whole array “{job.Name}” ({a.Running.Count} running + {a.Pending} pending)")
            : L($"「{job.Name}」", $"“{job.Name}”");
        var text = V(1,
            T(s.Force ? L($"确定要在 {host.DisplayName} 上强制结束{target}吗？", $"Force-kill {target} on {host.DisplayName}?")
                      : L($"确定要在 {host.DisplayName} 上取消{target}吗？", $"Cancel {target} on {host.DisplayName}?"), 11, FontWeight.SemiBold),
            T(L($"将执行：{cmd}　执行前会再次核对任务是否还是同一个", $"Will run: {cmd}  — the job is re-checked first"), 9.5, color: Hue.Tertiary, mono: true));
        var confirm = new Clickable(async () =>
        {
            s.Stage = CancelStageKind.Running;
            st.RequestRebuild();
            var r = await engine.Cancel(host, job, sampledAt, s.Force);
            s.Outcome = r;
            s.WasTerm = !s.Force;
            s.Stage = CancelStageKind.Result;
            st.RequestRebuild();
        })
        {
            CornerRadius = new CornerRadius(100),
            Padding = new Thickness(10, 4),
            Normal = Hue.Coral,
            Hover = Hue.Coral.WithAlpha(0.85),
            Child = T(s.Force ? L("确认强制结束", "Force Kill") : L("确认取消", "Cancel It"), 10.5, FontWeight.Bold, Colors.Black),
        };
        return Row(10, new Icon("warningFill", 13, Hue.Coral.B()), Fill(text),
            PillButton(L("不了", "Never mind"), Hue.Secondary, () => { s.Stage = CancelStageKind.Idle; st.RequestRebuild(); }), confirm);
    }

    // MARK: - 数组作业概览

    Control ArrayOverview(RemoteJob job, ArrayInfo a, Action<RemoteJob> open)
    {
        Control Stat(string label, int v, Color c) => V(1, T($"{v}", 17, FontWeight.SemiBold, c), T(label, 10, color: Hue.Tertiary));
        var stats = Row(18, Stat(L("总数", "Total"), a.Total, Hue.Text), Stat(L("成功", "Done"), a.Done, Hue.Mint),
            Stat(L("失败", "Failed"), a.Failed, a.Failed > 0 ? Hue.Coral : Hue.Tertiary),
            Stat(L("运行中", "Running"), a.Running.Count, Hue.Cyan), Stat(L("排队中", "Pending"), a.Pending, Hue.Amber), Spacer,
            T(a.Accurate ? L("已结束数量来自 sacct", "Finished counts from sacct") : L("已结束数量为 ServerIsland 运行期间观察到的", "Finished counts observed by ServerIsland"), 10, color: Hue.Tertiary));
        var list = V(4);
        if (a.Running.Count == 0) list.Children.Add(Centered(L("暂时没有正在运行的元素", "No running elements right now"), 20));
        foreach (var e in a.Running)
        {
            var el = e;
            list.Children.Add(new Clickable(() => open(el))
            {
                CornerRadius = new CornerRadius(9), Padding = new Thickness(10, 6), Normal = Hue.Card, Hover = Hue.W(0.09),
                Child = Row(10, T($"[{e.ArrayTask ?? "?"}]", 11, FontWeight.SemiBold, Hue.Cyan, mono: true).W(54), T($"#{e.Id}", 10, color: Hue.Tertiary, mono: true),
                    Fill(T(e.Detail, 10.5, color: Hue.Secondary)), T(e.Elapsed is { } x ? Format.Duration(x) : "", 10.5, color: Hue.Secondary),
                    new Icon("chevronRight", 9, Hue.Tertiary.B(), 3)),
            });
        }
        var g = new Grid { RowDefinitions = new RowDefinitions("Auto,10,Auto,10,Auto,10,*") };
        g.Children.Add(stats);
        var bar = new ArrayBar { Array = a, BarHeight = 7 };
        Grid.SetRow(bar, 2); g.Children.Add(bar);
        var cap = T(L("运行中的元素 · 点击查看日志", "Running elements · click for log"), 10.5, FontWeight.SemiBold, Hue.Secondary);
        Grid.SetRow(cap, 4); g.Children.Add(cap);
        var sc = Scroll(list, inset: true);
        Grid.SetRow(sc, 6); g.Children.Add(sc);
        return RoundedCard(g, 12, Hue.W(0.03), 12);
    }

    // MARK: - 历史记录

    public Control History(HostConfig host)
    {
        var s = st.StateFor(() => new HistoryState());
        if (!s.Started && !PreviewMode)
        {
            s.Started = true;
            _ = LoadHistory(host, s);
        }
        var source = s.Entries == null ? L("读取中…", "Loading…")
            : s.FromServer ? L("最近 24 小时来自 sacct，更早的是本机记录（保留 7 天）", "last 24 h from sacct, older from the local record (kept 7 days)")
            : L("本机记录（保留 7 天）", "local record (kept 7 days)");
        if (st.Workbench && s.Entries is { } records)
        {
            var items = records.Select(e => (Host: host, Entry: e)).ToList();
            return Rows("62,16,*", HistorySummaryBar(items),
                Scroll(WorkbenchHistoryTable(items, host.DisplayName + " · " + source, s.ExpandedErrors)));
        }
        Control? trailing = null;
        if (s.Entries is { } es)
        {
            int failed = es.Count(e => e.JobState is JobState.Failed or JobState.Timeout);
            int done = es.Count(e => e.JobState == JobState.Completed);
            trailing = H(8, H(3, new Icon("check", 10, Hue.Mint.B(), 3), T($"{done}", 11, FontWeight.SemiBold, Hue.Mint)),
                            H(3, new Icon("xmark", 10, (failed > 0 ? Hue.Coral : Hue.Tertiary).B(), 3), T($"{failed}", 11, FontWeight.SemiBold, failed > 0 ? Hue.Coral : Hue.Tertiary)),
                            engine.BillingActive(host) && es.Sum(e => engine.Costs.CostOf(host.Id, e.Id) ?? 0) is var total
                                ? T(Billing.Money(total, engine.Store.Settings.Currency), 11, FontWeight.SemiBold, total > 0 ? Hue.Amber : Hue.Tertiary)
                                    .Tip(L("列表里这些任务的估算费用合计", "Estimated total for the jobs listed"))
                                : null);
        }
        var list = V(4);
        if (s.Entries is { } entries)
        {
            if (entries.Count == 0) list.Children.Add(Centered(L("还没有结束的任务", "No finished jobs yet")));
            bool billing = engine.BillingActive(host);
            foreach (var e in entries)
                list.Children.Add(HistoryRow(host, e, billing ? engine.Costs.CostOf(host.Id, e.Id) : null, billing, engine.Store.Settings.Currency, s.ExpandedErrors, st.RequestRebuild));
        }
        else list.Children.Add(Loading());
        return Rows("Auto,10,*", PageHeader(L("历史记录", "History"), host.DisplayName + " · " + source, Back, trailing), Scroll(list));
    }

    async Task LoadHistory(HostConfig host, HistoryState s)
    {
        var r = await engine.FetchHistory(host);
        if (s.Disposed) return;
        s.Entries = r.Entries;
        s.FromServer = r.FromServer;
        st.RequestRebuild();
    }

    Control WorkbenchHistoryTable(List<(HostConfig Host, HistoryEntry Entry)> items, string source,
                                  HashSet<string> expanded, AllJobsState? selection = null)
    {
        var costs = items.Select(i => engine.BillingActive(i.Host) ? engine.Costs.CostOf(i.Host.Id, i.Entry.Id) : null).ToList();
        bool billing = costs.Any(c => c != null);
        var currency = engine.Store.Settings.Currency;
        TextBlock Right(string text, int width, Color color) =>
            new TextBlock { Text = text, FontFamily = Hue.Sans, FontSize = 12.5, Foreground = color.B(),
                Width = width, TextAlignment = TextAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis }.Tip(text);
        var rows = V(0,
            Row(10, T(L("历史记录", "History"), 15.5, FontWeight.SemiBold), T($"{items.Count}", 13, color: Hue.Secondary), Spacer,
                billing ? T(L("预估合计 ", "Est. total ") + Billing.Money(costs.Sum(c => c ?? 0), currency), 13, FontWeight.SemiBold, Hue.Amber) : null),
            T(source, 12, color: Hue.Secondary).Tip(source).Margin(0, 5, 0, 12),
            Row(12, Fill(T(L("任务", "Job"), 12, color: Hue.Secondary).Margin(selection == null ? 0 : 28, 0, 0, 0)),
                T(L("状态", "State"), 12, color: Hue.Secondary).W(94), Right(L("用时", "Runtime"), 82, Hue.Secondary),
                billing ? Right(L("预估费用", "Est. cost"), 86, Hue.Secondary) : null,
                Right(L("结束时间", "Ended"), 100, Hue.Secondary)).Margin(0, 8, 0, 8));
        if (items.Count == 0)
            rows.Children.Add(T(L("暂无匹配的历史记录", "No matching history"), 14, color: Hue.Secondary)
                .HA(HorizontalAlignment.Center).Margin(0, 44, 0, 44));
        for (int i = 0; i < items.Count; i++)
        {
            var (host, e) = items[i];
            var color = e.State == HistoryEntry.EndedUnknown ? Hue.Secondary : Hue.For(e.JobState);
            var meta = "#" + e.Id + (selection == null ? "" : " · " + host.DisplayName)
                + (e.ExitCode is { Length: > 0 } exit && exit != "0:0" ? " · exit " + exit : "");
            Control? check = null;
            if (selection != null)
            {
                var key = (host.Id, e.Id);
                bool selected = selection.Compare.Contains(key);
                check = new Clickable(() =>
                {
                    if (!selection.Compare.Remove(key))
                    {
                        if (selection.Compare.Count == 2) selection.Compare.RemoveAt(0);
                        selection.Compare.Add(key);
                    }
                    st.RequestRebuild();
                }) { Child = T(selected ? "☑" : "□", 16, color: selected ? Hue.Mint : Hue.Secondary), Width = 20 }
                    .Tip(L("选择两条记录对比", "Select two runs to compare"));
            }
            var title = Row(8, check, Fill(V(4, T(e.Name, 14, FontWeight.SemiBold).Middle().Tip(e.Name),
                T(meta, 11.5, color: Hue.Secondary).Tip(meta))));
            var state = Capsule(T(e.StateLabel, 12, FontWeight.Medium, color), color.WithAlpha(0.12), 8, 4);
            var row = V(5, Row(12, Fill(title),
                new Border { Width = 94, Child = state.HA(HorizontalAlignment.Left) },
                Right(e.Elapsed is double elapsed ? Format.Duration(elapsed) : "—", 82, Hue.Text),
                billing ? Right(costs[i] is double c ? Billing.Money(c, currency) : "—", 86, Hue.Text) : null,
                Right(e.EndedAt.ToString("MM/dd HH:mm"), 100, Hue.Secondary).Tip(e.EndedAt.ToString("g"))));
            int inset = selection == null ? 0 : 28;
            if (e.Note is string note) row.Children.Add(T(note, 12, color: Hue.Secondary).Tip(note).Margin(inset, 0, 0, 0));
            if (e.Result is string result) row.Children.Add(T(result, 12, color: Hue.Secondary).Tip(result).Margin(inset, 0, 0, 0));
            if (e.Dir is { Length: > 0 } dir)
                row.Children.Add(Row(7, new Icon("folder", 12, Hue.Secondary.B()),
                    Fill(T(dir, 11.5, color: Hue.Secondary, mono: true).Middle().Tip(dir)), CopyButton(dir, L("复制目录", "Copy directory")),
                    SmallIconButton("terminal", L("在终端中打开目录", "Open directory in Terminal"), () => Shell.OpenShellInTerminal(host, dir)))
                    .Margin(inset, 0, 0, 0));
            if (e.ErrorTail is { Length: > 0 } tail)
                row.Children.Add(ErrorTailBox(tail, expanded, $"{host.Id}|{e.Id}", st.RequestRebuild, 11.5, DebugContext.Format(host, e)).Margin(inset, 0, 0, 0));
            rows.Children.Add(new Border { Height = 1, Background = Hue.Hairline.B() });
            rows.Children.Add(row.Margin(0, 10, 0, 10));
        }
        return WorkbenchPanel(rows, 16, 16);
    }

    static Control HistoryRow(HostConfig host, HistoryEntry e, double? cost, bool billing, string currency, HashSet<string> expandedErrors, Action rebuild)
    {
        var state = e.JobState;
        bool unknown = e.State == HistoryEntry.EndedUnknown;
        var c = unknown ? Hue.Secondary : Hue.For(state);
        var icon = new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = c.WithAlpha(0.15).B(),
            Child = unknown ? T("?", 10, FontWeight.Bold, c).HA(HorizontalAlignment.Center)
                : new Icon(state is JobState.Failed or JobState.Timeout ? "xmark" : state == JobState.Cancelled ? "minus" : "check", 9.5, c.B(), 3)
            { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var left = new ShrinkRow(10, 1, icon, T(e.Name, 12, FontWeight.Medium), T(e.Id, 9.5, color: Hue.Tertiary, mono: true),
            e.Note != null ? T(e.Note, 9.5, color: Hue.Tertiary) : null);
        var right = H(10, T(e.StateLabel, 10.5, FontWeight.Medium, c));
        if (e.ExitCode is { Length: > 0 } x && x != "0:0") right.Children.Add(T($"exit {x}", 9.5, color: Hue.Tertiary, mono: true));
        var el = T(e.Elapsed is { } d ? Format.Duration(d) : "—", 10.5, color: Hue.Secondary).W(64);
        el.TextAlignment = TextAlignment.Right;
        var when = T(Format.Relative(e.EndedAt), 10.5, color: Hue.Tertiary).W(58).Tip(e.EndedAt.ToString("g"));
        when.TextAlignment = TextAlignment.Right;
        right.Children.Add(el);
        if (billing)
        {
            var ct = T(cost is { } v ? Billing.Money(v, currency) : "—", 10.5, FontWeight.Medium, cost == null ? Hue.Tertiary : Hue.Amber).W(62)
                .Tip(L("估算费用（按结束时的单价）", "Estimated cost (at the price when it ended)"));
            ct.TextAlignment = TextAlignment.Right;
            right.Children.Add(ct);
        }
        right.Children.Add(when);
        Control top = Row(6, Fill(left), right);
        var col = V(3, top);
        if (e.Result is string result) col.Children.Add(T(result, 10, color: Hue.Secondary).Tip(result).Margin(29, 0, 0, 0));
        if (e.Dir is { Length: > 0 } dir)
        {
            // 工作目录：复制，或在终端里 ssh 到这个目录
            var path = new TextBlock
            {
                Text = dir, FontSize = 9.5, FontFamily = Hue.Mono, Foreground = Hue.Tertiary.B(),
                TextTrimming = TextTrimming.PrefixCharacterEllipsis, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center,
            }.Tip(dir);
            var dirRow = Row(6, new Icon("folder", 9, Hue.Tertiary.B(), 1.8), Fill(path),
                CopyButton(dir, L("复制目录", "Copy directory")),
                SmallIconButton("terminal", L("在终端中打开（ssh 到这个目录）", "Open in Terminal (ssh to this directory)"), () => Shell.OpenShellInTerminal(host, dir)));
            dirRow.Margin = new Thickness(30, 0, 0, 0);
            col.Children.Add(dirRow);
        }
        if (e.ErrorTail is { Length: > 0 } tail)
        {
            var box = ErrorTailBox(tail, expandedErrors, e.Id, rebuild, aiContext: DebugContext.Format(host, e));
            box.Margin = new Thickness(30, 0, 0, 0);
            col.Children.Add(box);
        }
        return RoundedCard(col, 10, Hue.Card, 0).WithPadding(10, 6);
    }

    // MARK: - 选择要监听的进程

    public Control Picker(HostConfig host)
    {
        var s = st.StateFor(() => new PickerState());
        if (!s.Started && !PreviewMode) { s.Started = true; _ = LoadProcs(host, s); }
        var list = V(4);
        if (s.Procs is { } procs)
        {
            if (procs.Count == 0) list.Children.Add(Centered(L("没有找到属于你的进程", "No processes of yours found")));
            foreach (var p in procs) list.Children.Add(PickerRow(host, p));
        }
        else list.Children.Add(Loading());
        var header = PageHeader(L("监听进程", "Watch a Process"),
            host.DisplayName + L(" · 按 GPU 显存和 CPU 排序；监听的进程结束时一定会提醒", " · sorted by VRAM and CPU; watched processes always alert when they end"), Back,
            IconButton("refresh", L("重新读取", "Reload"), () => _ = LoadProcs(host, s)));
        var foot = T(L($"也可以在 设置 → {host.DisplayName} → 监听的进程 里手动输入 PID。", $"You can also enter a PID in Settings → {host.DisplayName} → Watched Processes."), 10, color: Hue.Tertiary);
        return Rows("Auto,10,*,10,Auto", header, Scroll(list), foot);
    }

    async Task LoadProcs(HostConfig host, PickerState s)
    {
        s.Procs = null;
        st.RequestRebuild();
        var r = await engine.TopProcesses(host) ?? [];
        if (s.Disposed) return;
        s.Procs = r;
        st.RequestRebuild();
    }

    Control PickerRow(HostConfig host, RemoteJob p)
    {
        bool on = engine.IsWatched(host.Id, p.Id);
        var icon = new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = (on ? Hue.Mint.WithAlpha(0.16) : Hue.W(0.05)).B(),
            Child = new Icon(on ? "eyeFill" : "eye", 11, (on ? Hue.Mint : Hue.Tertiary).B()) { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var tags = H(10);
        if (p.GpuMemoryMB is { } g) tags.Children.Add(T(L("显存 ", "VRAM ") + Format.Bytes(g * 1_048_576), 10, FontWeight.Medium, Hue.Cyan));
        if (p.CpuPercent is { } c) tags.Children.Add(T($"CPU {(int)c}%", 10, FontWeight.Medium, Hue.Secondary));
        if (p.MemoryBytes is { } m) tags.Children.Add(T(Format.Bytes(m), 10, FontWeight.Medium, Hue.Tertiary));
        var el = T(p.Elapsed is { } e ? Format.Duration(e) : "", 10.5, color: Hue.Tertiary).W(70);
        el.TextAlignment = TextAlignment.Right;
        tags.Children.Add(el);
        var left = new ShrinkRow(10, 1, icon, T(p.Name, 12, FontWeight.Medium), T($"pid {p.Id}", 9.5, color: Hue.Tertiary, mono: true));
        return new Clickable(() =>
        {
            if (on) engine.Unwatch(host.Id, p.Id); else engine.Watch(host.Id, p);
            st.RequestRebuild();
        })
        {
            CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 6),
            Normal = on ? Hue.Mint.WithAlpha(0.08) : Hue.Card, Hover = on ? Hue.Mint.WithAlpha(0.12) : Hue.W(0.09),
            Child = Row(6, Fill(left), tags),
        }.Tip(p.Detail);
    }

    // MARK: - 全部任务（跨服务器）

    /// 所有服务器的任务集中在一页：按服务器分组（顺序同设置），每组里关注的任务在前。
    /// 只用轮询已经拿到的快照，不额外连接服务器。筛选条件存在 st.Jobs 里，打开详情再返回时保留。
    public Control AllJobs(Action<HostConfig, RemoteJob> open)
    {
        var s = st.StateFor(() => new AllJobsState { ShowHistory = st.JobsInitialHistory });
        st.JobsInitialHistory = false;
        var f = st.Jobs;
        var hosts = engine.OrderedHosts;
        var groups = hosts
            .Where(h => f.Host == null || f.Host == h.Host.Id)
            .Select(h => (h.Host, h.Snap, Jobs: engine.DisplayJobs(h.Host.Id, h.Snap.Jobs)
                .Where(j => f.Matches(j, engine.IsStarred(h.Host.Id, j.Id), h.Host.DisplayName)).ToList()))
            .Where(g => g.Jobs.Count > 0).ToList();
        var qLower = f.Query.Trim().ToLowerInvariant();
        var historyItems = s.ShowHistory ? hosts
            .Where(h => f.Host == null || f.Host == h.Host.Id)
            .SelectMany(h => engine.History.Entries(h.Host.Id).Select(e => (h.Host, Entry: e)))
            .Where(x =>
            {
                if (s.HistoryOutcome == 1 && x.Entry.JobState != JobState.Completed) return false;
                if (s.HistoryOutcome == 2 && x.Entry.JobState is not (JobState.Failed or JobState.Timeout)) return false;
                if (qLower.Length == 0) return true;
                return x.Entry.Name.ToLowerInvariant().Contains(qLower) || x.Entry.Id.ToLowerInvariant().Contains(qLower)
                    || x.Host.DisplayName.ToLowerInvariant().Contains(qLower)
                    || (x.Entry.Dir?.ToLowerInvariant().Contains(qLower) ?? false)
                    || (x.Entry.Note?.ToLowerInvariant().Contains(qLower) ?? false)
                    || (x.Entry.ErrorTail?.ToLowerInvariant().Contains(qLower) ?? false);
            })
            .OrderByDescending(x => x.Entry.EndedAt)
            .ToList() : [];
        bool compact = f.Focus || f.Timeline;
        bool workbenchJobs = st.Workbench && !compact && !s.ShowHistory;
        bool workbenchHistory = st.Workbench && !compact && s.ShowHistory;
        bool workbenchFocus = st.Workbench && f.Focus;
        var focus = compact ? engine.FocusItems(f.Timeline).Where(item =>
            (f.Host == null || item.Host.Id == f.Host) &&
            $"{item.Host.DisplayName} {item.Job?.Id} {item.Job?.Name} {item.Job?.Workdir} {item.Text}".Contains(qLower, StringComparison.OrdinalIgnoreCase)).ToList() : [];
        var today = DateTime.Today;
        var selectedDay = f.SelectedDay >= today && f.SelectedDay < today.AddDays(f.Horizon) ? f.SelectedDay : null;
        var visible = !f.Timeline || f.Horizon == 0 ? focus : focus.Where(x =>
            x.Finish is DateTime end && end < today.AddDays(f.Horizon) && (selectedDay == null || end.Date == selectedDay)).ToList();
        int count = compact ? visible.Count : s.ShowHistory ? historyItems.Count : groups.Sum(g => g.Jobs.Count);
        int starredCount = engine.Store.Settings.StarredJobs.Count(x => hosts.Any(h => h.Host.Id == x.HostID));
        void Set(JobsFilter nf) { st.Jobs = nf; st.RequestRebuild(); }

        if (s.SearchBox == null)
        {
            s.SearchBox = new TextBox
            {
                Watermark = L("搜索名称 / 作业号 / 目录", "Search name / ID / folder"),
                Text = f.Query,
                Width = 170, FontSize = 11.5, FontFamily = Hue.Sans,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0),
                MinHeight = 0, VerticalAlignment = VerticalAlignment.Center, Foreground = Hue.Text.B(),
            };
            s.SearchBox.TextChanged += (_, _) => { if (s.SearchBox.Text != st.Jobs.Query) Set(st.Jobs with { Query = s.SearchBox.Text ?? "" }); };
            s.SearchClearButton = new Clickable(() => { s.SearchBox.Text = ""; }) { Child = new Icon("xmark", 9, Hue.Tertiary.B(), 2.8) }
                .Tip(L("清除搜索", "Clear search"));
            s.SearchCapsule = Capsule(H(6, new Icon("search", 10.5, Hue.Tertiary.B()), s.SearchBox, s.SearchClearButton), Hue.W(0.09), 10, 4);
        }
        if (st.Workbench)
        {
            s.SearchBox.Width = !st.WideWorkbench && workbenchHistory ? 100 : 170;
            s.SearchBox.Watermark = workbenchFocus ? L("搜索提醒", "Search alerts") : L("搜索任务", "Search jobs");
        }
        s.SearchBox.Foreground = Hue.Text.B();
        if (s.SearchClearButton != null) s.SearchClearButton.IsVisible = f.Query.Length > 0;
        if (s.SearchCapsule != null)
        {
            s.SearchCapsule.Background = Hue.W(0.09).B();
            if (s.SearchCapsule.Parent is Panel oldCap) oldCap.Children.Remove(s.SearchCapsule);
        }
        var search = s.SearchCapsule!;
        var subtitle = s.ShowHistory
            ? L($"{hosts.Count} 台服务器 · 近 7 天本机记录 {historyItems.Count} 条", $"{hosts.Count} servers · {historyItems.Count} local records (7d)")
            : L($"{hosts.Count} 台服务器 · 运行 {engine.TotalRunning} · 排队 {engine.TotalPending}", $"{hosts.Count} servers · {engine.TotalRunning} running · {engine.TotalPending} pending");
        Control header = workbenchJobs
            ? WorkbenchWindow.JobFilters(engine, hosts, f, next => { s.ScrollOffset = default; Set(next); }).Hgt(62)
            : workbenchHistory ? HistorySummaryBar(historyItems).Hgt(62)
            : workbenchFocus ? AttentionSummary(visible).Hgt(62)
            : PageHeader(L("全部任务", "All Jobs"), f.Timeline ? L("预计完成时间 · 本地时间", "Estimated finish · Local time") : subtitle, Back, search);

        Control Chip(string label, bool selected, Action action, string? icon = null, Color? tint = null)
        {
            var c = tint ?? Hue.Text;
            var fg = selected ? c : Hue.Tertiary;
            var bg = selected ? (tint == null ? Hue.W(0.14) : c.WithAlpha(0.18)) : Hue.W(0.04);
            return new Clickable(action)
            {
                CornerRadius = new CornerRadius(100), Padding = new Thickness(10, 3.5),
                Normal = bg, Hover = selected ? (tint == null ? Hue.W(0.18) : c.WithAlpha(0.24)) : Hue.W(0.09),
                Child = H(4, icon == null ? null : new Icon(icon, 10, fg.B(), 2.6), T(label, st.Workbench ? 12 : 10.5, FontWeight.SemiBold, fg)),
            };
        }
        Control ModePill(string title, bool sel, Action onClick) => new Clickable(onClick)
        {
            CornerRadius = new CornerRadius(100), Padding = new Thickness(8, 3),
            Normal = sel ? Hue.W(0.14) : Colors.Transparent, Hover = sel ? Hue.W(0.18) : Hue.W(0.08),
            Child = T(title, st.Workbench ? 12 : 10.5, sel ? FontWeight.SemiBold : FontWeight.Medium, sel ? Hue.Text : Hue.Tertiary),
        };
        var modeSwitch = new Border
        {
            CornerRadius = new CornerRadius(100), Background = Hue.W(0.05).B(), Padding = new Thickness(2),
            Child = H(2,
                ModePill(L("进行中", "Active"), !s.ShowHistory && !compact, () => { s.ShowHistory = false; Set(f with { Focus = false, Timeline = false }); }),
                ModePill(L("历史", "History"), s.ShowHistory && !compact, () => { s.ShowHistory = true; Set(f with { Focus = false, Timeline = false }); }),
                ModePill(L("时间线", "ETA"), f.Timeline, () => { s.ShowHistory = false; Set(f with { Focus = false, Timeline = true }); })),
        };
        var filters = H(6, modeSwitch, new Border { Width = 1, Height = 14, Background = Hue.W(0.1).B(), Margin = new Thickness(1, 0) });
        if (f.Timeline)
        {
            filters.Children.Add(Chip(f.CalendarView ? L("日历", "Calendar") : L("日程", "Agenda"), true,
                () => Set(f with { CalendarView = !f.CalendarView, SelectedDay = null, Horizon = f.Horizon == 0 ? 7 : f.Horizon }), tint: Hue.Cyan)
                .Tip(L("切换日历与日程", "Switch calendar / agenda")));
            foreach (int days in new[] { 7, 14, 28, 0 })
                filters.Children.Add(Chip(days == 0 ? L("全部", "All") : L($"{days}天", $"{days}d"), f.Horizon == days,
                    () => Set(f with { Horizon = days, SelectedDay = null, CalendarView = days > 0 && f.CalendarView })));
        }
        else if (compact) filters.Children.Add(T(L("需要关注", "Needs attention"), 10.5, color: Hue.Secondary));
        else if (s.ShowHistory)
        {
            (int Id, string Label, Color? Tint)[] opts = [(0, L("全部", "All"), null), (1, L("已完成", "Completed"), null), (2, L("失败 / 超时", "Failed"), Hue.Coral)];
            foreach (var o in opts)
            {
                var oid = o.Id;
                filters.Children.Add(Chip(o.Label, s.HistoryOutcome == oid, () => { s.HistoryOutcome = oid; st.RequestRebuild(); }, tint: o.Tint));
            }
        }
        else if (workbenchJobs)
        {
            filters.Children.Add(T(L($"{count} 条", $"{count} rows"), 12, color: Hue.Secondary));
        }
        else
        {
            foreach (var status in Enum.GetValues<JobsStatus>())
            {
                var label = status switch { JobsStatus.All => L("全部", "All"), JobsStatus.Running => L("运行中", "Running"), JobsStatus.Pending => L("排队中", "Pending"), _ => L("数组", "Arrays") };
                var ss = status;
                filters.Children.Add(Chip(label, f.Status == status, () => Set(st.Jobs with { Status = ss })));
            }
            filters.Children.Add(new Border { Width = 1, Height = 14, Background = Hue.W(0.1).B(), Margin = new Thickness(1, 0) });
            filters.Children.Add(Chip(L("关注", "Starred") + (starredCount > 0 ? $" {starredCount}" : ""), f.StarredOnly,
                () => Set(st.Jobs with { StarredOnly = !st.Jobs.StarredOnly }), f.StarredOnly ? "starFill" : "star", Hue.Amber)
                .Tip(L("只看关注的任务", "Show starred jobs only")));
        }
        var filterRow = Row(4, workbenchFocus ? T(L("当前提醒", "Current Alerts"), 15, FontWeight.SemiBold) : filters, Spacer, HostFilterMenu(hosts.Select(h => h.Host).ToList(), f.Host, id => Set(st.Jobs with { Host = id })),
            workbenchJobs || workbenchHistory || workbenchFocus ? search : T(L($"{count} 项", $"{count} items"), 10.5, color: Hue.Tertiary));
        Control filterBar = filterRow;
        if (workbenchJobs)
        {
            bool anyActive = f.Status != JobsStatus.All || f.StarredOnly || f.SolverOnly || f.OverrunOnly;
            var quickPills = H(6,
                Chip(L("全部", "All"), !anyActive,
                    () => Set(f with { Status = JobsStatus.All, StarredOnly = false, SolverOnly = false, OverrunOnly = false })),
                Chip(L("计算软件", "Solvers"), f.SolverOnly,
                    () => Set(f with { SolverOnly = !f.SolverOnly }), "cpu", Hue.Cyan)
                    .Tip(L("仅显示已识别进度的计算软件任务（VASP / GPUMD / NEP / LAMMPS 等）",
                           "Show only jobs with recognized solver progress (VASP / GPUMD / NEP / LAMMPS, etc.)")),
                Chip(L("即将超时", "Overrun"), f.OverrunOnly,
                    () => Set(f with { OverrunOnly = !f.OverrunOnly }), "warning", Hue.Amber)
                    .Tip(L("按当前速度预计无法在时限内完成的任务", "Jobs projected to exceed their time limit at the current rate")),
                Chip(L("已失败", "Failed"), false, () =>
                {
                    s.ShowHistory = true;
                    s.HistoryOutcome = 2;
                    st.RequestRebuild();
                }, "xmark", Hue.Coral)
                    .Tip(L("查看近 7 天失败或超时的任务", "Jump to failed or timed-out jobs in the last 7 days")),
                anyActive ? Chip(L("清除筛选", "Reset"), true,
                    () => Set(f with { Status = JobsStatus.All, StarredOnly = false, SolverOnly = false, OverrunOnly = false }), "xmark") : null);
            filterBar = V(8, filterRow, quickPills);
        }

        var list = new StackPanel { Spacing = st.Workbench ? 14 : s.ShowHistory ? 4 : IslandLayout.JobGap, Margin = new Thickness(st.Workbench ? 0 : 6, 0) };
        if (workbenchFocus)
            AttentionRows(list, visible, f, open, Set);
        else if (compact)
        {
            if (f.Timeline && f.CalendarView)
            {
                var totals = focus.Where(x => x.Finish != null).GroupBy(x => x.Finish!.Value.Date).ToDictionary(g => g.Key, g => g.Count());
                var cells = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,*,*,*,*,*"), ColumnSpacing = 4, RowSpacing = 4 };
                for (int row = 0; row <= f.Horizon / 7; row++) cells.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                for (int d = 0; d < f.Horizon; d++)
                {
                    var date = today.AddDays(d);
                    if (d < 7)
                    {
                        var title = T(d == 0 ? L("今天", "Today") : date.ToString("ddd", System.Globalization.CultureInfo.GetCultureInfo(L("zh-CN", "en-US"))), 10, color: d == 0 ? Hue.Mint : Hue.Secondary).HA(HorizontalAlignment.Center);
                        Grid.SetColumn(title, d);
                        cells.Children.Add(title);
                    }
                    int qty = totals.GetValueOrDefault(date);
                    bool active = selectedDay == date;
                    var cell = new Clickable(() => Set(f with { SelectedDay = active ? null : date })) {
                        Normal = active ? Hue.Mint.WithAlpha(0.22) : Hue.Card, Hover = Hue.W(0.14), CornerRadius = new CornerRadius(7),
                        Height = f.Horizon == 7 ? 38 : 25,
                        Child = H(4, T(date.ToString("MM/dd"), 10.5, FontWeight.SemiBold, qty > 0 ? Hue.Text : Hue.Tertiary),
                            qty > 0 ? Capsule(T(qty.ToString(), 10, color: Hue.Mint), Hue.Mint.WithAlpha(0.15), 4, 0) : null)
                            .HA(HorizontalAlignment.Center).VA(VerticalAlignment.Center)
                    };
                    Grid.SetRow(cell, 1 + d / 7);
                    Grid.SetColumn(cell, d % 7);
                    cells.Children.Add(cell);
                }
                list.Children.Add(cells);
            }
            if (visible.Count == 0) list.Children.Add(T(!f.Timeline ? L("暂无需要关注的项目", "Nothing needs attention") :
                focus.Count == 0 ? L("暂无可靠的完成时间", "No reliable estimates") :
                L("所选日期没有预计完成的任务", "No jobs due on these dates"), 12, color: Hue.Secondary));
            foreach (var item in visible)
                list.Children.Add(new Clickable(() => {
                    if (item.Job != null) open(item.Host, item.Job);
                    else Set(f with { Host = item.Host.Id, Focus = false });
                }) {
                    Normal = Hue.Card, Hover = Hue.W(0.1), CornerRadius = new CornerRadius(10), Padding = new Thickness(10),
                    Child = Row(9, item.Finish is DateTime end ? T(end.ToString("MM/dd HH:mm"), 11, color: Hue.Mint) : null,
                        Fill(T(item.Job?.Name ?? L("磁盘", "Disk"), 11)), T(item.Host.DisplayName, 11, color: Hue.Secondary),
                        item.Finish is DateTime due ? T(L("还需 ", "In ") + Format.ShortDuration(Math.Max(0, (due - DateTime.Now).TotalSeconds)), 11, color: Hue.Secondary) : T(item.Text, 11, color: Hue.Amber), new Icon("chevronRight", 9, Hue.Tertiary.B()))
                });
            if (f.Timeline && selectedDay == null && focus.Count > visible.Count)
                list.Children.Add(Chip(L($"还有 {focus.Count - visible.Count} 项更晚结束 · 查看全部", $"{focus.Count - visible.Count} later · Show all"), true,
                    () => Set(f with { CalendarView = false, Horizon = 0, SelectedDay = null }), tint: Hue.Cyan));
        }
        else if (s.ShowHistory)
        {
            var chosen = historyItems.Where(x => s.Compare.Contains((x.Host.Id, x.Entry.Id))).ToList();
            if (chosen.Count == 2)
            {
                Control Side((HostConfig Host, HistoryEntry Entry) item)
                {
                    var e = item.Entry;
                    var cost = engine.BillingActive(item.Host) && engine.Costs.CostOf(item.Host.Id, e.Id) is double v
                        ? " · " + Billing.Money(v, engine.Store.Settings.Currency) : "";
                    var summary = T(e.Result ?? e.StateLabel, 10.5, color: Hue.Secondary);
                    summary.TextWrapping = TextWrapping.Wrap;
                    return V(4, T(e.Name, 11, color: Hue.Mint),
                        e.Speed == null ? null : T(L("末次速度 ", "Last speed ") + e.Speed, 11),
                        e.Gpus == null ? null : T($"GPU × {e.Gpus}", 11), T(item.Host.DisplayName + " · " +
                        (e.Elapsed is double t ? Format.Duration(t) : "—") + cost, 11), summary);
                }
                list.Children.Add(RoundedCard(Row(12, Fill(Side(chosen[0])), Fill(Side(chosen[1]))), 10, Hue.Card, 10));
            }
            if (workbenchHistory)
                list.Children.Add(WorkbenchHistoryTable(historyItems, L("近 7 天 · 本机记录", "Last 7 days · Local records"), s.ExpandedErrors, s));
            else if (historyItems.Count == 0)
                list.Children.Add(V(8, new PetView(PetMood.Idle, 26).HA(HorizontalAlignment.Center),
                    T(L("近 7 天还没有匹配的历史记录", "No matching 7-day history"), 12, FontWeight.SemiBold, Hue.Secondary).HA(HorizontalAlignment.Center)).Margin(0, 50, 0, 0));
            else foreach (var (host, e) in historyItems)
                list.Children.Add(Row(5, new Clickable(() => {
                    if (!s.Compare.Remove((host.Id, e.Id))) {
                        if (s.Compare.Count == 2) s.Compare.RemoveAt(0);
                        s.Compare.Add((host.Id, e.Id));
                    }
                    st.RequestRebuild();
                }) { Child = T(s.Compare.Contains((host.Id, e.Id)) ? "☑" : "□", 14, color: Hue.Mint) }
                    .Tip(L("选择两条记录对比", "Select two runs to compare")), Fill(AllJobsHistoryRow(host, e, engine.BillingActive(host) ? engine.Costs.CostOf(host.Id, e.Id) : null, engine.Store.Settings.Currency, s.ExpandedErrors, st.RequestRebuild))));
        }
        else
        {
            if (groups.Count == 0) list.Children.Add(JobsEmpty(f, () => { if (s.SearchBox != null) s.SearchBox.Text = ""; Set(new JobsFilter()); }));
            foreach (var (host, snap, jobs) in groups)
            {
                var target = workbenchJobs ? V(1) : list;
                int running = workbenchJobs ? jobs.Sum(j => j.RunningUnits) : snap.RunningCount;
                int pending = workbenchJobs ? jobs.Sum(j => j.PendingUnits) : snap.PendingCount;
                target.Children.Add(Row(7,
                    StatusDot(host.Paused ? Hue.Tertiary : Hue.For(snap.Health), 5.5),
                    T(host.DisplayName, workbenchJobs ? 15 : 11, FontWeight.SemiBold, workbenchJobs ? Hue.Text : Hue.Secondary).Middle(),
                    KindBadge(host.Kind),
                    running + pending > 0 ? JobCountChips(running, pending, host.Paused || snap.Health.IsProblem) : null,
                    Spacer,
                    snap.LastUpdate is { } lu ? LiveT(() => Format.Relative(lu), 10, color: Hue.Tertiary) : null).Hgt(20).Margin(0, 2, 0, 0));
                if (workbenchJobs) target.Children.Add(HostCardView.WorkbenchHeader().Margin(0, 6, 0, 0));
                foreach (var j in jobs)
                {
                    var job = j;
                    var h = host;
                    if (workbenchJobs) target.Children.Add(new Border { Height = 1, Background = Hue.Hairline.B() });
                    target.Children.Add(HostCardView.JobRowButton(job, host.Kind, host.Paused || snap.Health.IsProblem ? null : snap.LastUpdate, () => open(h, job), st,
                            engine.IsStarred(host.Id, job.Id), () => engine.ToggleStar(h.Id, job))
                        .Hgt(workbenchJobs ? 49 : IslandLayout.JobRow).Op(host.Paused ? 0.45 : 1));
                }
                if (workbenchJobs) list.Children.Add(WorkbenchPanel(target, 16, 16));
            }
        }
        var scroll = Scroll(list);
        var restore = s.ScrollOffset;
        scroll.ScrollChanged += (_, _) => s.ScrollOffset = scroll.Offset;
        Dispatcher.UIThread.Post(() => scroll.Offset = restore, DispatcherPriority.Loaded);
        if (!st.Workbench && !compact && s.ShowHistory && historyItems.Count > 0)
            return Rows("Auto,10,Auto,8,Auto,10,*", header, filterBar, HistorySummaryBar(historyItems), scroll);
        return Rows("Auto,10,Auto,10,*", header, filterBar, scroll);
    }

    static Grid AttentionSummary(List<MonitorEngine.FocusItem> items)
    {
        int jobs = items.Count(i => i.Job != null);
        return Row(12,
            WorkbenchWindow.Metric("warning", L("需要关注", "Alerts"), items.Count, Hue.Amber),
            WorkbenchWindow.Metric("list", L("任务提醒", "Job Alerts"), jobs, Hue.Coral),
            WorkbenchWindow.Metric("drive", L("磁盘提醒", "Disk Alerts"), items.Count - jobs, Hue.Violet),
            WorkbenchWindow.Metric("server", L("涉及服务器", "Servers"), items.Select(i => i.Host.Id).Distinct().Count(), Hue.Blue));
    }

    void AttentionRows(StackPanel list, List<MonitorEngine.FocusItem> items, JobsFilter filter,
                       Action<HostConfig, RemoteJob> open, Action<JobsFilter> set)
    {
        if (items.Count == 0)
        {
            bool filtered = filter.Host != null || filter.Query.Length > 0;
            var empty = V(10, new PetView(PetMood.Idle, 38).HA(HorizontalAlignment.Center),
                T(filtered ? L("没有匹配的提醒", "No matching alerts") : L("暂无需要关注的项目", "Nothing needs attention"),
                    15, FontWeight.SemiBold).HA(HorizontalAlignment.Center),
                filtered ? PillButton(L("清除筛选", "Clear Filters"), Hue.Cyan, () => {
                    var state = st.StateFor(() => new AllJobsState());
                    if (state.SearchBox != null) state.SearchBox.Text = "";
                    set(filter with { Query = "", Host = null });
                }).HA(HorizontalAlignment.Center) :
                T(L("任务长时间无输出、预计超时或磁盘使用率过高时，提醒会显示在这里。",
                    "Alerts appear here for stalled jobs, likely time overruns and high disk usage."), 12.5, color: Hue.Secondary)
                    .HA(HorizontalAlignment.Center));
            list.Children.Add(WorkbenchPanel(empty, 16, 52));
        }
        foreach (bool disk in new[] { false, true })
        {
            var rows = items.Where(i => (i.Job == null) == disk).ToList();
            if (rows.Count == 0) continue;
            var panel = V(0, Row(8,
                T(disk ? L("磁盘使用率", "Disk Usage") : L("任务进度与时限", "Job Progress and Time Limits"), 15, FontWeight.SemiBold),
                T($"{rows.Count}", 13, color: Hue.Secondary), Spacer, disk ? T(L("提醒阈值 ", "Alert threshold ") +
                    Format.Percent(engine.Store.Settings.DiskWarnThreshold), 12, color: Hue.Secondary) : null).Margin(0, 0, 0, 12));
            foreach (var item in rows)
            {
                var tint = disk ? Hue.Violet : Hue.Amber;
                var title = item.Job?.Name ?? item.Host.DisplayName;
                var detail = item.Job != null ? item.Host.DisplayName + " · #" + item.Job.Id :
                    engine.Snapshots[item.Host.Id].LastUpdate is DateTime date ? L("更新于 ", "Updated ") + Format.Relative(date) : "";
                panel.Children.Add(new Border { Height = 1, Background = Hue.Hairline.B() });
                panel.Children.Add(new Clickable(() => {
                    if (item.Job != null) open(item.Host, item.Job);
                    else st.OpenWorkbenchHost?.Invoke(item.Host.Id);
                }) {
                    Normal = Colors.Transparent, Hover = Hue.SurfaceHover, CornerRadius = new CornerRadius(8), Height = 64,
                    Child = Row(12, RoundedCard(new Icon(disk ? "drive" : "warning", 16, tint.B()), 16, tint.WithAlpha(0.12), 8).Hgt(32),
                        Fill(V(5, T(title, 14, FontWeight.SemiBold).Middle().Tip(title), T(detail, 12, color: Hue.Secondary).Middle())
                            .VA(VerticalAlignment.Center)),
                        Capsule(T(item.Text, 13, FontWeight.SemiBold, Hue.Amber).Middle().Tip(item.Text), Hue.Amber.WithAlpha(0.1), 10, 5),
                        new Icon("chevronRight", 11, Hue.Tertiary.B()))
                });
            }
            list.Children.Add(WorkbenchPanel(panel, 16, 16));
        }
    }

    Control HistorySummaryBar(List<(HostConfig Host, HistoryEntry Entry)> items)
    {
        int doneCount = items.Count(x => x.Entry.JobState == JobState.Completed);
        int failedCount = items.Count(x => x.Entry.JobState is JobState.Failed or JobState.Timeout);
        int known = doneCount + failedCount;
        int? passRate = known > 0 ? (int)Math.Round((double)doneCount / known * 100) : null;
        double totalElapsed = items.Sum(x => x.Entry.Elapsed ?? 0);
        if (st.Workbench)
            return Row(12,
                WorkbenchWindow.Metric("check", L("已完成", "Completed"), doneCount, Hue.Mint),
                WorkbenchWindow.Metric("xmark", L("失败 / 超时", "Failed / Timeout"), failedCount, Hue.Coral),
                WorkbenchWindow.Metric("chart", L("成功率", "Success Rate"), passRate is int pass ? $"{pass}%" : "—", Hue.Blue),
                WorkbenchWindow.Metric("timer", L("累计用时", "Total Runtime"), items.Any(i => i.Entry.Elapsed != null) ? Format.Duration(totalElapsed) : "—", Hue.Violet));
        double totalCost = 0;
        bool hasCost = false;
        foreach (var (host, e) in items)
        {
            if (engine.BillingActive(host) && engine.Costs.CostOf(host.Id, e.Id) is { } c)
            {
                totalCost += c;
                hasCost = true;
            }
        }
        return RoundedCard(Row(10,
            H(4, new Icon("check", 8.5, Hue.Mint.B(), 2.8), T($"{doneCount}", 10.5, FontWeight.Medium, Hue.Mint)),
            H(4, new Icon("xmark", 8.5, (failedCount > 0 ? Hue.Coral : Hue.Tertiary).B(), 2.8), T($"{failedCount}", 10.5, FontWeight.Medium, failedCount > 0 ? Hue.Coral : Hue.Tertiary)),
            passRate is { } pr ? T(L($"通过率 {pr}%", $"Pass {pr}%"), 10.5, FontWeight.Medium, Hue.Cyan) : null,
            Spacer,
            totalElapsed > 0 ? H(3.5, new Icon("timer", 8.5, Hue.Secondary.B(), 2), T(Format.Duration(totalElapsed), 10.5, FontWeight.Medium, Hue.Secondary)) : null,
            hasCost ? T(Billing.Money(totalCost, engine.Store.Settings.Currency), 10.5, FontWeight.SemiBold, Hue.Amber) : null),
            9, Hue.Card, 0).WithPadding(10, 5).Margin(6, 0, 6, 0);
    }

    static Control AllJobsHistoryRow(HostConfig host, HistoryEntry e, double? cost, string currency, HashSet<string> expandedErrors, Action rebuild)
    {
        var state = e.JobState;
        bool unknown = e.State == HistoryEntry.EndedUnknown;
        var c = unknown ? Hue.Secondary : Hue.For(state);
        var icon = new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = c.WithAlpha(0.15).B(),
            Child = unknown ? T("?", 10, FontWeight.Bold, c).HA(HorizontalAlignment.Center)
                : new Icon(state is JobState.Failed or JobState.Timeout ? "xmark" : state == JobState.Cancelled ? "minus" : "check", 9.5, c.B(), 3)
            { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        };
        var hostBadge = Capsule(T(host.DisplayName, 9.5, FontWeight.SemiBold, Hue.Cyan), Hue.Cyan.WithAlpha(0.14), 5.5, 1);
        var left = new ShrinkRow(8, 1, icon, T(e.Name, 12, FontWeight.Medium), T(e.Id, 9.5, color: Hue.Tertiary, mono: true), hostBadge);
        var right = H(8, T(e.StateLabel, 10.5, FontWeight.Medium, c));
        var el = T(e.Elapsed is { } d ? Format.Duration(d) : "—", 10.5, color: Hue.Secondary).W(60);
        el.TextAlignment = TextAlignment.Right;
        right.Children.Add(el);
        if (cost is { } v)
        {
            var ct = T(Billing.Money(v, currency), 10.5, FontWeight.Medium, Hue.Amber).W(54);
            ct.TextAlignment = TextAlignment.Right;
            right.Children.Add(ct);
        }
        var when = T(Format.Relative(e.EndedAt), 10.5, color: Hue.Tertiary).W(56).Tip(e.EndedAt.ToString("g"));
        when.TextAlignment = TextAlignment.Right;
        right.Children.Add(when);
        Control top = Row(6, Fill(left), right);
        var col = V(3, top);
        if (e.Result is string result) col.Children.Add(T(result, 10, color: Hue.Secondary).Tip(result).Margin(29, 0, 0, 0));
        if (e.Dir is { Length: > 0 } dir)
        {
            var path = new TextBlock
            {
                Text = dir, FontSize = 9.5, FontFamily = Hue.Mono, Foreground = Hue.Tertiary.B(),
                TextTrimming = TextTrimming.PrefixCharacterEllipsis, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center,
            }.Tip(dir);
            var dirRow = Row(6, new Icon("folder", 9, Hue.Tertiary.B(), 1.8), Fill(path),
                CopyButton(dir, L("复制目录", "Copy directory")),
                SmallIconButton("terminal", L("在终端中打开（ssh 到这个目录）", "Open in Terminal (ssh to this directory)"), () => Shell.OpenShellInTerminal(host, dir)));
            dirRow.Margin = new Thickness(28, 0, 0, 0);
            col.Children.Add(dirRow);
        }
        if (e.ErrorTail is { Length: > 0 } tail)
        {
            var box = ErrorTailBox(tail, expandedErrors, $"{host.Id}|{e.Id}", rebuild, aiContext: DebugContext.Format(host, e));
            box.Margin = new Thickness(28, 0, 0, 0);
            col.Children.Add(box);
        }
        return RoundedCard(col, 10, Hue.Card, 0).WithPadding(10, 6);
    }

    static Border ErrorTailBox(string tail, HashSet<string> expandedErrors, string key, Action rebuild, double size = 9.5, string? aiContext = null)
    {
        bool expanded = expandedErrors.Contains(key);
        int lineCount = tail.Split('\n').Length;
        bool collapsible = lineCount > 2 || tail.Length > 85;
        var text = new TextBlock
        {
            Text = tail, FontSize = size, FontFamily = Hue.Mono, Foreground = Hue.Text.WithAlpha(0.86).B(),
            TextWrapping = TextWrapping.Wrap, MaxLines = expanded ? 12 : 2,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var actions = H(4);
        if (collapsible)
        {
            actions.Children.Add(new Clickable(() =>
            {
                if (!expandedErrors.Remove(key)) expandedErrors.Add(key);
                rebuild();
            })
            {
                Child = new Icon(expanded ? "chevronUp" : "chevronDown", 8.5, Hue.Coral.WithAlpha(0.85).B(), 2.8),
                Normal = Colors.Transparent, Hover = Hue.W(0.08), CornerRadius = new CornerRadius(4), Padding = new Thickness(3),
            }.Tip(expanded ? L("收起错误详情", "Collapse error tail") : L("展开完整片段", "Expand error tail")));
        }
        if (aiContext != null)
            actions.Children.Add(CopyButton(aiContext,
                L("复制排障上下文（任务信息与错误片段），可直接粘贴给 AI 排查",
                  "Copy diagnostics (job info and error tail) to paste into an AI assistant"),
                L("给 AI", "For AI"), "sparkles"));
        actions.Children.Add(CopyButton(tail, L("复制错误片段", "Copy error tail")));
        return new Border
        {
            Child = Row(6, Fill(text), actions),
            Background = Hue.Coral.WithAlpha(0.075).B(),
            BorderBrush = Hue.Coral.WithAlpha(0.20).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 5),
        };
    }

    Control JobsEmpty(JobsFilter f, Action clear)
    {
        var col = V(8, new PetView(PetMood.Idle, 26).HA(HorizontalAlignment.Center));
        if (f.StarredOnly && f.Query.Length == 0 && f.Status == JobsStatus.All)
        {
            col.Children.Add(T(L("还没有关注的任务", "No starred jobs yet"), 12, FontWeight.SemiBold, Hue.Secondary).HA(HorizontalAlignment.Center));
            col.Children.Add(T(L("鼠标移到任务行上，点名称旁边的 ☆ 就能关注", "Hover over a job and click the ☆ next to its name"), 10.5, color: Hue.Tertiary)
                .HA(HorizontalAlignment.Center));
        }
        else
        {
            col.Children.Add(T(L("没有匹配的任务", "No matching jobs"), 12, FontWeight.SemiBold, Hue.Secondary).HA(HorizontalAlignment.Center));
            if (f != new JobsFilter())
                col.Children.Add(new Clickable(clear)
                {
                    CornerRadius = new CornerRadius(100), Padding = new Thickness(10, 3.5), HorizontalAlignment = HorizontalAlignment.Center,
                    Normal = Hue.Cyan.WithAlpha(0.16), Hover = Hue.Cyan.WithAlpha(0.24),
                    Child = T(L("清除筛选", "Clear Filters"), 10.5, FontWeight.SemiBold, Hue.Cyan),
                });
        }
        return col.Margin(0, 50, 0, 0);
    }

    /// 全部任务页右上的服务器筛选菜单。
    Control HostFilterMenu(List<HostConfig> hosts, Guid? selected, Action<Guid?> pick)
    {
        var name = hosts.FirstOrDefault(h => h.Id == selected)?.DisplayName ?? L("全部服务器", "All Servers");
        var c = selected == null ? Hue.Tertiary : Hue.Cyan;
        var text = T(name, 10.5, FontWeight.SemiBold, c).Middle();
        text.MaxWidth = 120;
        Clickable? b = null;
        b = new Clickable(() =>
        {
            var entries = new List<Menus.Entry> { new(L("全部服务器", "All Servers"), () => pick(null), selected == null), Menus.Sep };
            entries.AddRange(hosts.Select(h => new Menus.Entry(h.DisplayName, () => pick(h.Id), selected == h.Id)));
            Menus.Show(b!, entries, st);
        })
        {
            Height = 21, Padding = new Thickness(9, 0), CornerRadius = new CornerRadius(100),
            Normal = selected == null ? Hue.W(0.04) : Hue.Cyan.WithAlpha(0.16),
            Hover = selected == null ? Hue.W(0.09) : Hue.Cyan.WithAlpha(0.24),
            Child = H(4, new Icon("server", 10, c.B(), 2.5), text, new Icon("chevronDown", 8, c.B(), 3)),
            VerticalAlignment = VerticalAlignment.Center,
        };
        return b.Tip(L("按服务器筛选", "Filter by server"));
    }

    // MARK: - Slurm 分区空闲资源

    public Control PartitionsPage(HostConfig host)
    {
        var s = st.StateFor(() => new PartitionsState());
        if (!s.Started && !PreviewMode) { s.Started = true; _ = LoadPartitions(host, s, false); }
        // 整个集群的加速卡名字（GPU / DCU / DCU/GPU）
        var gpuLabel = PartitionStat.Label((s.Stats ?? []).SelectMany(p => p.GpuKinds));
        bool hasGpu = (s.Stats ?? []).Any(p => p.GpuTotal > 0);
        var sortKey = (s.SortByCpu || !hasGpu) ? "CPU" : gpuLabel;
        var subtitle = s.Loading && s.Stats == null ? L("查询中…", "Querying…")
            : s.Stats == null ? L("按需查询，不参与轮询", "On demand, not polled")
            : L($"查询于 {Format.Relative(s.At)} · 按空闲 {sortKey} 排序", $"queried {Format.Relative(s.At)} · sorted by idle {sortKey}");
        var trailing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (s.Stats != null)
        {
            if (hasGpu)
            {
                Control SortPill(string title, bool sel, Action onClick) => new Clickable(onClick)
                {
                    Padding = new Thickness(7, 2.5), CornerRadius = new CornerRadius(100),
                    Normal = sel ? Hue.W(0.11) : Colors.Transparent, Hover = Hue.W(0.14),
                    Child = T(title, 10, sel ? FontWeight.SemiBold : FontWeight.Medium, sel ? Hue.Text : Hue.Secondary),
                };
                trailing.Children.Add(new Border
                {
                    Padding = new Thickness(2), CornerRadius = new CornerRadius(100),
                    Background = Hue.W(0.05).B(), BorderBrush = Hue.Hairline.B(), BorderThickness = new Thickness(0.75),
                    Child = H(2,
                        SortPill(gpuLabel, !s.SortByCpu, () => { s.SortByCpu = false; st.RequestRebuild(); }),
                        SortPill("CPU", s.SortByCpu, () => { s.SortByCpu = true; st.RequestRebuild(); })),
                }.Tip(L($"切换排序依据：按空闲 {gpuLabel} 或空闲 CPU", $"Sort by idle {gpuLabel}s or idle CPUs")));
            }
            trailing.Children.Add(new Clickable(() => { s.FreeOnly = !s.FreeOnly; st.RequestRebuild(); })
            {
                Padding = new Thickness(8, 3.5), CornerRadius = new CornerRadius(100),
                Normal = s.FreeOnly ? Hue.Mint.WithAlpha(0.18) : Hue.W(0.05),
                Hover = s.FreeOnly ? Hue.Mint.WithAlpha(0.26) : Hue.W(0.10),
                BorderBrush = (s.FreeOnly ? Hue.Mint.WithAlpha(0.45) : Hue.Hairline).B(),
                BorderThickness = new Thickness(0.75),
                Child = T(L("仅看有空闲", "Free Only"), 10, s.FreeOnly ? FontWeight.SemiBold : FontWeight.Medium, s.FreeOnly ? Hue.Mint : Hue.Secondary),
            }.Tip(L("只显示当前可用且有空闲资源的分区", "Show only available partitions with idle resources")));
        }
        trailing.Children.Add(IconButton("refresh", L("重新查询（sinfo）", "Query again (sinfo)"), () => _ = LoadPartitions(host, s, true), spinning: s.Loading));
        var header = PageHeader(L("分区空闲资源", "Free Partition Resources"), host.DisplayName + " · " + subtitle, Back, trailing);
        Control totals = new Control();
        if (s.Stats is { } stats)
        {
            Control Total(string label, int idle, int all, Color c) => H(5, T(label, 10.5, color: Hue.Tertiary),
                T($"{idle}", 14, FontWeight.SemiBold, idle > 0 ? c : Hue.Tertiary), T($"/ {all}", 10.5, color: Hue.Tertiary));
            totals = Row(16, Total(L($"空闲 {gpuLabel}", $"Idle {gpuLabel}"), stats.Sum(p => p.GpuIdle), stats.Sum(p => p.GpuTotal), Hue.Cyan),
                Total(L("空闲 CPU", "Idle CPU"), stats.Sum(p => p.CpuIdle), stats.Sum(p => p.CpuTotal), Hue.Mint), Spacer,
                T(L("同一节点可能属于多个分区，合计会重复计算", "Nodes in several partitions are counted more than once"), 9.5, color: Hue.Tertiary));
        }
        var list = V(5);
        if (s.Error is { } err) list.Children.Add(H(6, new Icon("warningFill", 11, Hue.Amber.B()), T(err, 11, color: Hue.Amber)).HA(HorizontalAlignment.Center).Margin(0, 30, 0, 0));
        else if (s.Stats is { } st2)
        {
            var filtered = s.FreeOnly ? st2.Where(p => p.Available && (p.GpuIdle > 0 || p.CpuIdle > 0)) : st2;
            var ordered = s.SortByCpu
                ? filtered.OrderByDescending(p => p.CpuIdle).ThenByDescending(p => p.GpuIdle).ThenBy(p => p.Name, StringComparer.Ordinal).ToList()
                : filtered.OrderByDescending(p => p.GpuIdle).ThenByDescending(p => p.CpuIdle).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
            if (ordered.Count == 0)
            {
                var empty = V(8, T(s.FreeOnly ? L("当前没有空闲分区", "No partitions with free resources") : L("没有分区数据", "No partitions"), 11.5, color: Hue.Secondary).HA(HorizontalAlignment.Center));
                if (s.FreeOnly)
                    empty.Children.Add(new Clickable(() => { s.FreeOnly = false; st.RequestRebuild(); })
                    {
                        Padding = new Thickness(10, 3.5), CornerRadius = new CornerRadius(100),
                        Normal = Hue.Cyan.WithAlpha(0.15), Hover = Hue.Cyan.WithAlpha(0.24),
                        Child = T(L("显示全部分区", "Show All Partitions"), 10.5, FontWeight.SemiBold, Hue.Cyan),
                        HorizontalAlignment = HorizontalAlignment.Center,
                    });
                list.Children.Add(empty.Margin(0, 36, 0, 0));
            }
            else foreach (var p in ordered) list.Children.Add(PartitionRow(p));
        }
        else list.Children.Add(Loading());
        return Rows("Auto,10,Auto,10,*", header, totals, Scroll(list));
    }

    async Task LoadPartitions(HostConfig host, PartitionsState s, bool force)
    {
        s.Loading = true;
        st.RequestRebuild();
        var r = await engine.FetchPartitions(host, force);
        if (s.Disposed) return;
        s.Stats = r.Stats; s.At = r.At; s.Error = r.Error; s.Loading = false;
        st.RequestRebuild();
    }

    static Control PartitionRow(PartitionStat p)
    {
        var top = H(6, T(p.Name, 12.5, FontWeight.SemiBold, p.Available ? Hue.Text : Hue.Tertiary));
        if (p.IsDefault) top.Children.Add(Capsule(T(L("默认", "default"), 8.5, FontWeight.Bold, Hue.Violet), Hue.Violet.WithAlpha(0.15), 5, 1.5));
        if (!p.Available) top.Children.Add(Capsule(T(L("已关闭", "down"), 8.5, FontWeight.Bold, Hue.Coral), Hue.Coral.WithAlpha(0.15), 5, 1.5));
        if (p.GpuModels.Count > 0) top.Children.Add(T(string.Join(", ", p.GpuModels), 9.5, color: Hue.Tertiary, mono: true));
        var nodes = L($"节点 空闲 {p.IdleNodes} · 部分 {p.MixNodes} · 满 {p.AllocNodes}", $"nodes idle {p.IdleNodes} · mixed {p.MixNodes} · full {p.AllocNodes}");
        if (p.DownNodes > 0) nodes += L($" · 不可用 {p.DownNodes}", $" · down {p.DownNodes}");
        var right = H(10, T(nodes, 10, color: Hue.Tertiary));
        if (p.TimeLimit.Length > 0) right.Children.Add(T(L("上限 ", "limit ") + (p.TimeLimit == "infinite" ? L("不限", "none") : p.TimeLimit), 10, color: Hue.Tertiary));
        Control Meter(string label, int idle, int total, Color c)
        {
            var t = T(L($"空闲 {idle}/{total}", $"idle {idle}/{total}"), 10.5, FontWeight.Medium, idle > 0 ? Hue.Secondary : Hue.Tertiary).W(92);
            t.TextAlignment = TextAlignment.Right;
            return Row(6, T(label, 9.5, FontWeight.SemiBold, Hue.Tertiary).MinW(26), Fill(new SlimBar { Fraction = total > 0 ? (double)idle / total : 0, Fill = c.B(), BarHeight = 5 }), t);
        }
        var meters = new Grid { ColumnDefinitions = new ColumnDefinitions(p.GpuTotal > 0 ? "*,14,*" : "*") };
        if (p.GpuTotal > 0)
        {
            meters.Children.Add(Meter(p.GpuLabel, p.GpuIdle, p.GpuTotal, Hue.Cyan));
            var cpu = Meter("CPU", p.CpuIdle, p.CpuTotal, Hue.Mint);
            Grid.SetColumn(cpu, 2);
            meters.Children.Add(cpu);
        }
        else meters.Children.Add(Meter("CPU", p.CpuIdle, p.CpuTotal, Hue.Mint));
        var card = RoundedCard(V(6, Row(6, Fill(top), right), meters), 10, Hue.Card, 0).WithPadding(12, 8);
        card.Opacity = p.Available ? 1 : 0.6;
        return card;
    }
}

public static class BorderExtensions
{
    public static Border WithPadding(this Border b, double h, double v) { b.Padding = new Thickness(h, v); return b; }
}

/// 按住一段时间才会触发的按钮（防误触）。
public sealed class HoldToConfirm : Border
{
    readonly string _title;
    readonly Color _tint;
    readonly double _duration;
    readonly Action _action;
    readonly IslandState? _state;
    readonly Border _fill;
    readonly TextBlock _text;
    DispatcherTimer? _timer;
    DateTime _start;

    public HoldToConfirm(string title, Color tint, double duration, Action action, IslandState? state = null)
    {
        _title = title; _tint = tint; _duration = duration; _action = action; _state = state;
        Width = 190; Height = 28;
        CornerRadius = new CornerRadius(14);
        Background = tint.WithAlpha(0.12).B();
        ClipToBounds = true;
        Cursor = new Cursor(StandardCursorType.Hand);
        _fill = new Border { Background = tint.WithAlpha(0.35).B(), HorizontalAlignment = HorizontalAlignment.Left, Width = 0, CornerRadius = new CornerRadius(14) };
        _text = Kit.T(title, 11, FontWeight.SemiBold, tint);
        var label = Kit.H(6, new Icon("hand", 11, tint.B(), 2.3), _text).HA(HorizontalAlignment.Center);
        var g = new Grid();
        g.Children.Add(_fill);
        g.Children.Add(label);
        Child = g;
        this.Tip(L("为防止误触，需要按住 ", "To avoid accidents, hold for ") + Text.Fmt(duration, "0.0") + L(" 秒", " s"));
        PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            Stop();
            if (_state != null) _state.HoldActive = true;
            e.Pointer.Capture(this);
            _start = DateTime.Now;
            _text.Text = L("继续按住…", "Keep holding…");
            _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) => Tick());
            _timer.Start();
        };
        PointerReleased += (_, _) => Stop();
        PointerCaptureLost += (_, _) => Stop();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Stop();
    }

    void Tick()
    {
        var p = Math.Min(1, (DateTime.Now - _start).TotalSeconds / _duration);
        _fill.Width = Bounds.Width * p;
        if (p >= 1)
        {
            Stop();
            _action();
        }
    }

    void Stop()
    {
        bool wasHolding = _timer != null || (_state?.HoldActive == true);
        _timer?.Stop();
        _timer = null;
        _fill.Width = 0;
        _text.Text = _title;
        if (_state != null && _state.HoldActive)
        {
            _state.HoldActive = false;
            if (wasHolding) _state.OnInteractionIdle();
        }
    }
}
