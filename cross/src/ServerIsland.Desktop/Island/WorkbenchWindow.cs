using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using ServerIsland.Core;
using ServerIsland.Core.Ssh;
using ServerIsland.Desktop.Platform;
using ServerIsland.Desktop.Ui;
using static ServerIsland.Core.Lang;
using static ServerIsland.Desktop.Ui.Kit;

namespace ServerIsland.Desktop.Island;

/// 工作台共用监控引擎和详情页，选择、搜索与滚动位置不影响刘海。
/// 外观默认跟随系统，可在侧栏底部自由切换浅色 / 深色。与 Swift 版 Workbench.swift 对应。
public sealed class WorkbenchWindow : Window
{
    public IslandState State { get; } = new() { Workbench = true, Hovering = true };
    public WorkbenchScheduleState Schedule { get; } = new();
    readonly MonitorEngine _engine;
    readonly ConfigStore _store;
    readonly ILoginPrompter _prompter;
    readonly IslandViews _views;
    readonly WorkbenchHostView _hostView;
    readonly WorkbenchScheduleView _scheduleView;
    readonly Grid _root = new() { ColumnDefinitions = new ColumnDefinitions("216,1,*") };
    readonly Border _sidebar = new(), _divider = new(), _title = new(), _actions = new(), _body = new(), _searchBox = new();
    readonly ScrollViewer _navigation = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    readonly TextBox _search = new()
    {
        FontSize = 12, FontFamily = Hue.Sans, MinHeight = 0, BorderThickness = new Thickness(0),
        Background = Brushes.Transparent, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center,
    };
    readonly Icon _searchIcon = new("search", 11.5, Hue.Tertiary.B(), 2.2);
    readonly Control _clearSearchBtn;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    bool Cards
    {
        get => _store.Settings.WorkbenchOverviewCards;
        set { if (_store.Settings.WorkbenchOverviewCards != value) { _store.Settings.WorkbenchOverviewCards = value; _store.Touch(); } }
    }
    bool? _beforeSearch;
    int _columns = 2;
    JobsStatus _status;
    bool _starredOnly;
    LiveScope? _live;
    RefreshScope? _refreshScope;
    bool _pending, _closed, _dirtyWhileHidden;
    DateTime _today = DateTime.Today;
    WorkbenchTheme _appliedTheme = (WorkbenchTheme)(-1);

    public bool IsLightTheme => ActualThemeVariant == ThemeVariant.Light;
    bool IsSchedulePage => !State.IsAgentMode && State.Page.Kind == PageKind.Jobs && State.Jobs.Timeline;

    public WorkbenchWindow(MonitorEngine engine, ConfigStore store, ILoginPrompter prompter)
    {
        _engine = engine;
        _store = store;
        _prompter = prompter;
        _views = new IslandViews(engine, store, State, prompter);
        _hostView = new WorkbenchHostView(engine, store, State, prompter);
        _scheduleView = new WorkbenchScheduleView(engine, store, Schedule, RequestRebuild);
        Width = !_engine.Demo && store.Settings.WorkbenchW is >= 900 and <= 3840 ? store.Settings.WorkbenchW.Value : 1160;
        Height = !_engine.Demo && store.Settings.WorkbenchH is >= 590 and <= 2400 ? store.Settings.WorkbenchH.Value : 790;
        MinWidth = 900; MinHeight = 590;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = App.WindowIcon;
        ApplyThemeVariant();

        var main = new Grid { RowDefinitions = new RowDefinitions("36,16,*"), Margin = new Thickness(26, 24, 26, 20) };
        _searchBox.Width = 196;
        _searchBox.Height = 30;
        _searchBox.CornerRadius = new CornerRadius(8);
        _searchBox.Padding = new Thickness(10, 0);
        _searchBox.BorderThickness = new Thickness(0.75);
        _clearSearchBtn = SmallIconButton("xmark", L("清除搜索", "Clear search"), () => _search.Text = "", Hue.Tertiary, 9);
        _clearSearchBtn.IsVisible = false;
        _searchBox.Child = Row(7, _searchIcon, Fill(_search), _clearSearchBtn);
        main.Children.Add(Row(10, Fill(_title), _searchBox, _actions));
        Grid.SetRow(_body, 2);
        main.Children.Add(_body);
        Grid.SetColumn(_divider, 1);
        Grid.SetColumn(main, 2);
        _root.Children.Add(_sidebar);
        _root.Children.Add(_divider);
        _root.Children.Add(main);
        Content = _root;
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
        State.IsHostRefreshing = id => _engine.Snapshots.GetValueOrDefault(id)?.IsRefreshing == true;
        State.RequestRebuild = RequestRebuild;
        State.PageChanged += RequestRebuild;
        _store.Changed += OnStoreChanged;
        ActualThemeVariantChanged += (_, _) => RequestRebuild();
        KeyDown += OnWindowKeyDown;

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
            if (_closed || !IsVisible || WindowState == WindowState.Minimized) { SyncTimer(); return; }
            _live?.Tick();
            if (State.IsAgentMode) _views.RefreshAgentUsage();
            if (_today != DateTime.Today) { _today = DateTime.Today; RequestRebuild(); }
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty)
                SyncTimer();
        };
        Opened += (_, _) =>
        {
            RestoreWindowPosition();
            Rebuild();
            SyncTimer();
        };
        Closed += (_, _) =>
        {
            SaveWindowBounds();
            _closed = true;
            _timer.Stop();
            _store.Changed -= OnStoreChanged;
            State.Hovering = false;
            State.PageState?.Dispose();
        };
    }

    bool IsActivelyVisible => !_closed && IsVisible && WindowState != WindowState.Minimized;

    void SyncTimer()
    {
        if (IsActivelyVisible)
        {
            if (_dirtyWhileHidden)
            {
                _dirtyWhileHidden = false;
                Rebuild();
            }
            else
            {
                _live?.Tick();
                _refreshScope?.Update();
            }
            if (!_timer.IsEnabled) _timer.Start();
        }
        else
        {
            if (_timer.IsEnabled) _timer.Stop();
        }
    }

    void RestoreWindowPosition()
    {
        if (_engine.Demo || Preview.PreviewRenderer.Active) return;
        if (_store.Settings.WorkbenchX is not int x || _store.Settings.WorkbenchY is not int y) return;
        var pt = new PixelPoint(x + 80, y + 60);
        if (Screens.All.Any(sc => sc.WorkingArea.Contains(pt)))
            Position = new PixelPoint(x, y);
    }

    void SaveWindowBounds()
    {
        if (_engine.Demo || Preview.PreviewRenderer.Active || WindowState != WindowState.Normal) return;
        int w = (int)Math.Round(Width), h = (int)Math.Round(Height);
        if (w < 900 || h < 590) return;
        _store.Settings.WorkbenchX = Position.X;
        _store.Settings.WorkbenchY = Position.Y;
        _store.Settings.WorkbenchW = w;
        _store.Settings.WorkbenchH = h;
        _store.Touch();
    }

    void OnStoreChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed) return;
            ApplyThemeVariant();
            RequestRebuild();
        });
    }

    public void ApplyThemeVariant()
    {
        var t = _store.Settings.WorkbenchTheme;
        if (t == _appliedTheme) return;
        _appliedTheme = t;
        RequestedThemeVariant = t switch
        {
            WorkbenchTheme.Light => ThemeVariant.Light,
            WorkbenchTheme.Dark => ThemeVariant.Dark,
            _ => ThemeVariant.Default,
        };
    }

    void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (FocusManager?.GetFocusedElement() is TextBox)
            {
                FocusManager.ClearFocus();
                e.Handled = true;
                return;
            }
            if (State.WorkbenchGoBack()) e.Handled = true;
            return;
        }
        bool cmd = e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta;
        if ((e.Key == Key.Left && e.KeyModifiers == KeyModifiers.Alt) || (e.Key == Key.OemOpenBrackets && cmd))
        {
            if (State.WorkbenchGoBack()) e.Handled = true;
            return;
        }
        if (e.Key == Key.F5 || (cmd && e.Key == Key.R))
        {
            Refresh();
            e.Handled = true;
            return;
        }
        if (cmd && e.Key == Key.F)
        {
            if (State.Page.Kind == PageKind.Jobs && !IsSchedulePage && State.PageState is AllJobsState ajs && ajs.SearchBox != null)
            {
                ajs.SearchBox.Focus();
                ajs.SearchBox.SelectAll();
            }
            else
            {
                if (State.Page.Kind != PageKind.List && !IsSchedulePage) SelectMode(false);
                Dispatcher.UIThread.Post(() => { _search.Focus(); _search.SelectAll(); });
            }
            e.Handled = true;
            return;
        }
        if (cmd)
        {
            switch (e.Key)
            {
                case Key.D1: SelectMode(false); e.Handled = true; return;
                case Key.D2: Jobs(new()); e.Handled = true; return;
                case Key.D3: Jobs(new(Timeline: true)); e.Handled = true; return;
                case Key.D4: Jobs(new(Focus: true)); e.Handled = true; return;
                case Key.D5 when _store.Settings.AgentIslandEnabled: SelectMode(true); e.Handled = true; return;
                case Key.D6 when _store.Settings.BillingEnabled:
                    SelectMode(false); State.Page = new IslandPage(PageKind.Costs); e.Handled = true; return;
            }
        }
    }

    public void DisableAgentMode()
    {
        if (State.IsAgentMode) SelectMode(false);
    }

    public void SelectMode(bool agent, Guid? host = null)
    {
        State.WorkbenchHost = host;
        _status = JobsStatus.All;
        _starredOnly = false;
        State.JobsInitialHistory = false;
        State.ReturnPage = null;
        State.Page = IslandPage.List;
        State.SelectAgentMode(agent && _store.Settings.AgentIslandEnabled);
        State.ListOffset = default;
        State.ExpandedAgentSessions = _beforeSearch = null;
        State.WorkbenchQuery = "";
        _search.Text = "";
        RequestRebuild();
    }

    public void OpenSchedule(ScheduleMode mode = ScheduleMode.Timeline)
    {
        Schedule.Mode = mode;
        Jobs(new(Timeline: true));
    }

    void Jobs(JobsFilter filter)
    {
        SelectMode(false);
        State.Jobs = filter;
        State.Page = new IslandPage(PageKind.Jobs);
    }

    public void UpdateRefreshSpinners()
    {
        if (IsActivelyVisible)
            _refreshScope?.Update();
    }

    public void RequestRebuild()
    {
        if (_closed) return;
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            _dirtyWhileHidden = true;
            return;
        }
        if (_pending) return;
        _pending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _pending = false;
            if (_closed) return;
            if (!IsVisible || WindowState == WindowState.Minimized)
            {
                _dirtyWhileHidden = true;
                return;
            }
            Rebuild();
        }, DispatcherPriority.Background);
    }

    public void RebuildNow() => Rebuild();

    void Rebuild()
    {
        ApplyThemeVariant();
        using var theme = Hue.Scope(IsLightTheme);
        var all = _engine.OrderedHosts;
        if ((State.WorkbenchHost is Guid id && all.All(h => h.Host.Id != id)) ||
            (State.Page.Host != Guid.Empty && all.All(h => h.Host.Id != State.Page.Host))) SelectMode(false);
        var hosts = all.Where(h => State.WorkbenchHost == null || h.Host.Id == State.WorkbenchHost).ToList();
        bool agent = _store.Settings.AgentIslandEnabled && State.IsAgentMode;
        bool schedule = IsSchedulePage;
        Title = L("工作台", "Workbench") + " — ServerIsland";
        Background = Hue.Canvas.B();
        _root.Background = Hue.Canvas.B();
        _divider.Background = Hue.Hairline.B();

        _live = LiveScope.Begin();
        _refreshScope = RefreshScope.Begin();
        try
        {
            _sidebar.Child = Sidebar(all);
            _title.Child = BreadcrumbTitle(all, agent);
            _searchBox.IsVisible = State.Page.Kind == PageKind.List || schedule;
            _search.Watermark = agent ? L("搜索会话", "Search sessions") : L("搜索任务", "Search jobs");
            _search.Foreground = Hue.Text.B();
            _searchIcon.Brush = Hue.Tertiary.B();
            _searchIcon.InvalidateVisual();
            _clearSearchBtn.IsVisible = State.WorkbenchQuery.Length > 0;
            _searchBox.Background = Hue.Card.B();
            _searchBox.BorderBrush = Hue.CardBorder.B();
            _actions.Child = H(10, !agent && State.WorkbenchHost == null && State.Page.Kind == PageKind.List
                ? H(4, IconButton("layout", L("卡片", "Cards"), () => ToggleCards(true), Cards),
                    IconButton("list", L("列表", "List"), () => ToggleCards(false), !Cards)) : null,
                agent
                ? IconButton("gear", L("Agent 设置", "Agent Settings"), () => State.OpenSettingsPage("agents"))
                : State.WorkbenchHost == null ? _views.GlobalPollMenu() : null,
                IconButton("refresh", L("立即刷新", "Refresh Now"), Refresh,
                    spinning: agent ? _views.IsAgentRefreshing : _engine.IsRefreshing,
                    spinningLive: () => agent ? _views.IsAgentRefreshing : _engine.IsRefreshing));

            if (agent)
            {
                _body.Child = _views.Agents();
            }
            else if (schedule)
            {
                _body.Child = _scheduleView.Build(State.WorkbenchQuery, (host, job) =>
                {
                    State.PinnedJob = job;
                    State.ReturnPage = new IslandPage(PageKind.Jobs);
                    State.Page = new IslandPage(PageKind.Job, host.Id, job.Id);
                });
            }
            else if (State.WorkbenchHost is Guid hid && State.Page.Kind == PageKind.List
                     && all.FirstOrDefault(x => x.Host.Id == hid) is { Host: not null } pair)
            {
                _body.Child = _hostView.Build(pair.Host, pair.Snap, State.WorkbenchQuery, _status, _starredOnly,
                    (st, star, scrollToJobs) =>
                    {
                        _status = st;
                        _starredOnly = star;
                        State.ScrollToHostJobs = scrollToJobs;
                        if (!scrollToJobs) State.ListOffset = default;
                        RequestRebuild();
                    },
                    job =>
                    {
                        State.PinnedJob = job;
                        State.ReturnPage = null;
                        State.Page = new IslandPage(PageKind.Job, pair.Host.Id, job.Id);
                    });
            }
            else if (State.Page.Kind == PageKind.List)
            {
                _body.Child = Overview(hosts);
            }
            else
            {
                var page = _views.Page();
                page.Height = double.NaN;
                _body.Child = page;
            }
        }
        finally { RefreshScope.End(); LiveScope.End(); }
    }

    Control BreadcrumbTitle(List<(HostConfig Host, HostSnapshot Snap)> all, bool agent)
    {
        var title = T(PageTitle(all, agent), 21, FontWeight.Bold).Middle();
        if (!State.CanWorkbenchGoBack) return title;
        var parentLabel = BackParentLabel(all);
        var backBtn = new Clickable(() => State.WorkbenchGoBack())
        {
            Normal = Hue.Surface, Hover = Hue.SurfaceStrong,
            BorderBrush = Hue.Hairline.B(), BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 0),
            Height = 29,
            Child = H(5, new Icon("chevronLeft", 11.5, Hue.Secondary.B(), 2.6), T(parentLabel, 12.5, FontWeight.Medium, Hue.Secondary)),
        }.Tip(L("返回上一页（Esc 或 Alt+←）", "Go back (Esc or Alt+←)"));
        return Row(10, backBtn, T("/", 16, color: Hue.Tertiary), Fill(title));
    }

    string BackParentLabel(List<(HostConfig Host, HostSnapshot Snap)> all)
    {
        if (State.ReturnPage is { } ret)
        {
            if (ret.Kind == PageKind.Jobs)
            {
                if (State.Jobs.Timeline) return L("预计完成", "Finish Schedule");
                if (State.Jobs.Focus) return L("需要关注", "Needs Attention");
                return L("全部任务", "All Jobs");
            }
            if (ret.Kind == PageKind.Costs) return L("费用", "Costs");
        }
        if (State.Page.Kind != PageKind.List && State.WorkbenchHost is Guid hid
            && all.FirstOrDefault(h => h.Host.Id == hid).Host is { } host)
            return host.DisplayName;
        return L("概览", "Overview");
    }

    void Refresh()
    {
        if (State.IsAgentMode)
        {
            _views.RefreshAgentUsage(force: true);
            _engine.RefreshAgents();
            _engine.DisplayLink?.PollAgentsNow();
        }
        else if (State.WorkbenchHost is Guid id) _engine.Refresh(id);
        else _engine.RefreshAll();
    }

    void ToggleCards(bool cards)
    {
        Cards = cards;
        State.ListOffset = default;
        RequestRebuild();
    }

    string PageTitle(List<(HostConfig Host, HostSnapshot Snap)> all, bool agent)
    {
        if (agent) return "AgentIsland";
        return State.Page.Kind switch
        {
            PageKind.List => State.WorkbenchHost is Guid hid && all.FirstOrDefault(h => h.Host.Id == hid).Host is { } selected
                ? selected.DisplayName : L("服务器概览", "Server Overview"),
            PageKind.Jobs => State.Jobs.Timeline ? L("预计完成", "Finish Schedule")
                : State.Jobs.Focus ? L("需要关注", "Needs Attention") : L("全部任务", "All Jobs"),
            PageKind.Costs => L("费用", "Costs"),
            PageKind.Job => (_engine.Snapshots.GetValueOrDefault(State.Page.Host)?.Jobs.FirstOrDefault(j => j.Id == State.Page.Job)
                ?? State.PinnedJob)?.Name ?? L("任务详情", "Job Details"),
            PageKind.History => L("历史记录", "History"),
            PageKind.Partitions => L("分区空闲资源", "Free Partitions"),
            PageKind.Picker => L("监听进程", "Watch a Process"),
            _ => L("服务器概览", "Server Overview"),
        };
    }

    Control Sidebar(List<(HostConfig Host, HostSnapshot Snap)> hosts)
    {
        bool agent = State.IsAgentMode;
        bool jobs = State.Page.Kind == PageKind.Jobs;
        var mode = agent ? PetRole.Agent : PetRole.Server;
        var brand = H(10, new PetView(agent ? _engine.AgentPetMood : _engine.PetMood, 26, role: mode),
            T(L("工作台", "Workbench"), 16, FontWeight.SemiBold)).Margin(10, 0, 0, 18);
        Control Section(string title) => T(title, 11, FontWeight.SemiBold, Hue.Tertiary).Margin(12, 20, 0, 5);
        Control Nav(string title, string icon, bool selected, Action action, int count = 0, Color? tint = null,
                    int? pending = null, bool stale = false)
        {
            var color = tint ?? Hue.Mint;
            var hint = title;
            if (pending is int queued)
                hint += "\n" + (stale ? L("上次刷新 · ", "Last refresh · ") : "")
                    + L($"{count} 运行中 · {queued} 排队中", $"{count} running · {queued} pending");
            Control Badge(string symbol, int n, Color c) => Capsule(H(2, new Icon(symbol, 8.5, c.B()),
                T($"{n}", 11, FontWeight.SemiBold, c)), c.WithAlpha(0.12), 3, 2);
            return new Clickable(action)
            {
                Normal = selected ? Hue.SurfaceStrong : Colors.Transparent, Hover = Hue.SurfaceHover,
                Height = 34, Padding = new Thickness(10, 0), CornerRadius = new CornerRadius(8),
                Child = Row(pending == null ? 9 : 6, icon == "" ? StatusDot(color, 7.5).W(10) : new Icon(icon, 14, (selected ? Hue.Text : Hue.Secondary).B()),
                    Fill(T(title, 13, selected ? FontWeight.SemiBold : FontWeight.Medium, selected ? Hue.Text : Hue.Secondary).Middle()),
                    pending != null ? H(3, count > 0 ? Badge("bolt", count, Hue.Mint) : null,
                        pending > 0 ? Badge("hourglass", pending.Value, Hue.Amber) : null).Op(stale ? 0.55 : 1) :
                    count > 0 ? Capsule(T($"{count}", 11, FontWeight.SemiBold, color), color.WithAlpha(0.12), 6, 2) : null),
            }.Tip(hint);
        }
        var list = V(4, Nav("ServerIsland", "server", !agent && State.Page.Kind == PageKind.List && State.WorkbenchHost == null,
                () => SelectMode(false), hosts.Sum(x => x.Snap.RunningCount), pending: hosts.Sum(x => x.Snap.PendingCount)));
        if (_store.Settings.AgentIslandEnabled)
            list.Children.Add(Nav("AgentIsland", "wand", agent, () => SelectMode(true),
                _engine.AllAgentSessions.Count(s => s.State == AgentState.Attention), Hue.Amber));
        list.Children.Add(Section(L("任务", "Jobs")));
        list.Children.Add(Nav(L("全部任务", "All Jobs"), "list", jobs && !State.Jobs.Timeline && !State.Jobs.Focus, () => Jobs(new())));
        list.Children.Add(Nav(L("预计完成", "Finish Schedule"), "calendar", jobs && State.Jobs.Timeline, () => Jobs(new(Timeline: true))));
        list.Children.Add(Nav(L("需要关注", "Needs Attention"), "warning", jobs && State.Jobs.Focus, () => Jobs(new(Focus: true)), _engine.FocusItems().Count, Hue.Amber));
        if (_store.Settings.BillingEnabled)
            list.Children.Add(Nav(L("费用", "Costs"), Billing.IconFor(_store.Settings.Currency), State.Page.Kind == PageKind.Costs,
                () => { SelectMode(false); State.Page = new IslandPage(PageKind.Costs); }));
        list.Children.Add(Section(L("服务器", "Servers")));
        foreach (var (h, snap) in hosts)
            list.Children.Add(Nav(h.DisplayName, h.Paused ? "pause" : "", !agent && State.WorkbenchHost == h.Id, () => SelectMode(false, h.Id),
                snap.RunningCount, h.Paused ? Hue.Tertiary : Hue.For(snap.Health),
                h.WatchJobs && snap.LastUpdate != null ? snap.PendingCount : null, h.Paused || snap.Health.IsProblem));

        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        if (_navigation.Parent is Grid old) old.Children.Remove(_navigation);
        _navigation.Content = list;
        var bottom = V(6,
            new Border { Height = 1, Background = Hue.Hairline.B(), Margin = new Thickness(0, 6, 0, 4) },
            ThemeSwitcher(),
            Nav(L("设置", "Settings"), "gear", false, State.OpenSettings));
        Grid.SetRow(_navigation, 1);
        Grid.SetRow(bottom, 2);
        layout.Children.Add(brand);
        layout.Children.Add(_navigation);
        layout.Children.Add(bottom);
        return new Border { Background = Hue.Sidebar.B(), Child = layout, Padding = new Thickness(12, 24, 12, 16) };
    }

    Control ThemeSwitcher()
    {
        var g = new Grid { ColumnSpacing = 3 };
        var themes = Enum.GetValues<WorkbenchTheme>();
        for (int i = 0; i < themes.Length; i++)
        {
            g.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var item = themes[i];
            bool selected = _store.Settings.WorkbenchTheme == item;
            var btn = new Clickable(() =>
            {
                _store.Settings.WorkbenchTheme = item;
                _store.Touch();
                ApplyThemeVariant();
                RequestRebuild();
            })
            {
                Normal = selected ? Hue.Card : Colors.Transparent,
                Hover = selected ? Hue.Card : Hue.SurfaceHover,
                BorderBrush = (selected ? Hue.CardBorder : Colors.Transparent).B(),
                BorderThickness = new Thickness(selected ? 0.75 : 0),
                CornerRadius = new CornerRadius(7),
                Height = 27,
                Child = H(4, new Icon(item.Icon(), 10.5, (selected ? Hue.Text : Hue.Secondary).B(), 2.3),
                    T(item.Label(), 11, selected ? FontWeight.SemiBold : FontWeight.Medium, selected ? Hue.Text : Hue.Secondary))
                    .HA(HorizontalAlignment.Center),
            }.Tip(L("工作台外观：", "Workbench appearance: ") + item.Label());
            Grid.SetColumn(btn, i);
            g.Children.Add(btn);
        }
        return new Border
        {
            Background = Hue.Surface.B(),
            BorderBrush = Hue.Hairline.B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(3),
            Child = g,
        };
    }

    internal static ScrollViewer ScrollArea(Control content)
    {
        // 右侧窗口留白容纳滚动条，正文宽度不变。
        const int gutter = 20;
        content.Margin += new Thickness(0, 0, gutter, 0);
        return new ScrollViewer
        {
            Content = content,
            Margin = new Thickness(0, 0, -gutter, 0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
    }

    internal static object Metric(string icon, string label, object value, Color color, Action? action = null, bool active = false, string? tip = null)
    {
        var body = Row(9, RoundedCard(new Icon(icon, 15, color.B()), 18, color.WithAlpha(0.12), 9).W(34).Hgt(34),
            Fill(V(1, T(label, 11.5, FontWeight.Medium, Hue.Secondary).Tip(label),
                new Viewbox
                {
                    Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly,
                    HorizontalAlignment = HorizontalAlignment.Left, Height = 27,
                    Child = T($"{value}", 22, FontWeight.SemiBold),
                }).VA(VerticalAlignment.Center)));
        Border card = action == null ? new Border { Background = Hue.Card.B() } :
            new Clickable(action) { Normal = Hue.Card, Hover = Hue.SurfaceHover };
        card.Child = body;
        card.CornerRadius = new CornerRadius(14);
        card.Padding = new Thickness(12, 8);
        card.BorderBrush = (active ? color : Hue.CardBorder).B();
        card.BorderThickness = new Thickness(active ? 1.5 : 1);
        if (Hue.IsLight) card.BoxShadow = new BoxShadows(new BoxShadow { Blur = 10, OffsetY = 2, Color = Hue.CardShadow });
        if (!string.IsNullOrEmpty(tip)) card.Tip(tip);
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
        var units = L("数组作业按元素计数，列表中每个数组只占一行", "Array elements count separately, with one row per array in the list");
        return Row(12,
            Metric("bolt", L("运行中", "Running"), running, Hue.Mint, () => Toggle(JobsStatus.Running), filter.Status == JobsStatus.Running, units),
            Metric("hourglass", L("排队中", "Pending"), pending, Hue.Amber, () => Toggle(JobsStatus.Pending), filter.Status == JobsStatus.Pending, units),
            Metric("stack", L("数组作业", "Job Arrays"), arrays, Hue.Blue, () => Toggle(JobsStatus.Array), filter.Status == JobsStatus.Array, L("每个数组计为一个作业", "Each array counts as one job")),
            Metric("starFill", L("已关注", "Starred"), starred, Hue.Violet, () => change(filter with { StarredOnly = !filter.StarredOnly }), filter.StarredOnly));
    }

    Control Overview(List<(HostConfig Host, HostSnapshot Snap)> hosts)
    {
        var filter = new JobsFilter(Query: State.WorkbenchQuery, Status: _status, StarredOnly: _starredOnly);
        int doneToday = _engine.History.CompletedCount(hosts.Select(h => h.Host.Id), _today);
        var summary = Row(12,
            Metric("bolt", L("运行中", "Running"), hosts.Sum(h => h.Snap.RunningCount), Hue.Mint, () =>
            {
                Cards = true; _starredOnly = false;
                _status = _status == JobsStatus.Running ? JobsStatus.All : JobsStatus.Running;
                RequestRebuild();
            }, Cards && _status == JobsStatus.Running && !_starredOnly),
            Metric("hourglass", L("排队中", "Pending"), hosts.Sum(h => h.Snap.PendingCount), Hue.Amber, () =>
            {
                Cards = true; _starredOnly = false;
                _status = _status == JobsStatus.Pending ? JobsStatus.All : JobsStatus.Pending;
                RequestRebuild();
            }, Cards && _status == JobsStatus.Pending && !_starredOnly),
            Metric("checkCircle", L("今日完成", "Done Today"), doneToday, Hue.Blue, () =>
            {
                State.Jobs = new JobsFilter();
                State.JobsInitialHistory = true;
                State.ReturnPage = IslandPage.List;
                State.Page = new IslandPage(PageKind.Jobs);
            }, tip: L("按本机历史记录统计正常完成的任务", "Successful jobs recorded locally today")),
            Metric("starFill", L("已关注", "Starred"), hosts.Sum(h => h.Snap.Jobs.Count(j => _engine.IsStarred(h.Host.Id, j.Id))), Hue.Violet, () =>
            {
                Cards = true;
                _starredOnly = !_starredOnly;
                if (_starredOnly) _status = JobsStatus.All;
                RequestRebuild();
            }, Cards && _starredOnly));

        var cards = V(18);
        if (Cards && hosts.Count > 0)
        {
            var tiles = new UniformGrid { Columns = Math.Min(_columns, hosts.Count), Margin = new Thickness(-7) };
            foreach (var (host, snap) in hosts) tiles.Children.Add(ServerTile(host, snap).Margin(7, 7, 7, 7));
            cards.Children.Add(tiles);
            cards.Children.Add(JobQueue(hosts, filter));
        }
        else
        {
            var searchOnly = new JobsFilter(Query: State.WorkbenchQuery);
            foreach (var (host, snap) in hosts)
            {
                var visible = snap.Copy();
                visible.Jobs = snap.Jobs.Where(j => searchOnly.Matches(j, false, host.DisplayName)).ToList();
                if (visible.Jobs.Count > 0 || State.WorkbenchQuery.Length == 0) cards.Children.Add(_views.Card(host, visible));
            }
        }
        if (hosts.Count == 0) cards.Children.Add(_views.EmptyState());
        else if (cards.Children.Count == 0)
            cards.Children.Add(V(12, new PetView(PetMood.Idle, 36), T(L("没有匹配的任务", "No matching jobs"), 13, color: Hue.Secondary),
                PillButton(L("清除筛选", "Clear Filters"), Hue.Cyan, () => SelectMode(false))).HA(HorizontalAlignment.Center));
        cards.Margin = new Thickness(0, 0, 0, 10);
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

    // —— 升级版服务器卡片（彩色渐变顶条、柔光氛围、图标徽章、装饰水印、嵌入式仪表托盘与状态胶囊） ——

    Control ServerTile(HostConfig host, HostSnapshot snap)
    {
        var accent = host.Paused ? Hue.Tertiary
            : snap.Health.IsProblem ? Hue.For(snap.Health)
            : host.Kind switch { HostKind.Slurm => Hue.Mint, HostKind.Pbs => Hue.Violet, _ => Hue.Cyan };
        var accent2 = host.Paused ? Hue.Tertiary.WithAlpha(0.6)
            : snap.Health.Kind == HealthKind.Error ? Color.FromRgb(255, 56, 107)
            : snap.Health.Kind == HealthKind.NeedsLogin ? Color.FromRgb(255, 118, 36)
            : host.Kind switch { HostKind.Slurm => Hue.Cyan, HostKind.Pbs => Hue.Blue, _ => Hue.Mint };
        var hostIcon = host.Kind switch { HostKind.Slurm => "server", HostKind.Pbs => "stack", _ => "display" };
        var healthDot = host.Paused ? Hue.Tertiary : Hue.For(snap.Health);
        bool stale = host.Paused || snap.Health.IsProblem;
        var starred = _store.Settings.StarredJobs.Where(s => s.HostID == host.Id).Select(s => s.JobID).ToHashSet();

        LinearGradientBrush AccentGrad(double alpha) => new()
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
            GradientStops = { new GradientStop(accent.WithAlpha(alpha), 0), new GradientStop(accent2.WithAlpha(alpha), 1) },
        };

        var wash = new Border
        {
            IsHitTestVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(accent.WithAlpha(0.085), 0), new GradientStop(accent2.WithAlpha(0.03), 0.45), new GradientStop(Colors.Transparent, 1) },
            },
        };
        var watermark = new Icon(hostIcon, 52, accent.WithAlpha(0.055).B(), 1.3)
        {
            IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -2, -8, 0),
        };

        var accentBar = new Border { Height = 3.5, Background = AccentGrad(0.82) };
        var hoverActions = H(2,
            SmallIconButton("terminal", L("在终端中打开", "Open in Terminal"), () => Shell.OpenShellInTerminal(host)),
            SmallIconButton("refresh", L("刷新这台服务器", "Refresh this server"), () => _engine.Refresh(host.Id)));
        hoverActions.IsVisible = false;
        var chevron = new Icon("chevronRight", 11, Hue.Tertiary.B());

        var iconBadge = new Grid { Width = 28, Height = 28 };
        iconBadge.Children.Add(new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(8.5),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(accent.WithAlpha(0.20), 0), new GradientStop(accent2.WithAlpha(0.10), 1) },
            },
            BorderBrush = accent.WithAlpha(0.30).B(),
            BorderThickness = new Thickness(0.75),
            Child = new Icon(hostIcon, 12.5, accent.B(), 2.2) { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
        });
        iconBadge.Children.Add(new Border
        {
            Width = 8.5, Height = 8.5, CornerRadius = new CornerRadius(5),
            Background = healthDot.B(),
            BorderBrush = Hue.Card.B(), BorderThickness = new Thickness(1.6),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -2, -2),
        });

        var spinner = new MiniSpinner(11) { IsVisible = snap.IsRefreshing };
        RefreshScope.Register(() => spinner.IsVisible = _engine.Snapshots.GetValueOrDefault(host.Id)?.IsRefreshing == true);
        var header = Row(9,
            iconBadge,
            Fill(Row(6, T(host.DisplayName, 15.5, FontWeight.SemiBold).Middle(), KindBadge(host.Kind))),
            H(9, spinner, hoverActions, chevron)).Hgt(28);

        var telemetry = new Border
        {
            Background = Hue.Surface.B(),
            BorderBrush = Hue.Hairline.B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(11, 9),
            Child = TileTelemetry(host, snap).Hgt(54),
        };
        var focus = TileFocusJobs(host, snap, starred, stale).Hgt(46);

        Control? counts = snap.LastUpdate != null && host.WatchJobs
            ? H(6,
                stale ? T(L("上次", "Last"), 10.5, FontWeight.SemiBold, Hue.Secondary) : null,
                Capsule(H(3.5, new Icon("bolt", 8.5, (!stale && snap.RunningCount > 0 ? Hue.Mint : Hue.Secondary).B()),
                    T(L($"{snap.RunningCount} 运行", $"{snap.RunningCount} run"), 10.5, FontWeight.SemiBold, !stale && snap.RunningCount > 0 ? Hue.Mint : Hue.Secondary)),
                    !stale && snap.RunningCount > 0 ? Hue.Mint.WithAlpha(0.13) : Hue.Surface, 7, 2.5),
                Capsule(H(3.5, new Icon("hourglass", 8.5, (!stale && snap.PendingCount > 0 ? Hue.Amber : Hue.Secondary).B()),
                    T(L($"{snap.PendingCount} 排队", $"{snap.PendingCount} pend"), 10.5, FontWeight.SemiBold, !stale && snap.PendingCount > 0 ? Hue.Amber : Hue.Secondary)),
                    !stale && snap.PendingCount > 0 ? Hue.Amber.WithAlpha(0.13) : Hue.Surface, 7, 2.5))
            : null;
        var topDisk = host.ShowDisk ? snap.Disks.MaxBy(d => d.Fraction) : null;
        var footer = Row(6, counts, Spacer,
            topDisk != null && topDisk.Fraction >= 0.8 ? DiskChip(topDisk, snap.Disks) : null,
            snap.Warnings.Count > 0 ? new Icon("warning", 10.5, Hue.Amber.B()).Tip(string.Join("\n", snap.Warnings)) : null,
            snap.Latency is double latency ? T($"{(int)(latency * 1000)}ms", 10.5, FontWeight.Medium, Hue.Tertiary)
                .Tip(L("本次查询耗时（含 SSH 往返）", "Query time including the SSH round trip")) : null,
            snap.LastUpdate is DateTime updated ? LiveT(() => Format.Relative(updated), 10.5, FontWeight.Medium, Hue.Tertiary)
                .Tip(L("上次刷新 ", "Last refresh ") + updated.ToString("G")) : null).Hgt(20);

        var inner = V(12, header, telemetry, focus, footer).Margin(16, 14, 16, 14);
        var layer = new Grid();
        layer.Children.Add(wash);
        layer.Children.Add(watermark);
        layer.Children.Add(V(0, accentBar, inner));

        var tertColor = Hue.Tertiary;
        var borderColor = Hue.CardBorder;
        var tile = new Clickable(() => SelectMode(false, host.Id))
        {
            Child = layer,
            Normal = Hue.Card, Hover = Hue.Card,
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(1),
            BorderBrush = borderColor.B(),
            ClipToBounds = true,
        };
        if (Hue.IsLight) tile.BoxShadow = new BoxShadows(new BoxShadow { Blur = 12, OffsetY = 2, Color = Hue.CardShadow });
        tile.HoverChanged = h =>
        {
            hoverActions.IsVisible = h;
            accentBar.Background = AccentGrad(h ? 1.0 : 0.82);
            tile.BorderBrush = h ? AccentGrad(0.6) : borderColor.B();
            chevron.Brush = (h ? accent : tertColor).B();
            chevron.InvalidateVisual();
        };
        return tile;
    }

    Control TileTelemetry(HostConfig host, HostSnapshot snap)
    {
        if (host.Paused)
            return Row(8, new Icon("pause", 13, Hue.Secondary.B()),
                Fill(T(L("自动刷新已暂停", "Auto refresh paused"), 12.5, FontWeight.Medium, Hue.Secondary)),
                PillButton(L("恢复", "Resume"), Hue.Mint, () => _engine.SetPaused(host.Id, false)));
        if (snap.Health.Kind == HealthKind.NeedsLogin)
        {
            var msg = string.IsNullOrEmpty(snap.Health.Message) ? L("需要登录", "Login required") : snap.Health.Message;
            return Row(8, new Icon("key", 13, Hue.Amber.B()),
                Fill(T(msg, 12, FontWeight.Medium, Hue.Amber)),
                _engine.LoggingIn.Contains(host.Id) ? new MiniSpinner(12)
                    : PillButton(L("登录…", "Log In…"), Hue.Amber, () => _ = _engine.Login(host, _prompter)));
        }
        if (snap.Health.IsProblem)
        {
            var msg = string.IsNullOrEmpty(snap.Health.Message) ? L("连接异常", "Connection failed") : snap.Health.Message;
            return Row(8, new Icon("wifiAlert", 13, Hue.Coral.B()),
                Fill(T(msg, 12, FontWeight.Medium, Hue.Coral)),
                PillButton(L("重试", "Retry"), Hue.Coral, () => _engine.Refresh(host.Id)));
        }
        if (snap.LastUpdate == null)
            return H(8, new MiniSpinner(12), T(L("正在连接…", "Connecting…"), 12.5, color: Hue.Secondary));

        var m = snap.Metrics;
        bool showGpus = host.ShowGPU && snap.Gpus.Count > 0;
        var items = new List<object>();
        void CompactGauge(string title, string value, string sub, double fraction, Color tint) =>
            items.Add(Fill(V(4,
                Row(4, T(title, 10.5, FontWeight.SemiBold, Hue.Secondary), Spacer,
                    sub.Length > 0 ? T(sub, 9.5, color: Hue.Tertiary) : null),
                T(value, 18, FontWeight.SemiBold),
                new SlimBar { Fraction = Math.Clamp(fraction, 0, 1), Fill = tint.B(), BarHeight = 4.5 })));

        if (host.ShowCPU && m.CpuPercent is double cpu)
            CompactGauge("CPU", $"{(int)Math.Round(cpu)}%", m.Cores is { } c ? L($"{c}核", $"{c}c") : "", cpu / 100, Hue.Load(cpu / 100));
        if (host.ShowMemory && m.MemoryFraction is double mem)
        {
            var sub = m.MemoryTotal is { } tot ? $"{Format.Bytes(m.MemoryUsed ?? 0).TrimEnd('B')}/{Format.Bytes(tot)}" : "";
            CompactGauge(L("内存", "MEM"), Format.Percent(mem), sub, mem, Hue.Load(mem));
        }
        if (showGpus)
        {
            if (snap.Gpus.Count == 1)
            {
                var g = snap.Gpus[0];
                CompactGauge("GPU", $"{(int)Math.Round(g.Utilization)}%",
                    $"{g.MemoryUsedMB / 1024:0}/{g.MemoryTotalMB / 1024:0}G", g.Utilization / 100, Hue.Mint);
            }
            else
            {
                items.Add(Fill(GpuArrayGauge(snap.Gpus)));
            }
        }
        else if (host.ShowDisk && snap.Disks.MaxBy(d => d.Fraction) is { } disk)
        {
            CompactGauge(L("磁盘", "Disk"), Format.Percent(disk.Fraction), disk.Mount, disk.Fraction,
                disk.Fraction >= 0.8 ? Hue.Amber : Hue.Blue);
        }
        return items.Count > 0 ? Row(14, items.ToArray()) : new Control();
    }

    static Control GpuArrayGauge(List<GPUStat> gpus)
    {
        int busy = gpus.Count(g => g.Utilization > 5 || g.MemoryFraction > 0.1);
        var bars = H(3.5);
        foreach (var g in gpus.Take(8))
        {
            bars.Children.Add(new GpuCell { Gpu = g, Width = 12, Height = 28 }
                .Tip($"GPU {g.Index} · {GPUStat.ShortName(g.Name)}\n{(int)g.Utilization}% · {(int)(g.MemoryUsedMB / 1024)}/{(int)(g.MemoryTotalMB / 1024)} GB"));
        }
        return V(4,
            Row(4, T($"GPU ×{gpus.Count}", 10.5, FontWeight.SemiBold, Hue.Secondary), Spacer,
                T(L($"{busy} 忙", $"{busy} busy"), 10, FontWeight.SemiBold, busy == gpus.Count ? Hue.Amber : Hue.Mint)),
            bars);
    }

    Control TileFocusJobs(HostConfig host, HostSnapshot snap, HashSet<string> starred, bool stale)
    {
        var jobs = snap.Jobs
            .OrderByDescending(j => starred.Contains(j.Id))
            .ThenByDescending(j => j.State == JobState.Running)
            .ThenByDescending(j => j.HasRealProgress)
            .ThenByDescending(j => j.Fraction ?? 0)
            .Take(2)
            .ToList();

        if (!host.WatchJobs || jobs.Count == 0)
        {
            bool idleOk = host.WatchJobs && !stale && snap.LastUpdate != null;
            if (idleOk)
                return Capsule(H(6, new Icon("checkCircle", 11.5, Hue.Mint.B()),
                    T(L("当前空闲，暂无运行中的任务", "Idle · no active jobs"), 11.5, FontWeight.Medium, Hue.Mint)),
                    Hue.Mint.WithAlpha(0.10), 9, 4).HA(HorizontalAlignment.Left).VA(VerticalAlignment.Top).Margin(0, 4, 0, 0);
            var (icon, text) = !host.WatchJobs ? ("eye", L("未开启任务监控", "Job monitoring is off"))
                : stale ? ("clock", L("暂无最新任务数据", "No current job data"))
                : ("clock", L("等待首次同步…", "Waiting for first sync…"));
            return H(6, new Icon(icon, 11.5, Hue.Secondary.B()), T(text, 11.5, FontWeight.Medium, Hue.Secondary)).Margin(0, 4, 0, 0).VA(VerticalAlignment.Top);
        }

        var col = V(snap.Jobs.Count > jobs.Count ? 3 : 6);
        foreach (var job in jobs)
        {
            var captured = job;
            Control dot = starred.Contains(captured.Id)
                ? new Icon("starFill", 9, Hue.Amber.B())
                : new Border { Width = 5.5, Height = 5.5, CornerRadius = new CornerRadius(3), Background = Hue.For(captured.State).B() };

            Control? right = null;
            if (captured.Array is { } arr)
                right = H(5, new ArrayBar { Array = arr, BarHeight = 4, Width = 44 },
                    T($"{arr.Done + arr.Failed}/{arr.Total}", 10.5, FontWeight.SemiBold, Hue.Secondary));
            else if (captured.Progress is { } p)
                right = H(5, new SlimBar { Fraction = Math.Clamp(p, 0, 1), BarHeight = 4, Width = 46 },
                    T(Format.Percent(p), 10.5, FontWeight.SemiBold, Hue.Mint),
                    !stale && captured.Eta is > 0 ? T(Format.ShortDuration(captured.Eta.Value), 10, color: Hue.Tertiary) : null);
            else if (captured.State == JobState.Pending)
                right = T(L("排队中", "Pending"), 10.5, FontWeight.Medium, Hue.Amber);
            else if (captured.Elapsed is { } el)
                right = T(Format.Duration(el), 10.5, color: Hue.Secondary);

            col.Children.Add(new Clickable(() =>
            {
                State.PinnedJob = captured;
                State.ReturnPage = null;
                State.Page = new IslandPage(PageKind.Job, host.Id, captured.Id);
            })
            {
                Normal = Colors.Transparent, Hover = Hue.SurfaceHover,
                CornerRadius = new CornerRadius(5), Padding = new Thickness(2, 1),
                Child = Row(7, new Border { Width = 12, Child = dot.HA(HorizontalAlignment.Center).VA(VerticalAlignment.Center) },
                    Fill(T(captured.Name, 11.5, FontWeight.Medium).Middle()), right),
            }.Op(stale ? 0.55 : 1));
        }
        if (snap.Jobs.Count > jobs.Count)
            col.Children.Add(T(L($"还有 {snap.Jobs.Count - jobs.Count} 个任务…", $"+{snap.Jobs.Count - jobs.Count} more jobs…"), 10.5, color: Hue.Tertiary));
        return col.VA(VerticalAlignment.Top);
    }

    Control JobQueue(List<(HostConfig Host, HostSnapshot Snap)> hosts, JobsFilter filter)
    {
        var jobs = hosts.SelectMany(pair => pair.Snap.Jobs
            .Where(j => filter.Matches(j, _engine.IsStarred(pair.Host.Id, j.Id), pair.Host.DisplayName))
            .Select(j => (pair.Host, pair.Snap, Job: j, Starred: _engine.IsStarred(pair.Host.Id, j.Id))))
            .OrderByDescending(row => row.Starred).ToList();
        var filters = H(3);
        foreach (var status in Enum.GetValues<JobsStatus>())
        {
            string label = status switch
            {
                JobsStatus.All => L("全部", "All"),
                JobsStatus.Running => L("运行中", "Running"),
                JobsStatus.Pending => L("排队中", "Pending"),
                _ => L("数组", "Arrays"),
            };
            var captured = status;
            filters.Children.Add(new Clickable(() => { _status = captured; RequestRebuild(); })
            {
                Normal = status == _status ? Hue.SurfaceStrong : Colors.Transparent, Hover = Hue.SurfaceHover,
                CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 5),
                Child = T(label, 12, FontWeight.Medium, status == _status ? Hue.Text : Hue.Secondary),
            });
        }
        Control? starChip = _starredOnly ? new Clickable(() => { _starredOnly = false; RequestRebuild(); })
        {
            Normal = Hue.Amber.WithAlpha(0.15), Hover = Hue.Amber.WithAlpha(0.24),
            CornerRadius = new CornerRadius(100), Padding = new Thickness(8, 3),
            Child = H(4, new Icon("starFill", 9.5, Hue.Amber.B()), T(L("仅关注", "Starred"), 11, FontWeight.SemiBold, Hue.Amber), new Icon("xmark", 8.5, Hue.Amber.B(), 2.8)),
        } : null;

        var title = Row(10, T(L("任务队列", "Job Queue"), 15.5, FontWeight.SemiBold), T($"{jobs.Count}", 12.5, FontWeight.Medium, Hue.Secondary),
            starChip, Spacer, RoundedCard(filters, 8, Hue.Surface, 2));
        bool wide = State.WideWorkbench;
        var table = V(0, title.Margin(0, 0, 0, 9), Row(12, wide ? T(L("服务器", "Server"), 11, color: Hue.Secondary).W(104) : null,
            Fill(HostCardView.WorkbenchHeader())));
        if (jobs.Count == 0) table.Children.Add(T(filter.Query.Length == 0 && _status == JobsStatus.All && !_starredOnly
            ? L("暂无任务", "No jobs") : L("没有匹配的任务", "No matching jobs"), 13, color: Hue.Secondary).Hgt(72).HA(HorizontalAlignment.Center));
        foreach (var (host, snap, job, starred) in jobs)
        {
            bool stale = host.Paused || snap.Health.IsProblem;
            var server = new Clickable(() => SelectMode(false, host.Id))
            {
                Child = T(host.DisplayName, 12, FontWeight.Medium, Hue.Secondary).Middle(),
                CornerRadius = new CornerRadius(5),
            }.Tip(host.DisplayName);
            var row = HostCardView.JobRowButton(job, host.Kind, stale ? null : snap.LastUpdate, () =>
            {
                State.PinnedJob = job;
                State.ReturnPage = null;
                State.Page = new IslandPage(PageKind.Job, host.Id, job.Id);
            }, State, starred, () => _engine.ToggleStar(host.Id, job)).Hgt(50);
            table.Children.Add(new Border { Height = 1, Background = Hue.Hairline.B() });
            Control entry = wide ? Row(12, server.W(104), Fill(row)) : V(0, server.Margin(0, 8, 0, 0), row);
            table.Children.Add(entry.Op(stale ? 0.55 : 1));
        }
        return WorkbenchPanel(table, 16, 18);
    }
}
