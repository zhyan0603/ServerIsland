using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using ServerIsland.Core;
using ServerIsland.Core.Ssh;
using ServerIsland.Desktop.Ui;
using static ServerIsland.Core.Lang;
using static ServerIsland.Desktop.Ui.Kit;

namespace ServerIsland.Desktop.Island;

/// 工作台共用监控引擎和详情页，选择、搜索与滚动位置不影响刘海。
public sealed class WorkbenchWindow : Window
{
    public IslandState State { get; } = new() { Workbench = true, Hovering = true };
    readonly MonitorEngine _engine;
    readonly ConfigStore _store;
    readonly IslandViews _views;
    readonly Border _sidebar = new(), _title = new(), _actions = new(), _body = new();
    readonly ScrollViewer _navigation = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly TextBox _search = new() { Width = 192, FontSize = 12, FontFamily = Hue.Sans, MinHeight = 30 };
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    Guid? _host;
    bool _cards = true;
    bool? _beforeSearch;
    int _columns = 2;
    JobsStatus _status;
    bool _starredOnly;
    LiveScope? _live;
    bool _pending, _closed;
    DateTime _today = DateTime.Today;

    public WorkbenchWindow(MonitorEngine engine, ConfigStore store, ILoginPrompter prompter)
    {
        _engine = engine;
        _store = store;
        _views = new IslandViews(engine, store, State, prompter);
        Width = 1160; Height = 790; MinWidth = 900; MinHeight = 590;
        RequestedThemeVariant = ThemeVariant.Dark;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Color.FromRgb(17, 17, 17).B();
        Icon = App.WindowIcon;
        var main = new Grid { RowDefinitions = new RowDefinitions("36,18,*"), Margin = new Thickness(26, 24, 26, 20) };
        main.Children.Add(Row(12, Fill(_title), _search, _actions));
        Grid.SetRow(_body, 2);
        main.Children.Add(_body);
        var root = new Grid { ColumnDefinitions = new ColumnDefinitions("216,*"), Background = Background };
        Grid.SetColumn(main, 1);
        root.Children.Add(_sidebar);
        root.Children.Add(main);
        Content = root;
        State.WideWorkbench = true;
        State.OpenWorkbenchHost = id => SelectMode(false, id);
        _body.SizeChanged += (_, e) =>
        {
            int columns = Math.Max(1, (int)((e.NewSize.Width + 14) / 314));
            bool wide = e.NewSize.Width >= 800;
            bool compact = e.NewSize.Height * 0.65 < 365;
            if (columns == _columns && State.WideWorkbench == wide && State.ShortWorkbench == compact) return;
            State.ShortWorkbench = compact;
            _columns = columns;
            State.WideWorkbench = wide;
            RequestRebuild();
        };
        State.SelectAgentMode(IslandLayout.PrefersAgentMode(engine, store.Settings));
        State.RequestRebuild = RequestRebuild;
        State.PageChanged += RequestRebuild;
        _search.TextChanged += (_, _) =>
        {
            bool wasEmpty = State.WorkbenchQuery.Length == 0;
            State.WorkbenchQuery = _search.Text?.Trim() ?? "";
            State.ListOffset = default;
            if (State.IsAgentMode && wasEmpty != (State.WorkbenchQuery.Length == 0))
            {
                if (wasEmpty) _beforeSearch = State.ExpandedAgentSessions;
                State.ExpandedAgentSessions = wasEmpty ? true : _beforeSearch;
            }
            RequestRebuild();
        };
        _timer.Tick += (_, _) =>
        {
            _live?.Tick();
            if (State.IsAgentMode) _views.RefreshAgentUsage();
            if (_today != DateTime.Today) { _today = DateTime.Today; RequestRebuild(); }
        };
        Opened += (_, _) => { Rebuild(); _timer.Start(); };
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            State.Hovering = false;
            State.PageState?.Dispose();
        };
    }

    public void SelectMode(bool agent, Guid? host = null)
    {
        _host = host;
        _status = JobsStatus.All;
        _starredOnly = false;
        State.Page = IslandPage.List;
        State.SelectAgentMode(agent);
        State.ListOffset = default;
        State.ExpandedAgentSessions = _beforeSearch = null;
        State.WorkbenchQuery = "";
        _search.Text = "";
        RequestRebuild();
    }

    void Jobs(JobsFilter filter)
    {
        SelectMode(false);
        State.Jobs = filter;
        State.Page = new IslandPage(PageKind.Jobs);
    }

    public void RequestRebuild()
    {
        if (_pending || _closed) return;
        _pending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _pending = false;
            if (!_closed && IsVisible) Rebuild();
        }, DispatcherPriority.Background);
    }

    void Rebuild()
    {
        var all = _engine.OrderedHosts;
        if ((_host is Guid id && all.All(h => h.Host.Id != id)) ||
            (State.Page.Host != Guid.Empty && all.All(h => h.Host.Id != State.Page.Host))) SelectMode(false);
        var hosts = all.Where(h => _host == null || h.Host.Id == _host).ToList();
        bool agent = State.IsAgentMode;
        Title = L("工作台", "Workbench") + " — ServerIsland";
        _live = LiveScope.Begin();
        try
        {
            _sidebar.Child = Sidebar(all);
            _title.Child = T(PageTitle(all, agent), 22, FontWeight.Bold).Middle();
            _search.IsVisible = State.Page.Kind == PageKind.List;
            _search.Watermark = agent ? L("搜索会话", "Search sessions") : L("搜索任务", "Search jobs");
            _actions.Child = H(10, !agent && _host == null && _search.IsVisible
                ? H(4, IconButton("layout", L("卡片", "Cards"), () => ToggleCards(true), _cards),
                    IconButton("list", L("列表", "List"), () => ToggleCards(false), !_cards)) : null,
                agent
                ? IconButton("gear", L("Agent 设置", "Agent Settings"), () => State.OpenSettingsPage("agents"))
                : _host == null ? _views.GlobalPollMenu() : null,
                IconButton("refresh", L("立即刷新", "Refresh Now"), Refresh,
                    spinning: agent ? _views.IsAgentRefreshing : _engine.IsRefreshing));
            if (agent) _body.Child = _views.Agents();
            else if (State.Page.Kind == PageKind.List) _body.Child = Overview(hosts);
            else
            {
                var page = _views.Page();
                page.Height = double.NaN;
                _body.Child = page;
            }
        }
        finally { LiveScope.End(); }
    }

    void Refresh()
    {
        if (State.IsAgentMode)
        {
            _views.RefreshAgentUsage(force: true);
            _engine.RefreshAgents();
            _engine.DisplayLink?.PollAgentsNow();
        }
        else if (_host is Guid id) _engine.Refresh(id);
        else _engine.RefreshAll();
    }

    void ToggleCards(bool cards)
    {
        _cards = cards;
        State.ListOffset = default;
        RequestRebuild();
    }

    string PageTitle(List<(HostConfig Host, HostSnapshot Snap)> all, bool agent)
    {
        if (agent) return "AgentIsland";
        if (State.Page.Kind == PageKind.History) return L("历史记录", "History");
        if (_host is Guid hid && all.FirstOrDefault(h => h.Host.Id == hid).Host is { } selected)
            return selected.DisplayName;
        return State.Page.Kind switch
        {
            PageKind.List => L("服务器概览", "Server Overview"),
            PageKind.Jobs => State.Jobs.Timeline ? L("预计完成", "Finish Calendar")
                : State.Jobs.Focus ? L("需要关注", "Needs Attention") : L("全部任务", "All Jobs"),
            PageKind.Costs => L("费用", "Costs"),
            _ => all.FirstOrDefault(h => h.Host.Id == State.Page.Host).Host?.DisplayName ?? L("服务器概览", "Server Overview"),
        };
    }

    Control Sidebar(List<(HostConfig Host, HostSnapshot Snap)> hosts)
    {
        bool agent = State.IsAgentMode;
        bool jobs = State.Page.Kind == PageKind.Jobs;
        var mode = agent ? PetRole.Agent : PetRole.Server;
        var brand = H(10, new PetView(agent ? _engine.AgentPetMood : _engine.PetMood, 26, role: mode),
            T(L("工作台", "Workbench"), 16, FontWeight.SemiBold)).Margin(10, 0, 0, 20);
        Control Section(string title) => T(title, 11, FontWeight.SemiBold, Hue.Secondary).Margin(12, 20, 0, 5);
        Control Nav(string title, string icon, bool selected, Action action, int count = 0, Color? tint = null,
                    int? pending = null, bool stale = false)
        {
            var color = tint ?? Hue.Mint;
            var hint = title;
            if (pending is int queued)
                hint += "\n" + (stale ? L("上次刷新 · ", "Last refresh · ") : "")
                    + L($"{count} 运行中 · {queued} 排队中", $"{count} running · {queued} pending");
            Control Badge(string symbol, int n, Color c) => Capsule(H(2, new Icon(symbol, 9, c.B()),
                T($"{n}", 11, FontWeight.SemiBold, c)), c.WithAlpha(0.12), 3, 2);
            return new Clickable(action)
            {
                Normal = selected ? Hue.W(0.105) : Colors.Transparent, Hover = Hue.W(0.14),
                Height = 35, Padding = new Thickness(10, 0), CornerRadius = new CornerRadius(8),
                Child = Row(pending == null ? 9 : 5, icon == "" ? StatusDot(color).W(8) : new Icon(icon, 15, (selected ? Hue.Text : Hue.Secondary).B()),
                    Fill(T(title, 13, selected ? FontWeight.SemiBold : FontWeight.Medium).Middle()),
                    pending != null ? H(3, count > 0 ? Badge("bolt", count, Hue.Mint) : null,
                        pending > 0 ? Badge("hourglass", pending.Value, Hue.Amber) : null).Op(stale ? 0.55 : 1) :
                    count > 0 ? Capsule(T($"{count}", 11, FontWeight.SemiBold, color), color.WithAlpha(0.1)) : null),
            }.Tip(hint);
        }
        var list = V(4, Nav("ServerIsland", "server", !agent && State.Page.Kind == PageKind.List && _host == null,
                () => SelectMode(false), hosts.Sum(x => x.Snap.RunningCount), pending: hosts.Sum(x => x.Snap.PendingCount)),
            Nav("AgentIsland", "wand", agent, () => SelectMode(true),
                _engine.AllAgentSessions.Count(s => s.State == AgentState.Attention), Hue.Amber),
            Section(L("任务", "Jobs")),
            Nav(L("全部任务", "All Jobs"), "list", jobs && !State.Jobs.Timeline && !State.Jobs.Focus, () => Jobs(new())),
            Nav(L("预计完成", "Finish Calendar"), "calendar", jobs && State.Jobs.Timeline, () => Jobs(new(Timeline: true))),
            Nav(L("需要关注", "Needs Attention"), "warning", jobs && State.Jobs.Focus, () => Jobs(new(Focus: true)), _engine.FocusItems().Count, Hue.Amber));
        if (_store.Settings.BillingEnabled)
            list.Children.Add(Nav(L("费用", "Costs"), Billing.IconFor(_store.Settings.Currency), State.Page.Kind == PageKind.Costs,
                () => { SelectMode(false); State.Page = new IslandPage(PageKind.Costs); }));
        list.Children.Add(Section(L("服务器", "Servers")));
        foreach (var (h, snap) in hosts)
            list.Children.Add(Nav(h.DisplayName, h.Paused ? "pause" : "", _host == h.Id, () => SelectMode(false, h.Id),
                snap.RunningCount, h.Paused ? Hue.Tertiary : Hue.For(snap.Health),
                h.WatchJobs && snap.LastUpdate != null ? snap.PendingCount : null, h.Paused || snap.Health.IsProblem));
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        if (_navigation.Parent is Grid old) old.Children.Remove(_navigation);
        _navigation.Content = list;
        var settings = Nav(L("设置", "Settings"), "gear", false, State.OpenSettings);
        Grid.SetRow(_navigation, 1);
        Grid.SetRow(settings, 2);
        layout.Children.Add(brand);
        layout.Children.Add(_navigation);
        layout.Children.Add(settings);
        return new Border { Background = Color.FromRgb(24, 24, 24).B(), Child = layout, Padding = new Thickness(12, 26, 12, 16) };
    }

    internal static ScrollViewer ScrollArea(Control content)
    {
        // 右侧窗口留白容纳滚动条，正文宽度不变。
        const int gutter = 20;
        content.Margin += new Thickness(0, 0, gutter, 0);
        return new ScrollViewer { Content = content, Margin = new Thickness(0, 0, -gutter, 0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    internal static object Metric(string icon, string label, object value, Color color, Action? action = null, bool active = false)
    {
        var body = Row(9, RoundedCard(new Icon(icon, 16, color.B()), 18, color.WithAlpha(0.11), 9).Hgt(34),
            Fill(V(1, T(label, 11.5, FontWeight.Medium, Hue.Secondary).Tip(label),
                new Viewbox { Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
                    HorizontalAlignment = HorizontalAlignment.Left, Height = 27,
                    Child = T($"{value}", 22, FontWeight.SemiBold) }).VA(VerticalAlignment.Center)));
        Border card = action == null ? new Border { Background = Hue.Card.B() } :
            new Clickable(action) { Normal = Hue.Card, Hover = Hue.W(0.09) };
        card.Child = body;
        card.CornerRadius = new CornerRadius(14);
        card.Padding = new Thickness(12, 8);
        card.BorderBrush = (active ? color : Hue.Hairline).B();
        card.BorderThickness = new Thickness(1);
        return Fill(card);
    }

    internal static Grid JobFilters(MonitorEngine engine, List<(HostConfig Host, HostSnapshot Snap)> hosts,
                                    JobsFilter filter, Action<JobsFilter> change)
    {
        var search = new JobsFilter(Query: filter.Query);
        int running = 0, pending = 0, arrays = 0, starred = 0;
        foreach (var (host, snap) in hosts.Where(x => filter.Host == null || x.Host.Id == filter.Host))
        foreach (var job in snap.Jobs)
        {
            if (!search.Matches(job, false, host.DisplayName)) continue;
            bool star = engine.IsStarred(host.Id, job.Id);
            if (star && filter.Matches(job, true, host.DisplayName)) starred++;
            if (filter.StarredOnly && !star) continue;
            running += job.RunningUnits;
            pending += job.PendingUnits;
            if (job.Array != null) arrays++;
        }
        void Toggle(JobsStatus status) => change(filter with { Status = filter.Status == status ? JobsStatus.All : status });
        return Row(12,
            Metric("bolt", L("运行中", "Running"), running, Hue.Mint, () => Toggle(JobsStatus.Running), filter.Status == JobsStatus.Running),
            Metric("hourglass", L("排队中", "Pending"), pending, Hue.Amber, () => Toggle(JobsStatus.Pending), filter.Status == JobsStatus.Pending),
            Metric("stack", L("数组作业", "Job Arrays"), arrays, Hue.Blue, () => Toggle(JobsStatus.Array), filter.Status == JobsStatus.Array),
            Metric("starFill", L("已关注", "Starred"), starred, Hue.Violet, () => change(filter with { StarredOnly = !filter.StarredOnly }), filter.StarredOnly));
    }

    Control Overview(List<(HostConfig Host, HostSnapshot Snap)> hosts)
    {
        var filter = new JobsFilter(Query: State.WorkbenchQuery, Status: _host == null ? JobsStatus.All : _status, StarredOnly: _starredOnly);
        var summary = _host != null ? JobFilters(_engine, hosts, filter, f =>
        {
            _status = f.Status;
            _starredOnly = f.StarredOnly;
            State.ListOffset = default;
            RequestRebuild();
        }) : Row(12,
            Metric("bolt", L("运行中", "Running"), hosts.Sum(h => h.Snap.RunningCount), Hue.Mint),
            Metric("hourglass", L("排队中", "Pending"), hosts.Sum(h => h.Snap.PendingCount), Hue.Amber),
            Metric("check", L("今日完成", "Done Today"), hosts.Sum(h => _engine.History.Entries(h.Host.Id)
                .Count(e => e.JobState == JobState.Completed && e.EndedAt.ToLocalTime().Date == _today)), Hue.Blue),
            Metric("starFill", L("已关注", "Starred"), hosts.Sum(h => h.Snap.Jobs.Count(j => _engine.IsStarred(h.Host.Id, j.Id))), Hue.Violet));
        var cards = V(16);
        if (_cards && _host == null && hosts.Count > 0)
        {
            var tiles = new UniformGrid { Columns = Math.Min(_columns, hosts.Count), Margin = new Thickness(-7) };
            foreach (var (host, snap) in hosts) tiles.Children.Add(ServerTile(host, snap).Margin(7, 7, 7, 7));
            cards.Children.Add(tiles);
            cards.Children.Add(JobQueue(hosts, filter with { Status = _status }));
        }
        else
        {
            foreach (var (host, snap) in hosts)
            {
                var visible = snap.Copy();
                visible.Jobs = snap.Jobs.Where(j => filter.Matches(j, _engine.IsStarred(host.Id, j.Id), host.DisplayName)).ToList();
                if (visible.Jobs.Count > 0 || filter == new JobsFilter()) cards.Children.Add(_views.Card(host, visible));
            }
        }
        if (hosts.Count == 0) cards.Children.Add(_views.EmptyState());
        else if (cards.Children.Count == 0)
            cards.Children.Add(V(12, new PetView(PetMood.Idle, 36), T(L("没有匹配的任务", "No matching jobs"), 13, color: Hue.Secondary),
                PillButton(L("清除筛选", "Clear Filters"), Hue.Cyan, () => SelectMode(false, _host))).HA(HorizontalAlignment.Center));
        var list = ScrollArea(cards);
        var offset = State.ListOffset;
        list.ScrollChanged += (_, _) => State.ListOffset = list.Offset;
        Dispatcher.UIThread.Post(() => list.Offset = offset, DispatcherPriority.Loaded);
        var grid = new Grid { RowDefinitions = new RowDefinitions("62,16,*") };
        Grid.SetRow(list, 2);
        grid.Children.Add(summary);
        grid.Children.Add(list);
        return grid;
    }

    Control ServerTile(HostConfig host, HostSnapshot snap)
    {
        var header = Row(9, StatusDot(host.Paused ? Hue.Tertiary : Hue.For(snap.Health), 8),
            Fill(Row(8, T(host.DisplayName, 16, FontWeight.SemiBold).Middle(), KindBadge(host.Kind))),
            new Icon("external", 14, Hue.Secondary.B()));
        var gauges = new List<object>();
        void Gauge(string title, double fraction, Color tint) => gauges.Add(Fill(V(4,
            T(title, 11, FontWeight.Medium, Hue.Secondary), T(Format.Percent(fraction), 19, FontWeight.SemiBold),
            new SlimBar { Fraction = Math.Clamp(fraction, 0, 1), Fill = tint.B(), BarHeight = 5 })));
        if (host.ShowCPU && snap.Metrics.CpuPercent is double cpu) Gauge("CPU", cpu / 100, Hue.Cyan);
        if (host.ShowMemory && snap.Metrics.MemoryFraction is double mem) Gauge(L("内存", "Memory"), mem, Hue.Violet);
        if (host.ShowGPU && snap.Gpus.MaxBy(g => g.Utilization) is { } gpu)
            Gauge(snap.Gpus.Count > 1 ? L("最忙 GPU", "Top GPU") : "GPU", gpu.Utilization / 100, Hue.Mint);
        if (host.ShowDisk && snap.Disks.MaxBy(d => d.Fraction) is { } disk)
            Gauge(L("磁盘", "Disk"), disk.Fraction, disk.Fraction >= 0.8 ? Hue.Amber : Hue.Blue);
        Control resources = host.Paused ? T(L("自动刷新已暂停", "Auto refresh paused"), 13, color: Hue.Secondary)
            : snap.Health.Kind == HealthKind.NeedsLogin ? T(L("需要登录", "Login required"), 13, color: Hue.Amber)
            : snap.Health.IsProblem ? T(L("连接异常", "Connection failed"), 13, color: Hue.Coral)
            : snap.LastUpdate == null ? T(L("正在连接…", "Connecting…"), 13, color: Hue.Secondary)
            : Row(16, gauges.ToArray());
        bool stale = host.Paused || snap.Health.IsProblem;
        Control? counts = !host.WatchJobs ? T(L("未开启任务监控", "Job monitoring is off"), 11.5, color: Hue.Secondary)
            : snap.LastUpdate == null ? null : H(8,
                stale ? T(L("上次", "Last"), 11.5, color: Hue.Secondary) : null,
                T(L($"{snap.RunningCount} 运行中", $"{snap.RunningCount} running"), 11.5, FontWeight.Medium,
                    !stale && snap.RunningCount > 0 ? Hue.Mint : Hue.Secondary),
                T(L($"{snap.PendingCount} 排队", $"{snap.PendingCount} pending"), 11.5, FontWeight.Medium,
                    !stale && snap.PendingCount > 0 ? Hue.Amber : Hue.Secondary));
        var footer = Row(8, counts, Spacer,
            snap.Warnings.Count > 0 ? new Icon("warning", 12, Hue.Amber.B()).Tip(string.Join("\n", snap.Warnings)) : null,
            snap.Latency is double latency ? T($"{(int)(latency * 1000)} ms", 11, color: Hue.Secondary)
                .Tip(L("本次查询耗时（含 SSH 往返）", "Query time including the SSH round trip")) : null,
            snap.LastUpdate is DateTime updated ? LiveT(() => Format.Relative(updated), 11, color: Hue.Secondary)
                .Tip(L("上次刷新 ", "Last refresh ") + updated.ToString("G")) : null);
        return new Clickable(() => SelectMode(false, host.Id))
        {
            Child = V(16, header, resources.Hgt(55), footer),
            Normal = Hue.Card, Hover = Hue.W(0.09), CornerRadius = new CornerRadius(16),
            Padding = new Thickness(17), BorderThickness = new Thickness(1), BorderBrush = Hue.Hairline.B(),
        };
    }

    Control JobQueue(List<(HostConfig Host, HostSnapshot Snap)> hosts, JobsFilter filter)
    {
        var jobs = hosts.SelectMany(pair => pair.Snap.Jobs
            .Where(j => filter.Matches(j, false, pair.Host.DisplayName))
            .Select(j => (pair.Host, pair.Snap, Job: j, Starred: _engine.IsStarred(pair.Host.Id, j.Id))))
            .OrderByDescending(row => row.Starred).ToList();
        var filters = H(3);
        foreach (var status in Enum.GetValues<JobsStatus>())
        {
            string label = status switch { JobsStatus.All => L("全部", "All"), JobsStatus.Running => L("运行中", "Running"),
                JobsStatus.Pending => L("排队中", "Pending"), _ => L("数组", "Arrays") };
            filters.Children.Add(new Clickable(() => { _status = status; RequestRebuild(); })
            {
                Normal = status == _status ? Hue.W(0.14) : Colors.Transparent, Hover = Hue.W(0.18),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 5),
                Child = T(label, 12, FontWeight.Medium, status == _status ? Hue.Text : Hue.Secondary),
            });
        }
        var title = Row(10, T(L("任务队列", "Job Queue"), 16, FontWeight.SemiBold), T($"{jobs.Count}", 13, color: Hue.Secondary),
            Spacer, RoundedCard(filters, 8, Hue.Card, 2));
        bool wide = State.WideWorkbench;
        var table = V(0, title.Margin(0, 0, 0, 9), Row(12, wide ? T(L("服务器", "Server"), 11, color: Hue.Secondary).W(104) : null,
            Fill(HostCardView.WorkbenchHeader())));
        if (jobs.Count == 0) table.Children.Add(T(filter.Query.Length == 0 && _status == JobsStatus.All
            ? L("暂无任务", "No jobs") : L("没有匹配的任务", "No matching jobs"), 13, color: Hue.Secondary).Hgt(72).HA(HorizontalAlignment.Center));
        foreach (var (host, snap, job, starred) in jobs)
        {
            bool stale = host.Paused || snap.Health.IsProblem;
            var server = new Clickable(() => SelectMode(false, host.Id))
                { Child = T(host.DisplayName, 12, FontWeight.Medium, Hue.Secondary).Middle(), CornerRadius = new CornerRadius(5) }.Tip(host.DisplayName);
            var row = HostCardView.JobRowButton(job, host.Kind, stale ? null : snap.LastUpdate, () => {
                State.PinnedJob = job;
                State.ReturnPage = null;
                State.Page = new IslandPage(PageKind.Job, host.Id, job.Id);
            }, State, starred, () => _engine.ToggleStar(host.Id, job)).Hgt(52);
            table.Children.Add(new Border { Height = 1, Background = Hue.Hairline.B() });
            Control entry = wide ? Row(12, server.W(104), Fill(row)) : V(0, server.Margin(0, 8, 0, 0), row);
            table.Children.Add(entry.Op(stale ? 0.55 : 1));
        }
        return RoundedCard(table, 16, Hue.Card, 18);
    }
}
