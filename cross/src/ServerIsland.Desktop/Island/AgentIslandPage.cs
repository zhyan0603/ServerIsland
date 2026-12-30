using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ServerIsland.Core;
using ServerIsland.Desktop.Platform;
using ServerIsland.Desktop.Ui;
using static ServerIsland.Core.Lang;
using static ServerIsland.Desktop.Ui.Kit;

namespace ServerIsland.Desktop.Island;

/// AgentIsland 的主面板（对应 Swift 版 AgentIslandPage）：展示本机（CC Switch / 直读日志）与远端服务器的 Token 用量与会话状态。
public sealed partial class IslandPages
{
    enum UsageSourceKind { All, Local, Host }
    readonly record struct UsageSource(UsageSourceKind Kind, Guid HostId = default)
    {
        public static readonly UsageSource All = new(UsageSourceKind.All);
        public static readonly UsageSource Local = new(UsageSourceKind.Local);
        public static UsageSource Host(Guid id) => new(UsageSourceKind.Host, id);
    }

    enum AgentBreakdown { ByTool, BySource }
    enum AgentUsageRange { Today, Week, Month }
    enum AgentChartMode { Days7, Hours24 }
    enum AgentSessionFilter { All, Attention, Error, Working }

    JsonObject? _agentUsage;
    Dictionary<string, AIUsage.ModelPrice>? _agentModelPrices;
    readonly HashSet<string> _expandedAgentPlans = new(StringComparer.Ordinal);
    DateTime _agentUsageReadAt = DateTime.MinValue;
    bool _agentUsageReading;
    UsageSource _selectedSource = UsageSource.All;
    AgentUsageRange _range = AgentUsageRange.Today;
    int? _selectedDay;
    AgentChartMode _chartMode = AgentChartMode.Days7;
    string? _selectedTool;
    string? _selectedModel;
    bool _showAllAgentModels, _showCompleted;
    AgentBreakdown _breakdown = AgentBreakdown.ByTool;
    AgentSessionFilter _sessionStatus = AgentSessionFilter.All;
    UsageSource _sessionSource = UsageSource.All;
    string? _sessionTool;
    Vector _usageOffset, _sessionsOffset;

    public IReadOnlyList<AgentSession> AgentSessions => engine.AllAgentSessions;
    public bool IsAgentUsageReading => _agentUsageReading;
    public DateTime? AgentUsageLastUpdated => _agentUsageReadAt == DateTime.MinValue ? engine.CurrentLocalAgentUsage.UpdatedAt : _agentUsageReadAt;

    public async void RefreshAgentUsage(bool force = false)
    {
        if (engine.Demo || Preview.PreviewRenderer.Active || _agentUsageReading) return;
        if (_agentUsageReadAt != DateTime.MinValue && _agentUsageReadAt.ToLocalTime().Date != DateTime.Today)
        {
            _agentUsage = null;
            _agentUsageReadAt = DateTime.MinValue;
        }
        var cached = engine.CurrentLocalAgentUsage;
        if (!force && cached.HasDashboard && cached.Snapshot != null && cached.UpdatedAt is { } uAt && DateTime.UtcNow - uAt < TimeSpan.FromSeconds(175))
        {
            if (!ReferenceEquals(_agentUsage, cached.Snapshot))
            {
                _agentUsage = cached.Snapshot;
                _agentModelPrices = cached.Prices;
                _agentUsageReadAt = uAt;
            }
            return;
        }
        if (!force && DateTime.UtcNow - _agentUsageReadAt < TimeSpan.FromMinutes(3)) return;
        _agentUsageReading = true;
        try
        {
            var snap = await engine.RefreshLocalAgentUsageAsync(dashboard: true, force: force);
            _agentUsage = snap.Snapshot;
            _agentModelPrices = snap.Prices;
            _agentUsageReadAt = DateTime.UtcNow;
        }
        catch (Exception e)
        {
            DebugLog.Log("AI 用量：" + e.Message);
        }
        finally
        {
            _agentUsageReading = false;
            if (st.IsAgentMode && st.Hovering) st.RequestRebuild();
        }
    }

    public Control AgentsPage()
    {
        var cached = engine.CurrentLocalAgentUsage;
        if (_agentUsage == null && cached.HasDashboard && cached.Snapshot != null)
        {
            _agentUsage = cached.Snapshot;
            _agentModelPrices = cached.Prices;
            if (cached.UpdatedAt is { } uAt) _agentUsageReadAt = uAt;
        }
        RefreshAgentUsage();
        var sessions = AgentSessions.ToList();
        var remotes = engine.RemoteAgentHosts;
        var localData = engine.Demo || Preview.PreviewRenderer.Active ? DemoData.AgentUsage : _agentUsage;
        var activeSource = _selectedSource.Kind == UsageSourceKind.Host && remotes.All(r => r.Id != _selectedSource.HostId)
            ? UsageSource.All : _selectedSource;
        var activeSessionSource = _sessionSource.Kind == UsageSourceKind.Host && remotes.All(r => r.Id != _sessionSource.HostId)
            ? UsageSource.All : _sessionSource;
        var data = ActiveUsageData(activeSource, localData, remotes, _agentModelPrices);
        bool canMonth = activeSource.Kind != UsageSourceKind.Host && data?["month"] != null
            && data?["monthScope"]?.GetValue<string>() != "7d";
        var effectiveRange = _range == AgentUsageRange.Month && !canMonth ? AgentUsageRange.Week : _range;
        var sessionTools = sessions.Select(s => AIUsage.CanonicalTool(s.Tool))
            .Where(t => !string.IsNullOrEmpty(t)).Distinct(StringComparer.Ordinal)
            .OrderBy(DisplayLink.ToolName, StringComparer.Ordinal).ToList();
        var activeSessionTool = _sessionTool != null && sessionTools.Contains(_sessionTool) ? _sessionTool : null;

        var matching = MatchingSessions(sessions, remotes, activeSessionSource, activeSessionTool);
        Control PanelFor(bool showSessions)
        {
            var rows = new Grid { RowDefinitions = new RowDefinitions(st.Workbench ? "46,1,*" : "40,1,*") };
            var header = AgentHeader(data, remotes, activeSource, activeSessionSource, sessions,
                matching,
                canMonth, effectiveRange, sessionTools, activeSessionTool, showSessions);
            var divider = AgentDivider();
            var body = showSessions
                ? SessionsBody(matching, sessions.Count > 0, activeSessionSource != UsageSource.All || activeSessionTool != null)
                : UsageOrEmpty(data, localData, remotes, activeSource, effectiveRange);
            if (st.Workbench && body is ScrollViewer scroll)
            {
                // 刷新会重建面板，两个滚动区分别恢复原来的位置。
                var offset = showSessions ? _sessionsOffset : _usageOffset;
                scroll.ScrollChanged += (_, _) =>
                {
                    if (showSessions) _sessionsOffset = scroll.Offset;
                    else _usageOffset = scroll.Offset;
                };
                Avalonia.Threading.Dispatcher.UIThread.Post(() => scroll.Offset = offset, Avalonia.Threading.DispatcherPriority.Loaded);
            }
            Grid.SetRow(divider, 1);
            Grid.SetRow(body, 2);
            rows.Children.Add(header);
            rows.Children.Add(divider);
            rows.Children.Add(body);
            return st.Workbench ? WorkbenchPanel(rows, 16, 0) : RoundedCard(rows, 16, Hue.Card, 0);
        }
        if (!st.Workbench) return PanelFor(st.AgentSessionsTab);
        if (st.ExpandedAgentSessions is bool expanded) return PanelFor(expanded);
        var grid = new Grid { RowDefinitions = new RowDefinitions(data == null ? "134,14,*" : "13*,14,7*") };
        grid.RowDefinitions[0].MaxHeight = 380;
        var sessionPanel = PanelFor(true);
        Grid.SetRow(sessionPanel, 2);
        grid.Children.Add(PanelFor(false));
        grid.Children.Add(sessionPanel);
        return grid;
    }

    JsonObject? ActiveUsageData(UsageSource source, JsonObject? local, List<(Guid Id, string Name, RemoteAgentData Data)> remotes,
        IReadOnlyDictionary<string, AIUsage.ModelPrice>? prices) =>
        source.Kind switch
        {
            UsageSourceKind.Local => local,
            UsageSourceKind.Host => remotes.FirstOrDefault(r => r.Id == source.HostId) is { Data: not null } h
                ? engine.CachedRemoteSnapshot(h.Id, h.Data.Buckets, prices) : null,
            _ => AIUsage.MergedSnapshot(local, remotes.Select(r => engine.CachedRemoteSnapshot(r.Id, r.Data.Buckets, prices)).ToList()),
        };

    Control UsageOrEmpty(JsonObject? data, JsonObject? local, List<(Guid Id, string Name, RemoteAgentData Data)> remotes,
                         UsageSource activeSource, AgentUsageRange effectiveRange) => data != null
        ? UsageBody(data, local, remotes, activeSource, effectiveRange)
        : T(_agentUsageReading && remotes.Count == 0 ? L("正在读取用量…", "Loading usage…")
                : L("暂无用量数据（可在服务器设置中开启远端 AI Agent 采集）", "No usage data (enable Remote AI Agents in host settings)"),
            11.5, FontWeight.Medium, Hue.Secondary)
            .HA(HorizontalAlignment.Center).VA(VerticalAlignment.Center);

    static Control AgentDivider() => new Border { Height = 1, Background = Hue.Hairline.B() };
    static Control AgentVerticalDivider() => new Border { Width = 1, Background = Hue.Hairline.B(), VerticalAlignment = VerticalAlignment.Stretch };

    Control AgentHeader(JsonObject? data, List<(Guid Id, string Name, RemoteAgentData Data)> remotes,
                        UsageSource activeSource, UsageSource activeSessionSource,
                        List<AgentSession> sessions, List<AgentSession> matching,
                        bool canMonth, AgentUsageRange effectiveRange,
                        List<string> sessionTools, string? activeSessionTool, bool showSessions)
    {
        int waiting = sessions.Count(s => s.State == AgentState.Attention);
        int approvals = matching.Count(s => s.State == AgentState.Attention);
        int errors = matching.Count(s => s.State == AgentState.Error);
        int working = matching.Count(s => s.State == AgentState.Working);
        var tabs = new Border
        {
            CornerRadius = new CornerRadius(16),
            Background = Hue.W(0.05).B(),
            BorderBrush = Hue.Hairline.B(),
            BorderThickness = new Thickness(0.75),
            Padding = new Thickness(2.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = H(2,
                TabPill(L("用量", "Usage"), "chart", Hue.Cyan, null, Colors.Transparent, !st.AgentSessionsTab, () =>
                {
                    st.AgentSessionsTab = false; st.RequestRebuild();
                }),
                TabPill(L($"会话 {sessions.Count}", $"Sessions · {sessions.Count}"), waiting > 0 ? "warning" : "terminal",
                    waiting > 0 ? Hue.Amber : Hue.Violet, waiting > 0 ? $"{waiting}" : null, Hue.Amber, st.AgentSessionsTab, () =>
                {
                    st.AgentSessionsTab = true; st.RequestRebuild();
                })),
        };

        var right = H(4);
        if (!showSessions)
        {
            if (data != null)
                right.Children.Add(RangeSwitcher(canMonth, effectiveRange, remotes.Count > 0 && activeSource == UsageSource.All));
            if (remotes.Count > 0)
                right.Children.Add(SourceSwitcher(remotes, activeSource, sessions, next => { _selectedSource = next; st.RequestRebuild(); }));
        }
        else
        {
            foreach (var f in Enum.GetValues<AgentSessionFilter>())
            {
                if (f == AgentSessionFilter.Error && errors == 0 && _sessionStatus != AgentSessionFilter.Error) continue;
                var label = f switch
                {
                    AgentSessionFilter.All => L("全部", "All"),
                    AgentSessionFilter.Attention => L("待确认", "Needs You"),
                    AgentSessionFilter.Error => L("出错", "Error"),
                    _ => L("工作中", "Working"),
                };
                int badge = f == AgentSessionFilter.Attention ? approvals : f == AgentSessionFilter.Error ? errors : f == AgentSessionFilter.Working ? working : 0;
                var tint = f == AgentSessionFilter.Attention ? Hue.Amber : f == AgentSessionFilter.Error ? Hue.Coral : f == AgentSessionFilter.Working ? Hue.Mint : Hue.Cyan;
                var captured = f;
                right.Children.Add(SessionFilterPill(label, badge, tint, _sessionStatus == f, () => { _sessionStatus = captured; st.RequestRebuild(); }));
            }
            var compactMenus = !st.WideWorkbench && (errors > 0 || _sessionStatus == AgentSessionFilter.Error ||
                !st.Workbench && (IsEnglish || activeSessionTool != null || activeSessionSource != UsageSource.All));
            if (sessionTools.Count > 1 || activeSessionTool != null)
                right.Children.Add(SessionToolMenu(sessionTools, activeSessionTool, compactMenus));
            if (remotes.Count > 0)
                right.Children.Add(SessionSourceMenu(remotes, activeSessionSource, compactMenus));
        }

        if (!st.Workbench) return Row(8, tabs, Spacer, right).Margin(14, 0, 14, 0);
        var title = showSessions ? L($"会话 {matching.Count}", $"Sessions · {matching.Count}") : L("Token 用量", "Token Usage");
        var toggle = IconButton(st.ExpandedAgentSessions == null ? "external" : "layout",
            st.ExpandedAgentSessions == null ? L("放大此区域", "Expand Section") : L("显示用量与会话", "Show Both Sections"), () => {
                st.ExpandedAgentSessions = st.ExpandedAgentSessions == null ? showSessions : null;
                st.RequestRebuild();
            });
        return Row(8, T(title, 15, FontWeight.SemiBold), Spacer, right, toggle).Margin(14, 0, 14, 0);
    }

    static string RangeLabel(AgentUsageRange r) => r switch
    {
        AgentUsageRange.Today => L("今日", "Today"),
        AgentUsageRange.Week => L("7 天", "7d"),
        _ => L("30 天", "30d"),
    };

    Control RangeSwitcher(bool canMonth, AgentUsageRange active, bool hasRemotes)
    {
        AgentUsageRange[] items = canMonth
            ? [AgentUsageRange.Today, AgentUsageRange.Week, AgentUsageRange.Month]
            : [AgentUsageRange.Today, AgentUsageRange.Week];
        var h = H(2);
        foreach (var item in items)
        {
            var cap = item;
            bool selected = active == item;
            var label = RangeLabel(item);
            var btn = new Clickable(() => { _range = cap; _selectedDay = null; st.RequestRebuild(); })
            {
                Child = T(label, 10.5, selected ? FontWeight.SemiBold : FontWeight.Medium, selected ? Hue.Text : Hue.Secondary),
                Normal = selected ? Hue.W(0.11) : Colors.Transparent,
                Hover = selected ? Hue.W(0.14) : Hue.W(0.06),
                CornerRadius = new CornerRadius(100),
                Padding = new Thickness(7, 3),
            };
            btn.Tip(item == AgentUsageRange.Month && hasRemotes ? L("本机 30 天 + 远端近 7 天", "Local 30d + remote 7d")
                : L("按此时段汇总用量，趋势图单独切换", "Usage totals for this period. The chart has its own time scale."));
            h.Children.Add(btn);
        }
        return new Border
        {
            CornerRadius = new CornerRadius(16),
            Background = Hue.W(0.05).B(),
            BorderBrush = Hue.Hairline.B(),
            BorderThickness = new Thickness(0.75),
            Padding = new Thickness(2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = h,
        };
    }

    static Control TabPill(string title, string icon, Color iconColor, string? badge, Color badgeColor, bool selected, Action onClick)
    {
        var row = H(4,
            new Icon(icon, 10, (selected || badge != null ? iconColor : Hue.Tertiary).B(), 2.6),
            T(title, 11, selected ? FontWeight.SemiBold : FontWeight.Medium, selected ? Hue.Text : Hue.Secondary));
        if (badge != null)
        {
            row.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(100),
                Background = badgeColor.B(),
                Padding = new Thickness(4.5, 0.5),
                Child = T(badge, 9.5, FontWeight.Bold, Colors.Black),
            });
        }
        return new Clickable(onClick)
        {
            Child = row,
            Normal = selected ? Hue.W(0.11) : Colors.Transparent,
            Hover = selected ? Hue.W(0.14) : Hue.W(0.06),
            CornerRadius = new CornerRadius(100),
            Padding = new Thickness(8.5, 3.5),
        };
    }

    static (Color Color, string Help)? SourceStatusDot(UsageSource source, List<AgentSession> sessions,
        List<(Guid Id, string Name, RemoteAgentData Data)> remotes)
    {
        var matched = sessions.Where(s => source.Kind switch
        {
            UsageSourceKind.All => true,
            UsageSourceKind.Local => s.HostName.Length == 0,
            _ => s.HostID is Guid id ? id == source.HostId :
                 remotes.FirstOrDefault(r => r.Id == source.HostId).Name is { Length: > 0 } n && s.HostName == n,
        }).ToList();
        int attn = matched.Count(s => s.State == AgentState.Attention);
        int err = matched.Count(s => s.State == AgentState.Error);
        int work = matched.Count(s => s.State == AgentState.Working);
        if (attn > 0) return (Hue.Amber, L($"{attn} 个会话待确认", $"{attn} session(s) need attention"));
        if (err > 0) return (Hue.Coral, L($"{err} 个会话出错", $"{err} session(s) failed"));
        if (work > 0) return (Hue.Mint, L($"{work} 个会话工作中", $"{work} session(s) working"));
        return null;
    }

    static Control SourcePill(string title, string? icon, bool selected, Action onClick,
                              Color? tint = null, Color? dotColor = null, string? help = null)
    {
        var c = tint ?? Hue.Cyan;
        var h = H(3.5);
        if (icon != null) h.Children.Add(new Icon(icon, 8.5, (selected ? Hue.Text : Hue.Secondary).B(), 2.4));
        var label = T(title, 10.5, selected ? FontWeight.SemiBold : FontWeight.Medium, selected ? Hue.Text : Hue.Secondary).Middle();
        label.MaxWidth = 84;
        h.Children.Add(label);
        if (dotColor is { } dc)
            h.Children.Add(new Border { Width = 4.5, Height = 4.5, CornerRadius = new CornerRadius(2.5), Background = dc.B(), VerticalAlignment = VerticalAlignment.Center });
        var btn = new Clickable(onClick)
        {
            Child = h,
            Normal = selected ? c.WithAlpha(0.20) : Hue.W(0.045),
            Hover = selected ? c.WithAlpha(0.26) : Hue.W(0.09),
            BorderBrush = (selected ? c.WithAlpha(0.48) : Hue.W(0.06)).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(100),
            Padding = new Thickness(8, 3.5),
        };
        return btn.Tip(help != null ? $"{title} · {help}" : icon == null ? L("合并本机和远端用量", "Combined local and remote usage") : title);
    }

    static Control SessionFilterPill(string title, int badge, Color tint, bool selected, Action onClick)
    {
        var h = H(4, T(title, 10.5, selected ? FontWeight.SemiBold : FontWeight.Medium, selected ? Hue.Text : Hue.Secondary));
        if (badge > 0) h.Children.Add(T($"{badge}", 9.5, FontWeight.Bold, selected ? Hue.Text : tint));
        return new Clickable(onClick)
        {
            Child = h,
            Normal = selected ? tint.WithAlpha(0.20) : Hue.W(0.045),
            Hover = selected ? tint.WithAlpha(0.26) : Hue.W(0.09),
            BorderBrush = (selected ? tint.WithAlpha(0.48) : Hue.W(0.06)).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(100),
            Padding = new Thickness(8, 3.5),
        };
    }

    Control SourceSwitcher(List<(Guid Id, string Name, RemoteAgentData Data)> remotes, UsageSource active,
                           List<AgentSession> sessions, Action<UsageSource> onSelect)
    {
        int inline = st.WideWorkbench || remotes.Count == 1 ? 2 : 0;
        var localDot = SourceStatusDot(UsageSource.Local, sessions, remotes);
        var h = H(4,
            SourcePill(L("全部", "All"), null, active.Kind == UsageSourceKind.All, () => onSelect(UsageSource.All)),
            SourcePill(L("本机", "Local"), "laptop", active.Kind == UsageSourceKind.Local, () => onSelect(UsageSource.Local),
                dotColor: localDot?.Color, help: localDot?.Help));
        foreach (var r in remotes.Take(inline))
        {
            var id = r.Id;
            var hDot = SourceStatusDot(UsageSource.Host(id), sessions, remotes);
            h.Children.Add(SourcePill(r.Name, "server", active.Kind == UsageSourceKind.Host && active.HostId == id,
                () => onSelect(UsageSource.Host(id)), dotColor: hDot?.Color, help: hDot?.Help));
        }
        if (remotes.Count > inline)
        {
            var extraName = active.Kind == UsageSourceKind.Host
                ? remotes.Skip(inline).FirstOrDefault(r => r.Id == active.HostId).Name : null;
            bool act = !string.IsNullOrEmpty(extraName);
            var extraDots = remotes.Skip(inline).Select(r => SourceStatusDot(UsageSource.Host(r.Id), sessions, remotes)).Where(x => x != null).Select(x => x!.Value).ToList();
            Color? extraDot = extraDots.Any(x => x.Color == Hue.Amber) ? Hue.Amber
                : extraDots.Any(x => x.Color == Hue.Coral) ? Hue.Coral
                : extraDots.FirstOrDefault().Color;
            if (extraDots.Count == 0) extraDot = null;
            Clickable? b = null;
            var menuRow = H(3.5, new Icon("server", 8.5, (act ? Hue.Text : Hue.Secondary).B(), 2.4),
                T(extraName ?? L($"+{remotes.Count - inline} 台", $"+{remotes.Count - inline}"), 10.5, act ? FontWeight.SemiBold : FontWeight.Medium, act ? Hue.Text : Hue.Secondary));
            menuRow.Children[1].MaxWidth = 72;
            if (extraDot is { } ed)
                menuRow.Children.Add(new Border { Width = 4.5, Height = 4.5, CornerRadius = new CornerRadius(2.5), Background = ed.B(), VerticalAlignment = VerticalAlignment.Center });
            menuRow.Children.Add(new Icon("chevronDown", 7.5, (act ? Hue.Text : Hue.Secondary).B(), 3));
            b = new Clickable(() =>
            {
                var entries = remotes.Skip(inline).Select(r =>
                {
                    var id = r.Id;
                    return new Menus.Entry(r.Name, () => onSelect(UsageSource.Host(id)), active.Kind == UsageSourceKind.Host && active.HostId == id);
                }).ToList();
                Menus.Show(b!, entries, st);
            })
            {
                Child = menuRow,
                Normal = act ? Hue.Cyan.WithAlpha(0.20) : Hue.W(0.045),
                Hover = Hue.W(0.09),
                BorderBrush = (act ? Hue.Cyan.WithAlpha(0.48) : Hue.W(0.06)).B(),
                BorderThickness = new Thickness(0.75),
                CornerRadius = new CornerRadius(100),
                Padding = new Thickness(8, 3.5),
            };
            h.Children.Add(b.Tip(extraName ?? L("其他服务器", "Other servers")));
        }
        return h;
    }

    Control SessionToolMenu(List<string> tools, string? active, bool compact)
    {
        var title = active != null ? DisplayLink.ToolName(active) : L("全部工具", "All Tools");
        bool act = active != null;
        var c = act ? Hue.Cyan : Hue.Secondary;
        Clickable? b = null;
        b = new Clickable(() =>
        {
            var entries = new List<Menus.Entry>
            {
                new(L("全部工具", "All Tools"), () => { _sessionTool = null; st.RequestRebuild(); }, active == null),
                Menus.Sep,
            };
            foreach (var tool in tools)
            {
                var cap = tool;
                entries.Add(new(DisplayLink.ToolName(cap), () => { _sessionTool = cap; st.RequestRebuild(); }, active == cap));
            }
            Menus.Show(b!, entries, st);
        })
        {
            Child = H(3.5, new Icon("sliders", 8.5, c.B(), 2.4),
                compact ? null : T(title.Length > 12 ? title[..11] + "…" : title, 10.5, act ? FontWeight.SemiBold : FontWeight.Medium, c).Middle(),
                new Icon("chevronDown", 7.5, c.B(), 3)),
            Normal = act ? Hue.Cyan.WithAlpha(0.18) : Hue.W(0.045),
            Hover = Hue.W(0.09),
            BorderBrush = (act ? Hue.Cyan.WithAlpha(0.45) : Hue.W(0.06)).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(100),
            Padding = new Thickness(8, 3.5),
        };
        return b.Tip(L("会话工具 · ", "Session tool · ") + title);
    }

    Control SessionSourceMenu(List<(Guid Id, string Name, RemoteAgentData Data)> remotes, UsageSource active, bool compact)
    {
        var title = active.Kind switch
        {
            UsageSourceKind.Local => L("本机", "Local"),
            UsageSourceKind.Host => remotes.FirstOrDefault(r => r.Id == active.HostId).Name ?? L("全部来源", "All Sources"),
            _ => L("全部来源", "All Sources"),
        };
        bool act = active.Kind != UsageSourceKind.All;
        var c = act ? Hue.Cyan : Hue.Secondary;
        Clickable? b = null;
        b = new Clickable(() =>
        {
            var entries = new List<Menus.Entry>
            {
                new(L("全部来源", "All Sources"), () => { _sessionSource = UsageSource.All; st.RequestRebuild(); }, active.Kind == UsageSourceKind.All),
                new(L("本机", "Local"), () => { _sessionSource = UsageSource.Local; st.RequestRebuild(); }, active.Kind == UsageSourceKind.Local),
                Menus.Sep,
            };
            foreach (var r in remotes)
            {
                var id = r.Id;
                entries.Add(new(r.Name, () => { _sessionSource = UsageSource.Host(id); st.RequestRebuild(); }, active.Kind == UsageSourceKind.Host && active.HostId == id));
            }
            Menus.Show(b!, entries, st);
        })
        {
            Child = H(3.5, new Icon(active.Kind == UsageSourceKind.Local ? "laptop" : "server", 8.5, c.B(), 2.4),
                compact ? null : T(title.Length > 12 ? title[..11] + "…" : title, 10.5, act ? FontWeight.SemiBold : FontWeight.Medium, c).Middle(),
                new Icon("chevronDown", 7.5, c.B(), 3)),
            Normal = act ? Hue.Cyan.WithAlpha(0.18) : Hue.W(0.045),
            Hover = Hue.W(0.09),
            BorderBrush = (act ? Hue.Cyan.WithAlpha(0.45) : Hue.W(0.06)).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(100),
            Padding = new Thickness(8, 3.5),
        };
        return b.Tip(L("会话来源 · ", "Session source · ") + title);
    }

    // MARK: - 用量视图

    static Control AgentFilterPill(string label, string help, Action onClick) =>
        new Clickable(onClick)
        {
            CornerRadius = new CornerRadius(100), Padding = new Thickness(6, 1.5),
            Normal = Hue.Cyan.WithAlpha(0.15), Hover = Hue.Cyan.WithAlpha(0.24),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = H(3, T(label, 9, FontWeight.SemiBold, Hue.Cyan).Middle().W(74), new Icon("xmark", 7, Hue.Cyan.B(), 2.8)),
        }.Tip(help);

    Control UsageBody(JsonObject data, JsonObject? local, List<(Guid Id, string Name, RemoteAgentData Data)> remotes,
                      UsageSource activeSource, AgentUsageRange effectiveRange)
    {
        var view = ResolveUsage(data, effectiveRange, _selectedTool, _selectedModel);
        bool compact = st.ShortWorkbench && st.ExpandedAgentSessions == null;
        double padV = compact ? 8 : st.Workbench ? 10 : 12;
        double gap = compact ? 6 : st.Workbench ? 8 : 10;
        bool hasCostData = view.HasCost || view.Cost > 0;
        var avgCall = view.Calls > 0 ? Format.Tokens(view.Tokens / view.Calls) : "—";
        bool canHours = view.Hours.Length == 24;
        bool showHours = _chartMode == AgentChartMode.Hours24 && canHours;
        var rangeShort = RangeLabel(effectiveRange);

        var reqTip = view.Ttft > 0
            ? (view.Err > 0
                ? L($"失败 {view.Err} 次 · 首字平均 {view.Ttft} ms", $"{view.Err} failed · avg TTFT {view.Ttft} ms")
                : L($"首字平均延迟 {view.Ttft} ms", $"Avg TTFT {view.Ttft} ms"))
            : (view.Err > 0 ? L($"失败 {view.Err} 次", $"{view.Err} failed") : L("请求总数", "Total requests"));
        var costTip = view.PartialCost
            ? L("部分模型缺少单价（表内记为 —），仅统计已匹配价格的调用", "Some models lack pricing (shown as —); total covers matched models only")
            : effectiveRange switch
            {
                AgentUsageRange.Today => L("今日预估花费", "Estimated cost today"),
                AgentUsageRange.Week => L("近 7 天预估花费", "Estimated cost in 7 days"),
                _ => L("近 30 天预估花费", "Estimated cost in 30 days"),
            };

        Control secondTile = hasCostData
            ? AgentMetric(L("预估费用", "Est. Cost"), (view.PartialCost ? "~" : "") + $"${view.Cost:0.00}", Hue.Text, "dollar", Hue.Amber).Tip(costTip)
            : effectiveRange == AgentUsageRange.Today
                ? AgentMetric(L("近 7 天", "7d Total"), Format.Tokens(view.WeekTokens), Hue.Text, "calendar", Hue.Amber)
                : AgentMetric(L("日均 Token", "Daily Avg"), Format.Tokens(view.Tokens / (effectiveRange == AgentUsageRange.Month ? 30 : 7)), Hue.Text, "calendar", Hue.Amber);

        var speedTip = view.Ttft > 0
            ? L($"首字后生成速度（均值）· 首字延迟 {view.Ttft} ms", $"Generation speed after first token · avg TTFT {view.Ttft} ms")
            : L("有计时的流式请求中，输出 Token 除以首字后的总生成时间",
                "Output tokens divided by generation time after the first token, for timed streaming requests");
        Control fourthTile = view.Speed > 0
            ? AgentMetric(L("输出速度", "Speed"), $"{view.Speed} tok/s", Hue.Cyan, "chart", Hue.Cyan).Tip(speedTip)
            : AgentMetric(L("单次均值", "Avg / Call"), avgCall, view.Calls > 0 ? Hue.Cyan : Hue.Tertiary, "chart", Hue.Cyan)
                .Tip(L("每次调用平均消耗 Token", "Average tokens per call"));

        var metrics = V(6,
            Row(6, Fill(AgentMetric(L("请求", "Requests"), $"{view.Calls}", Hue.Text, "swap", Hue.Blue,
                badge: view.Err > 0 ? $"!{view.Err}" : null, badgeColor: Hue.Coral).Tip(reqTip)), Fill(secondTile)),
            Row(6, Fill(AgentMetric(L("缓存命中", "Cache Hit"), view.CacheText, Hue.Mint, "bolt", Hue.Mint)
                    .Tip(L("缓存读取 Token 占全部输入 Token 的比例", "Cache-read tokens as a share of input tokens"))),
                Fill(fourthTile)))
            .VA(VerticalAlignment.Center);

        bool roomy = st.WideWorkbench && !compact;
        var ringStack = V(4, TokenMixRing(view.Mix, view.Tokens, effectiveRange, roomy ? 100 : 88));
        if (view.ActiveTool != null || view.ActiveModel != null)
        {
            var pills = V(2.5);
            if (view.ActiveTool is { } activeTool)
                pills.Children.Add(AgentFilterPill(DisplayLink.ToolName(activeTool), L("点击显示全部工具", "Show all tools"), () => { _selectedTool = null; st.RequestRebuild(); }));
            if (view.ActiveModel is { } activeModel)
            {
                var mTitle = activeModel.Length == 0 ? L("未知模型", "Unknown Model") : activeModel;
                pills.Children.Add(AgentFilterPill(mTitle, L("点击显示全部模型", "Show all models"), () => { _selectedModel = null; st.RequestRebuild(); }));
            }
            ringStack.Children.Add(pills);
        }
        else if (effectiveRange == AgentUsageRange.Today && view.Days.Length == 7 && view.Days[5] > 0)
            ringStack.Children.Add(DayDeltaLabel(view.Days[6], view.Days[5]));

        var daily = (data["daily"] as JsonArray ?? []).OfType<JsonObject>().Where(r =>
            (view.ActiveTool == null || view.ActiveTool == r["app"]?.GetValue<string>()) &&
            (view.ActiveModel == null || view.ActiveModel == r["model"]?.GetValue<string>())).ToList();
        var leftCol = V(gap, Row(10, ringStack, Fill(metrics)), TokenLegend(view.Mix), AgentDivider());
        if (showHours || view.Days.Length == 7)
        {
            var dailyAvg = view.WeekTokens / 7;
            int peakH = 0; long peakV = 0;
            for (int h = 0; h < view.Hours.Length; h++) if (view.Hours[h] > peakV) { peakV = view.Hours[h]; peakH = h; }
            Control? subInfo = showHours
                ? (peakV > 0 ? T(L($"峰值 {peakH}时", $"peak {peakH}h"), 10, FontWeight.Medium, Hue.Tertiary) : null)
                : (dailyAvg > 0 ? T(L($"日均 {Format.Tokens(dailyAvg)}", $"avg {Format.Tokens(dailyAvg)}"), 10, FontWeight.Medium, Hue.Tertiary) : null);
            Control? toggle = canHours && view.Days.Length == 7 ? ChartToggle().Margin(0, 0, 4, 0) : null;
            leftCol.Children.Add(Row(6,
                T(showHours ? L("今日 24 小时", "Today Hourly") : L("近 7 天趋势", "7-Day Trend"), 11.5, FontWeight.SemiBold),
                subInfo, Spacer, toggle,
                T(Format.Tokens(showHours ? view.Hours.Sum() : view.WeekTokens), 11.5, FontWeight.SemiBold, Hue.Cyan)));
            double bars = compact ? 44 : roomy ? 72 : 68;
            leftCol.Children.Add(showHours ? Chart24h(view.Hours, bars) : Chart(view.Days, daily, bars));
        }
        if (effectiveRange == AgentUsageRange.Month && activeSource.Kind == UsageSourceKind.All && remotes.Count > 0)
            leftCol.Children.Add(T(L("本机 30 天 · 远端 7 天", "Local 30d · remote 7d"), 10, color: Hue.Secondary));
        if (view.PartialCost && hasCostData && view.Tokens > 0)
            leftCol.Children.Add(T(L("计价覆盖 ", "Pricing covers ") + Format.Percent(Math.Min(1, (double)CoveredTokens(view.Models) / view.Tokens))
                + L(" Token", " of tokens"), 10, color: Hue.Amber).HA(HorizontalAlignment.Center)
                .Tip(L("仅统计有单价的模型，实际费用可能更高", "The estimate only covers models with known prices")));
        leftCol.Margin(12, padV, 12, padV);

        var rightCol = V(gap, ModelSection(view.Models, view.ModelTotal, rangeShort, view.ActiveTool));
        if (view.Tools.Count > 0 || (remotes.Count > 0 && activeSource.Kind == UsageSourceKind.All))
        {
            rightCol.Children.Add(AgentDivider());
            bool canSwitch = remotes.Count > 0 && activeSource.Kind == UsageSourceKind.All;
            if (_breakdown == AgentBreakdown.BySource && canSwitch)
                rightCol.Children.Add(SourcesSection(SourceTotals(local, remotes, effectiveRange), view.OverallTotal, rangeShort, hasSwitch: true));
            else
                rightCol.Children.Add(ToolsSection(view.Tools, view.OverallTotal, rangeShort, canSwitch));
        }
        if (_selectedDay is int day && !showHours && daily.Count > 0)
        {
            var rows = daily.Where(r => r["day"]?.GetValue<int>() == day).ToList();
            rightCol = V(9, Row(6, T(DateTime.Today.AddDays(day - 6).ToString("MM/dd"), 11, color: Hue.Mint),
                T(DaySummary(rows), 11, color: Hue.Secondary), Spacer, new Clickable(() => { _selectedDay = null; st.RequestRebuild(); })
                    { Child = T(L("返回汇总", "Overview"), 11, color: Hue.Cyan) }));
            foreach (var key in new[] { "model", "app" })
            {
                rightCol.Children.Add(T(key == "app" ? L("工具", "Tools") : L("模型", "Models"), 11, color: Hue.Secondary));
                foreach (var group in rows.GroupBy(r => r[key]?.GetValue<string>() ?? "")
                    .Select(g => (Name: g.Key, Tokens: g.Sum(r => r["tokens"]?.GetValue<long>() ?? 0))).OrderByDescending(g => g.Tokens))
                    rightCol.Children.Add(Row(6, Fill(T(group.Name.Length == 0 ? "—" : key == "app" ? DisplayLink.ToolName(group.Name) : group.Name, 11)),
                        T(Format.Tokens(group.Tokens), 11, color: Hue.Cyan)));
            }
        }
        rightCol.Margin(12, padV, 12, padV);

        var cols = new Grid { ColumnDefinitions = new ColumnDefinitions(st.Workbench ? "42*,1,58*" : "284,1,*") };
        if (st.Workbench)
        {
            cols.ColumnDefinitions[0].MinWidth = 284;
            cols.ColumnDefinitions[0].MaxWidth = 480;
        }
        var div = AgentVerticalDivider();
        Grid.SetColumn(leftCol, 0);
        Grid.SetColumn(div, 1);
        Grid.SetColumn(rightCol, 2);
        cols.Children.Add(leftCol);
        cols.Children.Add(div);
        cols.Children.Add(rightCol);
        return Scroll(cols, indicators: st.Workbench);
    }

    Control ChartToggle() => H(4,
        new Clickable(() => { _chartMode = AgentChartMode.Days7; st.RequestRebuild(); })
        { Child = T(L("7 天", "7d"), 9.5, _chartMode == AgentChartMode.Days7 ? FontWeight.SemiBold : FontWeight.Medium, _chartMode == AgentChartMode.Days7 ? Hue.Cyan : Hue.Tertiary) }.Tip(L("近 7 天每日 Token 用量", "Daily token usage over the last 7 days")),
        T("·", 9.5, color: Hue.Tertiary),
        new Clickable(() => { _chartMode = AgentChartMode.Hours24; st.RequestRebuild(); })
        { Child = T(L("24h", "24h"), 9.5, _chartMode == AgentChartMode.Hours24 ? FontWeight.SemiBold : FontWeight.Medium, _chartMode == AgentChartMode.Hours24 ? Hue.Cyan : Hue.Tertiary) }.Tip(L("今日每小时 Token 用量", "Hourly token usage today")));

    Control ModelViewSwitch() => H(4,
        new Clickable(() => { st.AgentModelPerf = false; st.RequestRebuild(); })
        { Child = T(L("用量", "Usage"), 9.5, !st.AgentModelPerf ? FontWeight.SemiBold : FontWeight.Medium, !st.AgentModelPerf ? Hue.Cyan : Hue.Tertiary) }.Tip(L("按模型查看 Token 占比、请求数和费用", "Token share, requests and cost by model")),
        T("·", 9.5, color: Hue.Tertiary),
        new Clickable(() => { st.AgentModelPerf = true; st.RequestRebuild(); })
        { Child = T(L("性能", "Perf"), 9.5, st.AgentModelPerf ? FontWeight.SemiBold : FontWeight.Medium, st.AgentModelPerf ? Hue.Cyan : Hue.Tertiary) }.Tip(L("按模型查看缓存命中率与请求性能", "Cache hit rate and request performance by model")));

    static long CoveredTokens(JsonArray models) => models.OfType<JsonObject>().Sum(row =>
        row["covered"]?.GetValue<long>() ?? (row["cost"] != null ? row["tokens"]?.GetValue<long>() ?? 0 : 0));

    sealed record ResolvedUsage(long Tokens, long ModelTotal, long OverallTotal, int Calls, int Err, double Cost, bool HasCost, bool PartialCost, string CacheText, int Speed, int Ttft,
        long[] Mix, JsonArray Models, long[] Days, long[] Hours, long WeekTokens, double WeekCost,
        List<(string App, long Tokens, JsonObject? Window)> Tools, string? ActiveTool, string? ActiveModel);

    static List<(string App, long Tokens, JsonObject? Window)> ActiveTools(JsonObject? data, AgentUsageRange range)
    {
        var key = range == AgentUsageRange.Month ? "month" : range == AgentUsageRange.Week ? "week" : "today";
        return (data?["tools"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(row => (App: row["app"]?.GetValue<string>() ?? "",
                            Tokens: row[key]?["tokens"]?.GetValue<long>() ?? 0,
                            Window: row["window"] as JsonObject))
            .Where(row => row.App.Length > 0 && (row.Tokens > 0 || row.Window != null))
            .OrderByDescending(row => row.Tokens).ThenBy(row => row.App, StringComparer.Ordinal).ToList();
    }

    List<(UsageSource Source, string Label, long Tokens, Color Color)> SourceTotals(
        JsonObject? local, List<(Guid Id, string Name, RemoteAgentData Data)> remotes, AgentUsageRange range)
    {
        var localKey = range == AgentUsageRange.Month ? "month" : range == AgentUsageRange.Week ? "week" : "today";
        var remKey = range == AgentUsageRange.Today ? "today" : "week";
        var out_ = new List<(UsageSource Source, string Label, long Tokens, Color Color)>();
        if (local != null) out_.Add((UsageSource.Local, L("本机", "Local"), local[localKey]?["tokens"]?.GetValue<long>() ?? 0, Hue.Blue));
        Color[] palette = [Hue.Cyan, Hue.Mint, Hue.Violet, Hue.Amber];
        for (int i = 0; i < remotes.Count; i++)
        {
            var r = remotes[i];
            var tok = engine.CachedRemoteSnapshot(r.Id, r.Data.Buckets, _agentModelPrices)[remKey]?["tokens"]?.GetValue<long>() ?? 0;
            out_.Add((UsageSource.Host(r.Id), r.Name, tok, palette[i % palette.Length]));
        }
        return out_.OrderByDescending(x => x.Tokens).ThenBy(x => x.Label, StringComparer.Ordinal).ToList();
    }

    static string CachePercentText(int cacheVal, long[] mix)
    {
        if (mix.Length == 4)
        {
            long cacheable = mix[0] + mix[2] + mix[3];
            if (cacheable > 0)
                return cacheVal >= 0 ? $"{cacheVal / 10.0:0.0}%" : $"{mix[2] * 100.0 / cacheable:0.0}%";
        }
        else if (cacheVal >= 0)
        {
            return $"{cacheVal / 10.0:0.0}%";
        }
        return "—";
    }

    ResolvedUsage ResolveUsage(JsonObject data, AgentUsageRange range, string? toolFilter, string? modelFilter)
    {
        var toolsList = ActiveTools(data, range);
        var gWeek = data["week"] as JsonObject;
        var details = data["dashboard"] as JsonObject;
        var key = range == AgentUsageRange.Month ? "month" : range == AgentUsageRange.Week ? "week" : "today";
        var gp = data[key] as JsonObject ?? data["today"] as JsonObject;
        long overallTotal = gp?["tokens"]?.GetValue<long>() ?? 0;

        var matched = toolFilter != null
            ? (data["tools"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(r => r["app"]?.GetValue<string>() == toolFilter)
            : null;
        long baseTokens, baseWeekTokens;
        int baseCalls, baseErr, baseSpeed, baseTtft;
        double baseCost, baseWeekCost;
        bool baseHasCost, basePartial;
        string baseCache;
        long[] baseMix, baseDays, baseHours;
        JsonArray baseModels, baseWeekModels;
        var activeTool = matched?["app"]?.GetValue<string>();

        if (matched != null)
        {
            var p = matched[key] as JsonObject;
            var w = matched["week"] as JsonObject;
            baseMix = (p?["mix"] as JsonArray ?? []).Select(n => n?.GetValue<long>() ?? 0).ToArray();
            baseTokens = p?["tokens"]?.GetValue<long>() ?? 0;
            baseCalls = p?["calls"]?.GetValue<int>() ?? 0;
            baseErr = p?["err"]?.GetValue<int>() ?? 0;
            baseCost = p?["cost"]?.GetValue<double>() ?? 0;
            baseHasCost = (matched["hasCost"]?.GetValue<bool>() ?? false) || baseCost > 0;
            basePartial = (data["partialCost"]?.GetValue<bool>() ?? false) && !(matched["hasCost"]?.GetValue<bool>() ?? true);
            baseCache = CachePercentText(p?["cache"]?.GetValue<int>() ?? -1, baseMix);
            baseSpeed = p?["tps"]?.GetValue<int>() ?? 0;
            baseTtft = p?["ttft"]?.GetValue<int>() ?? 0;
            baseModels = range == AgentUsageRange.Today ? (matched["models"] as JsonArray ?? []) : (p?["models"] as JsonArray ?? []);
            baseDays = (matched["days"] as JsonArray ?? data["days"] as JsonArray ?? []).Select(n => n?.GetValue<long>() ?? 0).ToArray();
            baseHours = (matched["hours"] as JsonArray ?? []).Select(n => n?.GetValue<long>() ?? 0).ToArray();
            baseWeekTokens = w?["tokens"]?.GetValue<long>() ?? 0;
            baseWeekCost = w?["cost"]?.GetValue<double>() ?? 0;
            baseWeekModels = w?["models"] as JsonArray ?? [];
        }
        else
        {
            if (range == AgentUsageRange.Today)
                baseMix = (details?["mix"] as JsonArray ?? []).Select(node => node?.GetValue<long>() ?? 0).ToArray();
            else if (gp?["mix"] is JsonArray gm && gm.Count == 4)
                baseMix = gm.Select(n => n?.GetValue<long>() ?? 0).ToArray();
            else if (range == AgentUsageRange.Month && gp != null)
                baseMix = [gp["in"]?.GetValue<long>() ?? 0, gp["out"]?.GetValue<long>() ?? 0, gp["cr"]?.GetValue<long>() ?? 0, gp["cw"]?.GetValue<long>() ?? 0];
            else
                baseMix = [];
            baseTokens = overallTotal;
            baseCalls = gp?["calls"]?.GetValue<int>() ?? 0;
            baseErr = gp?["err"]?.GetValue<int>() ?? 0;
            baseCost = gp?["cost"]?.GetValue<double>() ?? 0;
            baseHasCost = (data["hasCost"]?.GetValue<bool>() ?? false) || baseCost > 0;
            basePartial = data["partialCost"]?.GetValue<bool>() ?? false;
            baseCache = CachePercentText(gp?["cache"]?.GetValue<int>() ?? -1, baseMix);
            baseSpeed = range == AgentUsageRange.Today ? (details?["tps"]?.GetValue<int>() ?? 0) : (gp?["tps"]?.GetValue<int>() ?? 0);
            baseTtft = gp?["ttft"]?.GetValue<int>() ?? 0;
            baseModels = range == AgentUsageRange.Today ? (details?["models"] as JsonArray ?? []) : (gp?["models"] as JsonArray ?? []);
            baseDays = (data["days"] as JsonArray ?? []).Select(n => n?.GetValue<long>() ?? 0).ToArray();
            baseHours = (data["hours"] as JsonArray ?? []).Select(n => n?.GetValue<long>() ?? 0).ToArray();
            baseWeekTokens = gWeek?["tokens"]?.GetValue<long>() ?? 0;
            baseWeekCost = gWeek?["cost"]?.GetValue<double>() ?? 0;
            baseWeekModels = gWeek?["models"] as JsonArray ?? [];
        }

        if (modelFilter != null && baseModels.OfType<JsonObject>()
                .FirstOrDefault(e => (e["model"]?.GetValue<string>() ?? "") == modelFilter) is { } me)
        {
            var mMix = (me["mix"] as JsonArray ?? []).Select(n => n?.GetValue<long>() ?? 0).ToArray();
            var mDays = (me["days"] as JsonArray)?.Select(n => n?.GetValue<long>() ?? 0).ToArray() ?? baseDays;
            var mHours = (me["hours"] as JsonArray)?.Select(n => n?.GetValue<long>() ?? 0).ToArray() ?? baseHours;
            var weekEntry = baseWeekModels.OfType<JsonObject>().FirstOrDefault(e => (e["model"]?.GetValue<string>() ?? "") == modelFilter);
            long mWeekTok = weekEntry?["tokens"]?.GetValue<long>()
                ?? ((me["days"] as JsonArray)?.Sum(n => n?.GetValue<long>() ?? 0))
                ?? (me["tokens"]?.GetValue<long>() ?? 0);
            return new ResolvedUsage(
                me["tokens"]?.GetValue<long>() ?? 0, baseTokens, overallTotal,
                me["calls"]?.GetValue<int>() ?? 0, me["err"]?.GetValue<int>() ?? 0,
                me["cost"]?.GetValue<double>() ?? 0, me["cost"] != null, false,
                CachePercentText(me["cache"]?.GetValue<int>() ?? -1, mMix),
                me["tps"]?.GetValue<int>() ?? 0, me["ttft"]?.GetValue<int>() ?? 0,
                mMix, baseModels, mDays, mHours, mWeekTok, weekEntry?["cost"]?.GetValue<double>() ?? 0,
                toolsList, activeTool, modelFilter);
        }

        var known = CoveredTokens(baseModels);
        baseHasCost = known > 0 || (baseTokens == 0 && baseHasCost);
        basePartial = baseModels.Count == 0 ? basePartial : known < baseTokens;
        return new ResolvedUsage(baseTokens, baseTokens, overallTotal, baseCalls, baseErr, baseCost, baseHasCost, basePartial,
            baseCache, baseSpeed, baseTtft, baseMix, baseModels, baseDays, baseHours, baseWeekTokens, baseWeekCost, toolsList, activeTool, null);
    }

    Control ModelSection(JsonArray models, long total, string rangeLabel, string? activeTool)
    {
        const int limit = 5;
        var items = models.OfType<JsonObject>().ToList();
        int hidden = Math.Max(0, items.Count - limit);
        var visible = _showAllAgentModels ? items : items.Take(limit).ToList();
        bool hasAnyCost = visible.Any(e => e["cost"] != null);
        bool hasTiming = items.Any(e => (e["tps"]?.GetValue<int>() ?? 0) > 0 || (e["ttft"]?.GetValue<int>() ?? 0) > 0);

        Control? expand = hidden > 0 ? new Clickable(() => { _showAllAgentModels = !_showAllAgentModels; st.RequestRebuild(); })
        {
            Child = H(3, T(_showAllAgentModels ? L("收起", "Less") : L($"展开 +{hidden}", $"+{hidden} more"), 10, FontWeight.SemiBold, Hue.Cyan),
                new Icon(_showAllAgentModels ? "chevronUp" : "chevronDown", 8.5, Hue.Cyan.B(), 2.8)),
        } : null;

        var prefix = activeTool != null ? $"{DisplayLink.ToolName(activeTool)} · " : "";
        var table = V(st.ShortWorkbench ? 3 : 5, Row(6, Fill(T(prefix + L($"{rangeLabel}按模型", $"By Model · {rangeLabel}"), 11.5, FontWeight.SemiBold).Middle()),
            ModelViewSwitch(), expand));
        if (items.Count == 0)
        {
            table.Children.Add(T(L("暂无模型记录", "No model calls"), 11, color: Hue.Secondary).Margin(0, 6, 0, 6));
            return table;
        }
        if (st.AgentModelPerf)
        {
            table.Children.Add(ModelPerfRow(L("模型", "Model"), L("缓存", "Cache"),
                hasTiming ? L("速度", "Speed") : L("均耗", "Avg"),
                hasTiming ? L("首字", "TTFT") : L("请求", "Calls"),
                isHeader: true, col2Color: Hue.Tertiary, col3Color: Hue.Tertiary, selected: false).Margin(4.75, 0, 4.75, 0));
        }
        else
        {
            table.Children.Add(ModelRow(L("模型", "Model"), "Token", L("占比", "Share"), L("请求", "Calls"),
                hasAnyCost ? L("费用", "Cost") : null, hasAnyCost, null, selected: false).Margin(4.75, 0, 4.75, 0));
        }
        foreach (var entry in visible)
        {
            var rawName = entry["model"]?.GetValue<string>() ?? "";
            var displayName = rawName.Length == 0 ? L("未知模型", "Unknown Model") : rawName;
            long count = entry["tokens"]?.GetValue<long>() ?? 0;
            int calls = entry["calls"]?.GetValue<int>() ?? 0;
            int err = entry["err"]?.GetValue<int>() ?? 0;
            int tps = entry["tps"]?.GetValue<int>() ?? 0;
            int ttft = entry["ttft"]?.GetValue<int>() ?? 0;
            var mix = (entry["mix"] as JsonArray ?? []).Select(n => n?.GetValue<long>() ?? 0).ToArray();
            var cacheStr = CachePercentText(entry["cache"]?.GetValue<int>() ?? -1, mix);
            bool isSelected = _selectedModel == rawName;
            var capName = rawName;
            Control rowContent;
            if (st.AgentModelPerf)
            {
                var col2 = hasTiming ? (tps > 0 ? $"{tps} t/s" : "—") : (calls > 0 ? Format.Tokens(count / calls) : "—");
                var col3 = hasTiming ? (ttft > 0 ? (ttft >= 1000 ? $"{ttft / 1000.0:0.0}s" : $"{ttft}ms") : "—") : $"{calls}";
                var c2Col = hasTiming ? (tps > 0 ? Hue.Cyan : Hue.Tertiary) : Hue.Cyan;
                var c3Col = hasTiming ? (ttft > 0 ? Hue.Secondary : Hue.Tertiary) : (err > 0 ? Hue.Coral : Hue.Secondary);
                rowContent = ModelPerfRow(displayName, cacheStr, col2, col3, isHeader: false, col2Color: c2Col, col3Color: c3Col, selected: isSelected);
            }
            else
            {
                double? c = entry["cost"] is { } costNode ? costNode.GetValue<double>() : null;
                double share = (double)count / Math.Max(1, total);
                var costLabel = hasAnyCost
                    ? (c is not { } cv ? "—" : cv >= 0.01 ? $"${cv:0.00}" : cv > 0 ? "<$0.01" : "$0.00")
                    : null;
                rowContent = ModelRow(displayName, Format.Tokens(count), share is > 0 and < 0.01 ? "<1%" : $"{share:0%}",
                    $"{calls}", costLabel, hasAnyCost, share, selected: isSelected);
            }
            table.Children.Add(new Clickable(() => { _selectedModel = isSelected ? null : capName; st.RequestRebuild(); })
            {
                Child = rowContent,
                Normal = isSelected ? Hue.Cyan.WithAlpha(0.12) : Colors.Transparent,
                Hover = isSelected ? Hue.Cyan.WithAlpha(0.18) : Hue.W(0.06),
                BorderBrush = (isSelected ? Hue.Cyan.WithAlpha(0.35) : Colors.Transparent).B(),
                BorderThickness = new Thickness(0.75),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(4, 1.5),
            }.Tip(ModelRowTooltip(displayName, calls, err, count, mix, cacheStr, tps, ttft, isSelected)));
        }
        return table;
    }

    static string ModelRowTooltip(string name, int calls, int err, long count, long[] mix,
        string cache, int tps, int ttft, bool selected)
    {
        var lines = new List<string>();
        var head = name;
        if (calls > 0) head += $" · {calls} " + L("次调用", "calls");
        if (err > 0) head += " · " + L($"失败 {err} 次", $"{err} failed");
        lines.Add(head);
        if (mix.Length == 4 && mix.Sum() > 0)
        {
            var mp = new List<string>
            {
                L($"输入 {Format.Tokens(mix[0])}", $"In {Format.Tokens(mix[0])}"),
                L($"输出 {Format.Tokens(mix[1])}", $"Out {Format.Tokens(mix[1])}"),
                L($"缓存读 {Format.Tokens(mix[2])}", $"Cache {Format.Tokens(mix[2])}"),
            };
            if (mix[3] > 0) mp.Add(L($"缓存写 {Format.Tokens(mix[3])}", $"Write {Format.Tokens(mix[3])}"));
            lines.Add(string.Join(" · ", mp));
        }
        var perfParts = new List<string>();
        if (cache != "—") perfParts.Add(L($"缓存命中 {cache}", $"Cache {cache}"));
        if (tps > 0) perfParts.Add($"{tps} tok/s");
        if (ttft > 0) perfParts.Add($"TTFT {ttft} ms");
        if (calls > 0) perfParts.Add(L($"均耗 {Format.Tokens(count / calls)}/次", $"Avg {Format.Tokens(count / calls)}/call"));
        if (perfParts.Count > 0) lines.Add(string.Join(" · ", perfParts));
        lines.Add(selected ? L("点击取消模型筛选", "Click to clear model filter") : L("点击只看该模型", "Click to filter to this model"));
        return string.Join("\n", lines);
    }

    static Color ToolColor(string app) => app switch
    {
        "antigravity" => Hue.Mint,
        "claude" or "claude-desktop" => Hue.Violet,
        "opencode" => Hue.Amber,
        "dsh" => Hue.Blue,
        _ => Hue.Cyan,
    };

    Control BreakdownSwitch() => H(6,
        new Clickable(() => { _breakdown = AgentBreakdown.ByTool; st.RequestRebuild(); })
        { Child = T(L("工具", "Tool"), 9.5, _breakdown == AgentBreakdown.ByTool ? FontWeight.SemiBold : FontWeight.Medium, _breakdown == AgentBreakdown.ByTool ? Hue.Cyan : Hue.Tertiary) }.Tip(L("按工具统计 Token 用量", "Token usage by tool")),
        T("·", 9.5, color: Hue.Tertiary),
        new Clickable(() => { _breakdown = AgentBreakdown.BySource; st.RequestRebuild(); })
        { Child = T(L("来源", "Source"), 9.5, _breakdown == AgentBreakdown.BySource ? FontWeight.SemiBold : FontWeight.Medium, _breakdown == AgentBreakdown.BySource ? Hue.Cyan : Hue.Tertiary) }.Tip(L("按本机和各台服务器统计 Token 用量", "Token usage by computer")));

    Control ToolsSection(List<(string App, long Tokens, JsonObject? Window)> tools, long total, string rangeLabel, bool canSwitchSource)
    {
        var box = V(st.ShortWorkbench ? 3 : 6, Row(6, T(L($"{rangeLabel}按工具", $"By Tool · {rangeLabel}"), 11.5, FontWeight.SemiBold), Spacer, canSwitchSource ? BreakdownSwitch() : null));
        foreach (var (app, count, win) in tools.Take(6))
        {
            var capApp = app;
            var name = DisplayLink.ToolName(app);
            var color = ToolColor(app);
            bool isSelected = _selectedTool == app;
            var mainRow = Row(7, new Border { Width = 5.5, Height = 5.5, CornerRadius = new CornerRadius(3), Background = color.B(), VerticalAlignment = VerticalAlignment.Center },
                T(name, 10.5, isSelected ? FontWeight.SemiBold : FontWeight.Medium, isSelected ? Hue.Cyan : Hue.Text).W(96).Tip(name),
                Fill(AgentMeter((double)count / Math.Max(1, total), color.WithAlpha(0.85))),
                T(Format.Tokens(count), 10.5, isSelected ? FontWeight.SemiBold : FontWeight.Medium, isSelected ? Hue.Text : Hue.Secondary).MinW(44).HA(HorizontalAlignment.Right));
            Control content = mainRow;
            if (app == "claude" && win != null)
            {
                long resetTs = win["reset"]?.GetValue<long>() ?? 0;
                long wTok = win["tokens"]?.GetValue<long>() ?? 0;
                int leftSec = (int)(DateTimeOffset.FromUnixTimeSeconds(resetTs) - DateTimeOffset.UtcNow).TotalSeconds;
                if (wTok > 0 && leftSec > 0)
                {
                    int h = leftSec / 3600, m = (leftSec % 3600) / 60;
                    var leftStr = h > 0 ? $"{h}h{m}m" : $"{m}m";
                    var winStr = L($"5h {Format.Tokens(wTok)} · {leftStr}后重置", $"5h {Format.Tokens(wTok)} · {leftStr} left");
                    content = V(2, mainRow, T(winStr, 9, FontWeight.Medium, Hue.Violet.WithAlpha(0.9)).Margin(12.5, 0, 0, 0));
                }
            }
            box.Children.Add(new Clickable(() => { _selectedTool = isSelected ? null : capApp; st.RequestRebuild(); })
            {
                Child = content,
                Normal = isSelected ? Hue.Cyan.WithAlpha(0.12) : Colors.Transparent,
                Hover = isSelected ? Hue.Cyan.WithAlpha(0.18) : Hue.W(0.06),
                BorderBrush = (isSelected ? Hue.Cyan.WithAlpha(0.35) : Colors.Transparent).B(),
                BorderThickness = new Thickness(0.75),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(4, 2),
            }.Tip(isSelected ? L("点击取消工具筛选", "Clear tool filter") : L($"点击只看 {name}", $"Filter to {name}")));
        }
        return box;
    }

    Control SourcesSection(List<(UsageSource Source, string Label, long Tokens, Color Color)> sources, long total, string rangeLabel, bool hasSwitch)
    {
        var sessions = AgentSessions.ToList();
        var remotes = engine.RemoteAgentHosts;
        var box = V(6, Row(6, T(L($"{rangeLabel}按来源", $"By Source · {rangeLabel}"), 11.5, FontWeight.SemiBold), Spacer, hasSwitch ? BreakdownSwitch() : null));
        foreach (var item in sources.Take(4))
        {
            var cap = item.Source;
            var dot = SourceStatusDot(item.Source, sessions, remotes);
            var labelRow = H(4, T(item.Label, 10.5, FontWeight.Medium, Hue.Text).Middle());
            if (dot is { } d)
                labelRow.Children.Add(new Border { Width = 4.5, Height = 4.5, CornerRadius = new CornerRadius(2.5), Background = d.Color.B(), VerticalAlignment = VerticalAlignment.Center });
            var tip = dot is { } dd ? $"{L($"点击只看 {item.Label}", $"Filter to {item.Label}")} · {dd.Help}" : L($"点击只看 {item.Label}", $"Filter to {item.Label}");
            box.Children.Add(new Clickable(() => { _selectedSource = cap; st.RequestRebuild(); })
            {
                Child = Row(7, new Border { Width = 5.5, Height = 5.5, CornerRadius = new CornerRadius(3), Background = item.Color.B(), VerticalAlignment = VerticalAlignment.Center },
                    labelRow.W(96),
                    Fill(AgentMeter((double)item.Tokens / Math.Max(1, total), item.Color.WithAlpha(0.85))),
                    T(Format.Tokens(item.Tokens), 10.5, FontWeight.Medium, Hue.Secondary).MinW(42).HA(HorizontalAlignment.Right)),
            }.Tip(tip));
        }
        return box;
    }

    // MARK: - 会话视图

    List<AgentSession> MatchingSessions(List<AgentSession> sessions, List<(Guid Id, string Name, RemoteAgentData Data)> remotes,
                         UsageSource activeSessionSource, string? activeSessionTool)
    {
        return sessions.Where(s =>
        {
            if (st.WorkbenchQuery.Length > 0 &&
                !new[] { s.Title, s.Message, s.Plan.Now, s.Model, s.Cwd, s.HostName, DisplayLink.ToolName(s.Tool) }
                    .Any(x => x.Contains(st.WorkbenchQuery, StringComparison.OrdinalIgnoreCase))) return false;
            if (activeSessionTool != null && AIUsage.CanonicalTool(s.Tool) != activeSessionTool) return false;
            return activeSessionSource.Kind switch
            {
                UsageSourceKind.Local => s.HostName.Length == 0,
                UsageSourceKind.Host => s.HostID is Guid hostId ? hostId == activeSessionSource.HostId :
                    remotes.FirstOrDefault(r => r.Id == activeSessionSource.HostId).Name is { Length: > 0 } n && s.HostName == n,
                _ => true,
            };
        }).ToList();
    }

    Control SessionsBody(List<AgentSession> matching, bool hasSessions, bool hasFilters)
    {
        var filtered = matching.Where(s => _sessionStatus switch
        {
            AgentSessionFilter.Attention => s.State == AgentState.Attention,
            AgentSessionFilter.Error => s.State == AgentState.Error,
            AgentSessionFilter.Working => s.State == AgentState.Working,
            _ => true,
        }).ToList();
        var list = V(0);
        int completed = filtered.Count(s => s.State == AgentState.Done);
        bool fold = !st.Workbench && filtered.Count > 4 && completed > 0;
        if (fold) foreach (var session in filtered.Where(s => s.State != AgentState.Done))
        {
            list.Children.Add(SessionRow(session));
            list.Children.Add(AgentDivider());
        }
        if (fold) list.Children.Add(new Clickable(() => { _showCompleted = !_showCompleted; st.RequestRebuild(); }) {
            Child = T((_showCompleted ? "⌃ " : "⌄ ") + L($"已完成 {completed}", $"Completed {completed}"), 10.5, color: Hue.Secondary).Margin(0, 5, 0, 5)
        });
        foreach (var session in filtered.Where(s => !fold || (_showCompleted && s.State == AgentState.Done)))
        {
            if (list.Children.Count > 0) list.Children.Add(AgentDivider());
            list.Children.Add(SessionRow(session));
        }
        if (filtered.Count == 0)
        {
            var emptyCol = V(8, new PetView(PetMood.Idle, 31, role: PetRole.Agent).HA(HorizontalAlignment.Center),
                T(!hasSessions ? L("暂无会话", "No sessions yet") : L("没有匹配的会话", "No matching sessions"),
                    12, FontWeight.Medium, Hue.Secondary).HA(HorizontalAlignment.Center));
            if (hasSessions && (_sessionStatus != AgentSessionFilter.All || hasFilters))
            {
                emptyCol.Children.Add(new Clickable(() => { _sessionStatus = AgentSessionFilter.All; _sessionSource = UsageSource.All; _sessionTool = null; st.RequestRebuild(); })
                {
                    CornerRadius = new CornerRadius(100), Padding = new Thickness(10, 3.5), HorizontalAlignment = HorizontalAlignment.Center,
                    Normal = Hue.Cyan.WithAlpha(0.15), Hover = Hue.Cyan.WithAlpha(0.24),
                    Child = T(L("清除筛选", "Clear Filters"), 10.5, FontWeight.SemiBold, Hue.Cyan),
                });
            }
            var pad = st.Workbench ? 16 : 48;
            list.Children.Add(emptyCol.Margin(0, pad, 0, pad));
        }
        return Scroll(list.Margin(14, 0, 14, 0), indicators: true);
    }

    static (int Rank, string Label, Color Color) Status(AgentState state) => state switch
    {
        AgentState.Attention => (0, L("待确认", "Needs approval"), Hue.Amber),
        AgentState.Error => (1, L("出错", "Error"), Hue.Coral),
        AgentState.Working => (2, L("工作中", "Working"), Hue.Mint),
        _ => (3, L("已完成", "Done"), Hue.Blue),
    };

    Control SessionRow(AgentSession session)
    {
        var (_, label, color) = Status(session.State);
        var project = DisplayLink.Project(session.Cwd);
        var tool = DisplayLink.ToolName(session.Tool);
        var title = session.Title.Length > 0 ? session.Title : project.Length > 0 ? project : tool;
        bool hasPlan = session.Plan.Total > 0;
        var detail = hasPlan && session.Plan.Now.Length > 0 ? session.Plan.Now : session.Message;
        var resume = ResumeCommand(session);
        bool canOpenTerminal = session.Cwd.Length > 0 || session.HostName.Length > 0;

        var metaLeft = H(6);
        if (session.HostName.Length > 0)
        {
            var hostLabel = T(session.HostName, 9.5, FontWeight.SemiBold, Hue.Cyan).Middle();
            hostLabel.MaxWidth = 120;
            metaLeft.Children.Add(Capsule(H(3, new Icon("server", 8.5, Hue.Cyan.B(), 2.4), hostLabel),
                Hue.Cyan.WithAlpha(0.14), 5.5, 1.5).Tip(session.HostName));
        }
        metaLeft.Children.Add(T(tool, 10.5, FontWeight.Medium, Hue.Secondary));
        if (project.Length > 0)
        {
            var projectLabel = T(project, 9.5, FontWeight.Medium, Hue.Secondary).Middle();
            projectLabel.MaxWidth = st.WideWorkbench ? 300 : 130;
            metaLeft.Children.Add(Capsule(H(3, new Icon("folder", 8.5, Hue.Secondary.B(), 2.2), projectLabel),
                Hue.W(0.06), 5.5, 1.5).Tip(session.Cwd));
        }

        var metaRight = H(4, LiveT(() => Format.Relative(session.ChangedAt), 10.5, FontWeight.Medium, Hue.Tertiary)
                .Tip(L("最后活动 ", "Last activity ") + session.ChangedAt.ToString("G")),
            T("·", 10.5, color: Hue.Tertiary), T(label, 10.5, FontWeight.Medium, color));

        var titleRight = H(6);
        if (session.Model.Length > 0)
            titleRight.Children.Add(Capsule(T(session.Model.Length > 22 ? session.Model[..21] + "…" : session.Model, 9.5, color: Hue.Tertiary, mono: true),
                Hue.W(0.05), 5, 1).Tip(session.Model));
        if (session.Tokens > 0)
            titleRight.Children.Add(T(Format.Tokens(session.Tokens), 9.5, FontWeight.SemiBold, Hue.Secondary)
                .Tip(L($"本次会话累计 {session.Tokens:N0} Token", $"{session.Tokens:N0} tokens in this session")));
        if (resume != null)
            titleRight.Children.Add(CopyButton(resume, L($"复制恢复命令：{resume}", $"Copy resume command: {resume}")));
        else if (session.Cwd.Length > 0)
            titleRight.Children.Add(CopyButton(session.Cwd, L("复制工作目录", "Copy directory")));
        if (canOpenTerminal && session.State == AgentState.Attention)
            titleRight.Children.Add(new Clickable(() => OpenAgentInTerminal(session)) { Child = T(L("打开终端 ↗", "Terminal ↗"), 10.5, color: Hue.Amber) }
                .Tip(L("打开工作目录，不自动执行恢复命令", "Open the directory without running a resume command")));
        else if (canOpenTerminal)
            titleRight.Children.Add(SmallIconButton("terminal",
                session.HostName.Length == 0 ? L("在终端中打开目录", "Open directory in Terminal") : L("在终端中 ssh 到目录", "Open in Terminal (ssh)"),
                () => OpenAgentInTerminal(session)));

        var name = T(title, st.Workbench ? 14 : 12.5, FontWeight.SemiBold).Tip(title);
        if (st.ExpandedAgentSessions == true)
        {
            name.TextWrapping = TextWrapping.Wrap;
            name.MaxLines = 2;
        }
        var info = V(st.Workbench ? 5 : 4, Row(5, Fill(metaLeft), metaRight),
            Row(6, Fill(name), titleRight));
        if (detail.Length > 0 && detail != title)
        {
            var text = T(detail, st.Workbench ? 12 : 11, color: Hue.Secondary).Tip(detail);
            text.TextWrapping = TextWrapping.Wrap;
            text.MaxLines = st.ExpandedAgentSessions == true ? 3 : 2;
            info.Children.Add(text);
        }
        if (hasPlan)
        {
            var planItems = session.Plan.Items.Where(i => i.Status != "deleted").ToList();
            bool canExpand = planItems.Count > 0;
            bool isExpanded = _expandedAgentPlans.Contains(session.SessionKey);
            var barRow = Row(7,
                Fill(AgentMeter((double)session.Plan.Done / session.Plan.Total, Hue.Progress)),
                T($"{session.Plan.Done}/{session.Plan.Total}", 10, color: Hue.Secondary, mono: true),
                canExpand ? new Icon(isExpanded ? "chevronUp" : "chevronDown", 8.5, Hue.Tertiary.B(), 2.6) : null);
            if (canExpand)
            {
                info.Children.Add(new Clickable(() =>
                {
                    if (!_expandedAgentPlans.Remove(session.SessionKey))
                        _expandedAgentPlans.Add(session.SessionKey);
                    st.RequestRebuild();
                }) { Child = barRow, Normal = Colors.Transparent, Hover = Colors.Transparent, Padding = new Thickness(0) }
                    .Tip(isExpanded ? L("收起计划步骤", "Hide plan steps") : L("查看计划步骤", "Show plan steps")));
                if (isExpanded)
                    info.Children.Add(PlanChecklist(planItems));
            }
            else
            {
                info.Children.Add(barRow);
            }
        }

        var mark = new Border { Width = 3, MinHeight = 23, CornerRadius = new CornerRadius(1.5),
            Background = color.B(), VerticalAlignment = VerticalAlignment.Stretch, Margin = new Thickness(0, 2, 0, 2) };
        var row = Row(9, mark, Fill(info));
        var pad = st.Workbench ? 10 : 9;
        if (session.State != AgentState.Attention) return row.Margin(0, pad, 0, pad);
        return new Border
        {
            Child = row,
            Background = Hue.Amber.WithAlpha(0.06).B(),
            BorderBrush = Hue.Amber.WithAlpha(0.22).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(6, pad - 2),
            Margin = new Thickness(-6, 3, -6, 3),
        };
    }

    static string? ResumeCommand(AgentSession session)
    {
        var rawId = session.Id.Contains('|') ? session.Id.Split('|')[^1] : session.Id;
        if (rawId.Length == 0) return null;
        var cmd = session.Tool switch
        {
            "claude" => $"claude --resume {RemoteScript.ShellQuote(rawId)}",
            "codex" => $"codex resume {RemoteScript.ShellQuote(rawId)}",
            "opencode" => $"opencode -s {RemoteScript.ShellQuote(rawId)}",
            _ => null,
        };
        if (cmd == null) return null;
        return session.Cwd.Length > 0 ? $"cd {RemoteScript.ShellQuote(session.Cwd)} && {cmd}" : cmd;
    }

    void OpenAgentInTerminal(AgentSession session)
    {
        if (engine.Demo) return;
        var dir = session.Cwd.Length > 0 ? session.Cwd : null;
        var host = session.HostID is { } hid ? engine.Store.Host(hid)
            : session.HostName.Length > 0 ? engine.Store.Settings.Hosts.FirstOrDefault(h => h.Enabled && h.DisplayName == session.HostName) : null;
        if (host != null) Shell.OpenShellInTerminal(host, dir);
        else if (dir != null) Shell.OpenLocalDirectoryInTerminal(dir);
    }

    // MARK: - 小部件

    static readonly Color[] TokenColors = [Hue.Cyan, Hue.Mint, Hue.Violet, Hue.Amber];

    static Control TokenMixRing(long[] parts, long tokens, AgentUsageRange range, double size)
    {
        var subLabel = range switch
        {
            AgentUsageRange.Today => L("今日 Token", "Today"),
            AgentUsageRange.Week => L("近 7 天", "7 Days"),
            _ => L("近 30 天", "30 Days"),
        };
        var ring = new Grid { Width = size, Height = size };
        ring.Children.Add(new TokenRing(parts));
        ring.Children.Add(V(2,
            T(Format.Tokens(tokens), 19, FontWeight.Bold).HA(HorizontalAlignment.Center),
            T(subLabel, 9, FontWeight.Medium, Hue.Secondary).HA(HorizontalAlignment.Center))
            .VA(VerticalAlignment.Center));
        return ring.Tip(L($"{subLabel}共 {tokens} Token", $"{tokens} tokens ({subLabel})"));
    }

    static Control DayDeltaLabel(long today, long yesterday)
    {
        int pct = (int)Math.Round(Math.Abs((double)(today - yesterday)) / Math.Max(1, yesterday) * 100);
        bool up = today >= yesterday;
        return T(L($"{(up ? "↑" : "↓")}{pct}% 较昨日", $"{(up ? "↑" : "↓")}{pct}% vs yday"),
            9, FontWeight.SemiBold, up ? Hue.Mint : Hue.Secondary).HA(HorizontalAlignment.Center);
    }

    sealed class TokenRing(long[] parts) : Control
    {
        public override void Render(DrawingContext ctx)
        {
            const double width = 6.5;
            double radius = (Math.Min(Bounds.Width, Bounds.Height) - width) / 2;
            var center = Bounds.Center;
            ctx.DrawEllipse(null, new Pen(Hue.Track.B(), width), center, radius, radius);
            long total = parts.Sum();
            if (total == 0) return;
            bool separated = parts.Count(part => part > 0) > 1;
            double start = 0;
            for (int i = 0; i < parts.Length; i++)
            {
                double share = (double)parts[i] / total;
                if (share <= 0) continue;
                var pen = new Pen(TokenColors[i].B(), width);
                if (!separated) { ctx.DrawEllipse(null, pen, center, radius, radius); break; }
                double gap = Math.Min(0.007, share / 4);
                Point At(double fraction)
                {
                    double angle = (fraction - 0.25) * 2 * Math.PI;
                    return new Point(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle));
                }
                var arc = new StreamGeometry();
                using (var path = arc.Open())
                {
                    path.BeginFigure(At(start + gap), false);
                    path.ArcTo(At(start + share - gap), new Size(radius, radius), 0, share - 2 * gap > 0.5, SweepDirection.Clockwise);
                    path.EndFigure(false);
                }
                ctx.DrawGeometry(null, pen, arc);
                start += share;
            }
        }
    }

    static Control TokenLegend(long[] parts)
    {
        string[] labels = [L("输入", "In"), L("输出", "Out"), L("缓存读", "Cache"), L("缓存写", "Write")];
        var indices = Enumerable.Range(0, labels.Length).Where(i => i < 3 || parts.ElementAtOrDefault(i) > 0);
        return Row(4, indices.Select(i => (object)Fill(V(1.5,
            H(3.5, new Border { Width = 5, Height = 5, CornerRadius = new CornerRadius(3), Background = TokenColors[i].B(), VerticalAlignment = VerticalAlignment.Center },
                T(labels[i], 9, FontWeight.Medium, Hue.Secondary)),
            T(Format.Tokens(parts.ElementAtOrDefault(i)), 10.5, FontWeight.SemiBold, Hue.Text.WithAlpha(0.88)).Margin(8.5, 0, 0, 0))
            .Tip($"{labels[i]} · {parts.ElementAtOrDefault(i):N0} Token"))).ToArray());
    }

    static Control AgentMetric(string label, string value, Color valueColor, string? icon = null, Color? tint = null,
                              string? badge = null, Color? badgeColor = null)
    {
        var head = H(3.5,
            icon != null ? new Icon(icon, 8.5, (tint ?? valueColor).WithAlpha(0.85).B(), 2.4) : null,
            T(label, 9.5, FontWeight.Medium, Hue.Secondary));
        Control valRow = badge != null
            ? Row(4, T(value, 13.5, FontWeight.SemiBold, valueColor), Spacer, T(badge, 9, FontWeight.Bold, badgeColor ?? Hue.Coral))
            : T(value, 13.5, FontWeight.SemiBold, valueColor);
        return new Border
        {
            Child = V(2.5, head, valRow),
            Background = Hue.W(0.042).B(),
            BorderBrush = Hue.W(0.055).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(8.5),
            Padding = new Thickness(8.5, 6),
        };
    }

    static Control PlanChecklist(IReadOnlyList<AgentPlan.Item> items)
    {
        var list = V(3);
        foreach (var item in items.Take(10))
        {
            Control mark = item.Status switch
            {
                "completed" => new Icon("check", 9, Hue.Mint.B(), 2.6) { Margin = new Thickness(0, 2, 0, 0) },
                "in_progress" => new Border { Width = 7.5, Height = 7.5, CornerRadius = new CornerRadius(4), Background = Hue.Cyan.B(), Margin = new Thickness(1, 3, 0.5, 0) },
                _ => new Border { Width = 7.5, Height = 7.5, CornerRadius = new CornerRadius(4), BorderBrush = Hue.Tertiary.B(), BorderThickness = new Thickness(1), Margin = new Thickness(1, 3, 0.5, 0) },
            };
            var text = T(item.Text, 10,
                item.Status == "in_progress" ? FontWeight.Medium : FontWeight.Normal,
                item.Status == "completed" ? Hue.Tertiary : item.Status == "in_progress" ? Hue.Text : Hue.Secondary);
            text.TextWrapping = TextWrapping.Wrap;
            text.MaxLines = 2;
            list.Children.Add(Row(6, mark, Fill(text)));
        }
        if (items.Count > 10)
            list.Children.Add(T(L($"其余 {items.Count - 10} 项已折叠", $"+{items.Count - 10} more steps"), 9.5, color: Hue.Tertiary).Margin(15, 0, 0, 0));
        return new Border
        {
            Child = list,
            Background = Hue.W(0.035).B(),
            BorderBrush = Hue.W(0.05).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(8, 6),
        };
    }

    Control ModelRow(string name, string tokens, string share, string calls, string? costText, bool showCostCol, double? ratio, bool selected)
    {
        var baseColor = !ratio.HasValue ? Hue.Tertiary : (selected ? Hue.Cyan : Hue.Text);
        bool wide = st.WideWorkbench;
        var weight = selected ? FontWeight.SemiBold : FontWeight.Medium;
        Control shareCell;
        if (ratio is { } r)
        {
            var pct = T(share, wide ? 11.5 : 10.5, weight, baseColor).W(36);
            pct.TextAlignment = TextAlignment.Right;
            shareCell = Row(4, AgentMeter(r, Hue.Progress).W(wide ? 62 : 16).VA(VerticalAlignment.Center), pct).W(wide ? 102 : 56);
        }
        else
        {
            var hdr = T(share, wide ? 11.5 : 10.5, weight, Hue.Tertiary).W(wide ? 102 : 56);
            hdr.TextAlignment = TextAlignment.Right;
            shareCell = hdr;
        }
        TextBlock NumCell(string v, double w, Color? c = null)
        {
            var cell = T(v, wide ? 11.5 : 10.5, weight, c ?? baseColor).W(w);
            cell.TextAlignment = TextAlignment.Right;
            return cell;
        }
        return Row(4, Fill(T(name, wide ? 11.5 : 10.5, weight, baseColor).Middle()),
            NumCell(tokens, wide ? 62 : 44, !ratio.HasValue ? Hue.Tertiary : Hue.Text),
            shareCell,
            NumCell(calls, wide ? 50 : 30),
            showCostCol ? NumCell(costText ?? "", wide ? 62 : 38, ratio == null ? Hue.Tertiary : costText == "—" ? Hue.Tertiary : Hue.Amber) : null);
    }

    Control ModelPerfRow(string name, string col1, string col2, string col3,
                                bool isHeader, Color col2Color, Color col3Color, bool selected)
    {
        bool wide = st.WideWorkbench;
        var weight = selected ? FontWeight.SemiBold : FontWeight.Medium;
        var nameCol = isHeader ? Hue.Tertiary : (selected ? Hue.Cyan : Hue.Text);
        var cacheCol = isHeader ? Hue.Tertiary : (col1 == "—" ? Hue.Tertiary : Hue.Mint);
        TextBlock Cell(string v, double w, Color c)
        {
            var tb = T(v, wide ? 11.5 : 10.5, weight, c).W(w);
            tb.TextAlignment = TextAlignment.Right;
            return tb;
        }
        return Row(4, Fill(T(name, wide ? 11.5 : 10.5, weight, nameCol).Middle()),
            Cell(col1, wide ? 82 : 46, cacheCol),
            Cell(col2, wide ? 92 : 54, col2Color),
            Cell(col3, wide ? 84 : 48, col3Color));
    }

    static string DaySummary(List<JsonObject> rows)
    {
        if (rows.Count == 0) return "";
        int calls = rows.Sum(r => r["calls"]?.GetValue<int>() ?? 0);
        var costs = rows.Where(r => r["cost"] != null).Select(r => r["cost"]!.GetValue<double>()).ToList();
        var price = costs.Count == 0 ? "—" : (costs.Count < rows.Count ? "~$" : "$") + costs.Sum().ToString("F2");
        return L($"{calls} 次请求", $"{calls} calls") + " · " + price;
    }

    Control Chart(long[] days, List<JsonObject> daily, double barHeight)
    {
        var peak = Math.Max(1, days.Max());
        long avg = days.Sum() / 7;
        var today = DateTime.Today;
        var todayBrush = Hue.Vertical(Hue.Mint, Hue.Cyan);
        var pastBrush = Hue.Vertical(Hue.Cyan.WithAlpha(0.55), Hue.Cyan.WithAlpha(0.25));
        var bars = Row(6, days.Select((value, i) =>
        {
            var date = today.AddDays(i - 6);
            var fill = i == 6 ? todayBrush : pastBrush;
            var bar = new Grid { Width = 22, Height = barHeight, HorizontalAlignment = HorizontalAlignment.Center };
            bar.Children.Add(new Border { CornerRadius = new CornerRadius(4.5), Background = Hue.Track.B() });
            if (value > 0)
                bar.Children.Add(new Border { Height = Math.Max(3.5, barHeight * value / peak), CornerRadius = new CornerRadius(4.5),
                    Background = fill, VerticalAlignment = VerticalAlignment.Bottom });
            var label = i == 6 ? L("今天", "Today") : (i == 0 || date.Day == 1) ? $"{date.Month}/{date.Day}" : $"{dayNum(date)}";
            static int dayNum(DateTime d) => d.Day;
            var rows = daily.Where(r => r["day"]?.GetValue<int>() == i).ToList();
            return Fill(new Clickable(() => { if (daily.Count > 0) { _selectedDay = _selectedDay == i ? null : i; st.RequestRebuild(); } })
            { Opacity = _selectedDay == null || _selectedDay == i || daily.Count == 0 ? 1 : 0.5, Child = V(4, bar, T(label, 9.5, i == 6 ? FontWeight.SemiBold : FontWeight.Medium, i == 6 ? Hue.Mint : Hue.Secondary)
                .HA(HorizontalAlignment.Center)) }.Tip($"{date:MMM d} · {Format.Tokens(value)} Token " + DaySummary(rows)));
        }).Cast<object>().ToArray());
        var g = new Grid();
        if (avg > 0)
        {
            double avgOffset = barHeight * avg / peak + 16;
            g.Children.Add(new DashedAvgLine { VerticalAlignment = VerticalAlignment.Bottom, Height = 1, Margin = new Thickness(0, 0, 0, avgOffset), IsHitTestVisible = false });
        }
        g.Children.Add(bars);
        return g;
    }

    static Control Chart24h(long[] hours, double barHeight)
    {
        var peak = Math.Max(1, hours.Take(24).DefaultIfEmpty(0).Max());
        int currentHour = DateTime.Now.Hour;
        var nowBrush = Hue.Vertical(Hue.Mint, Hue.Cyan);
        var pastBrush = Hue.Vertical(Hue.Cyan.WithAlpha(0.55), Hue.Cyan.WithAlpha(0.25));
        var items = new object[Math.Min(24, hours.Length)];
        for (int h = 0; h < items.Length; h++)
        {
            long val = hours[h];
            var bar = new Grid { Height = barHeight };
            bar.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(2),
                Background = (h <= currentHour ? Hue.Track : Hue.W(0.025)).B(),
            });
            if (val > 0)
            {
                bar.Children.Add(new Border
                {
                    Height = Math.Max(3, barHeight * val / peak),
                    CornerRadius = new CornerRadius(2),
                    Background = h == currentHour ? nowBrush : pastBrush,
                    VerticalAlignment = VerticalAlignment.Bottom,
                });
            }
            items[h] = Fill(bar.Tip($"{h:00}:00–{h:00}:59 · {Format.Tokens(val)} Token"));
        }
        var bars = Row(2, items);
        var axis = Row(0,
            T("0:00", 9, FontWeight.Medium, Hue.Tertiary), Spacer,
            T("6:00", 9, FontWeight.Medium, Hue.Tertiary), Spacer,
            T("12:00", 9, FontWeight.Medium, Hue.Tertiary), Spacer,
            T("18:00", 9, FontWeight.Medium, Hue.Tertiary), Spacer,
            T("23:00", 9, FontWeight.Medium, Hue.Tertiary));
        return V(4, bars, axis);
    }

    sealed class DashedAvgLine : Control
    {
        static readonly Pen DashPen = new(Hue.Secondary.WithAlpha(0.32).B(), 1, new DashStyle([3, 3], 0));
        public override void Render(DrawingContext ctx) => ctx.DrawLine(DashPen, new Point(0, 0.5), new Point(Bounds.Width, 0.5));
    }

    static Control AgentMeter(double fraction, Color color) => AgentMeter(fraction, color.B());
    static Control AgentMeter(double fraction, IBrush fill) => new SlimBar { Fraction = fraction > 0 ? fraction : null, Fill = fill };
}
