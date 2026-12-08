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
    enum AgentSessionFilter { All, Attention, Working }

    JsonObject? _agentUsage;
    Dictionary<string, AIUsage.ModelPrice>? _agentModelPrices;
    readonly HashSet<string> _expandedAgentPlans = new(StringComparer.Ordinal);
    DateTime _agentUsageReadAt = DateTime.MinValue;
    bool _agentUsageReading;
    UsageSource _selectedSource = UsageSource.All;
    bool _showAllAgentModels;
    AgentBreakdown _breakdown = AgentBreakdown.ByTool;
    AgentSessionFilter _sessionStatus = AgentSessionFilter.All;
    UsageSource _sessionSource = UsageSource.All;

    public IReadOnlyList<AgentSession> AgentSessions => engine.AllAgentSessions;

    public async void RefreshAgentUsage()
    {
        if (engine.Demo || Preview.PreviewRenderer.Active || _agentUsageReading ||
            DateTime.UtcNow - _agentUsageReadAt < TimeSpan.FromMinutes(3)) return;
        _agentUsageReading = true;
        try
        {
            var snap = await Task.Run(() => (Usage: AIUsage.Snapshot(dashboard: true), Prices: AIUsage.ModelPrices()));
            _agentUsage = snap.Usage;
            _agentModelPrices = snap.Prices;
            _agentUsageReadAt = DateTime.UtcNow;
            if (st.IsAgentMode && st.Hovering) st.RequestRebuild();
        }
        finally { _agentUsageReading = false; }
    }

    public Control AgentsPage()
    {
        RefreshAgentUsage();
        var sessions = AgentSessions.ToList();
        var waitingSessions = sessions.Where(s => s.State == AgentState.Attention).ToList();
        var workingSessions = sessions.Where(s => s.State == AgentState.Working).ToList();
        var remotes = engine.RemoteAgentHosts;
        var localData = engine.Demo || Preview.PreviewRenderer.Active ? DemoData.AgentUsage : _agentUsage;
        var activeSource = _selectedSource.Kind == UsageSourceKind.Host && remotes.All(r => r.Id != _selectedSource.HostId)
            ? UsageSource.All : _selectedSource;
        var activeSessionSource = _sessionSource.Kind == UsageSourceKind.Host && remotes.All(r => r.Id != _sessionSource.HostId)
            ? UsageSource.All : _sessionSource;
        var data = ActiveUsageData(activeSource, localData, remotes, _agentModelPrices);

        var rows = new Grid { RowDefinitions = new RowDefinitions("40,1,*") };
        var header = AgentHeader(data, remotes, activeSource, activeSessionSource, sessions.Count, waitingSessions.Count, workingSessions.Count);
        var divider = AgentDivider();
        var body = st.AgentSessionsTab
            ? SessionsBody(sessions, remotes, activeSessionSource)
            : UsageOrEmpty(data, localData, remotes, activeSource);
        Grid.SetRow(divider, 1);
        Grid.SetRow(body, 2);
        rows.Children.Add(header);
        rows.Children.Add(divider);
        rows.Children.Add(body);

        return RoundedCard(rows, 16, Hue.Card, 0);
    }

    static JsonObject? ActiveUsageData(UsageSource source, JsonObject? local, List<(Guid Id, string Name, RemoteAgentData Data)> remotes,
        IReadOnlyDictionary<string, AIUsage.ModelPrice>? prices) =>
        source.Kind switch
        {
            UsageSourceKind.Local => local,
            UsageSourceKind.Host => remotes.FirstOrDefault(r => r.Id == source.HostId) is { Data: not null } h
                ? AIUsage.RemoteSnapshot(h.Data.Buckets, prices: prices) : null,
            _ => AIUsage.MergedSnapshot(local, remotes.Select(r => AIUsage.RemoteSnapshot(r.Data.Buckets, prices: prices)).ToList()),
        };

    Control UsageOrEmpty(JsonObject? data, JsonObject? local, List<(Guid Id, string Name, RemoteAgentData Data)> remotes,
                         UsageSource activeSource) => data != null
        ? UsageBody(data, local, remotes, activeSource)
        : T(_agentUsageReading && remotes.Count == 0 ? L("正在读取用量…", "Loading usage…")
                : L("暂无用量数据（可在服务器设置中开启远端 AI Agent 采集）", "No usage data (enable Remote AI Agents in host settings)"),
            11.5, FontWeight.Medium, Hue.Secondary)
            .HA(HorizontalAlignment.Center).VA(VerticalAlignment.Center);

    static Control AgentDivider() => new Border { Height = 1, Background = Hue.Hairline.B() };
    static Control AgentVerticalDivider() => new Border { Width = 1, Background = Hue.Hairline.B(), VerticalAlignment = VerticalAlignment.Stretch };

    Control AgentHeader(JsonObject? data, List<(Guid Id, string Name, RemoteAgentData Data)> remotes,
                        UsageSource activeSource, UsageSource activeSessionSource, int sessionCount, int waiting, int working)
    {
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
                TabPill(L($"会话 {sessionCount}", $"Sessions · {sessionCount}"), waiting > 0 ? "warning" : "terminal",
                    waiting > 0 ? Hue.Amber : Hue.Violet, waiting > 0 ? $"{waiting}" : null, Hue.Amber, st.AgentSessionsTab, () =>
                {
                    st.AgentSessionsTab = true; st.RequestRebuild();
                })),
        };

        var right = H(4);
        if (!st.AgentSessionsTab)
        {
            if (remotes.Count > 0)
                right.Children.Add(SourceSwitcher(remotes, activeSource, next => { _selectedSource = next; st.RequestRebuild(); }));
        }
        else
        {
            foreach (var f in Enum.GetValues<AgentSessionFilter>())
            {
                var label = f switch { AgentSessionFilter.All => L("全部", "All"), AgentSessionFilter.Attention => L("待确认", "Needs You"), _ => L("工作中", "Working") };
                int badge = f == AgentSessionFilter.Attention ? waiting : f == AgentSessionFilter.Working ? working : 0;
                var tint = f == AgentSessionFilter.Attention ? Hue.Amber : f == AgentSessionFilter.Working ? Hue.Mint : Hue.Cyan;
                var captured = f;
                right.Children.Add(SessionFilterPill(label, badge, tint, _sessionStatus == f, () => { _sessionStatus = captured; st.RequestRebuild(); }));
            }
            if (remotes.Count > 0)
                right.Children.Add(SessionSourceMenu(remotes, activeSessionSource));
        }

        return Row(8, tabs, Spacer, right).Margin(14, 0, 14, 0);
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

    static Control SourcePill(string title, string? icon, bool selected, Action onClick, Color? tint = null)
    {
        var c = tint ?? Hue.Cyan;
        var h = H(3.5);
        if (icon != null) h.Children.Add(new Icon(icon, 8.5, (selected ? Hue.Text : Hue.Secondary).B(), 2.4));
        h.Children.Add(T(title, 10.5, selected ? FontWeight.SemiBold : FontWeight.Medium, selected ? Hue.Text : Hue.Secondary));
        return new Clickable(onClick)
        {
            Child = h,
            Normal = selected ? c.WithAlpha(0.20) : Hue.W(0.045),
            Hover = selected ? c.WithAlpha(0.26) : Hue.W(0.09),
            BorderBrush = (selected ? c.WithAlpha(0.48) : Hue.W(0.06)).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(100),
            Padding = new Thickness(8, 3.5),
        };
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

    Control SourceSwitcher(List<(Guid Id, string Name, RemoteAgentData Data)> remotes, UsageSource active, Action<UsageSource> onSelect)
    {
        var h = H(4,
            SourcePill(L("全部", "All"), null, active.Kind == UsageSourceKind.All, () => onSelect(UsageSource.All)),
            SourcePill(L("本机", "Local"), "laptop", active.Kind == UsageSourceKind.Local, () => onSelect(UsageSource.Local)));
        foreach (var r in remotes.Take(2))
        {
            var id = r.Id;
            h.Children.Add(SourcePill(r.Name, "server", active.Kind == UsageSourceKind.Host && active.HostId == id, () => onSelect(UsageSource.Host(id))));
        }
        if (remotes.Count > 2)
        {
            var extraName = active.Kind == UsageSourceKind.Host
                ? remotes.Skip(2).FirstOrDefault(r => r.Id == active.HostId).Name : null;
            bool act = !string.IsNullOrEmpty(extraName);
            Clickable? b = null;
            b = new Clickable(() =>
            {
                var entries = remotes.Skip(2).Select(r =>
                {
                    var id = r.Id;
                    return new Menus.Entry(r.Name, () => onSelect(UsageSource.Host(id)), active.Kind == UsageSourceKind.Host && active.HostId == id);
                }).ToList();
                Menus.Show(b!, entries, st);
            })
            {
                Child = H(3.5, new Icon("server", 8.5, (act ? Hue.Text : Hue.Secondary).B(), 2.4),
                    T(extraName ?? L($"+{remotes.Count - 2} 台", $"+{remotes.Count - 2}"), 10.5, act ? FontWeight.SemiBold : FontWeight.Medium, act ? Hue.Text : Hue.Secondary),
                    new Icon("chevronDown", 7.5, (act ? Hue.Text : Hue.Secondary).B(), 3)),
                Normal = act ? Hue.Cyan.WithAlpha(0.20) : Hue.W(0.045),
                Hover = Hue.W(0.09),
                BorderBrush = (act ? Hue.Cyan.WithAlpha(0.48) : Hue.W(0.06)).B(),
                BorderThickness = new Thickness(0.75),
                CornerRadius = new CornerRadius(100),
                Padding = new Thickness(8, 3.5),
            };
            h.Children.Add(b);
        }
        return h;
    }

    Control SessionSourceMenu(List<(Guid Id, string Name, RemoteAgentData Data)> remotes, UsageSource active)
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
                T(title, 10.5, act ? FontWeight.SemiBold : FontWeight.Medium, c).Middle(),
                new Icon("chevronDown", 7.5, c.B(), 3)),
            Normal = act ? Hue.Cyan.WithAlpha(0.18) : Hue.W(0.045),
            Hover = Hue.W(0.09),
            BorderBrush = (act ? Hue.Cyan.WithAlpha(0.45) : Hue.W(0.06)).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(100),
            Padding = new Thickness(8, 3.5),
        };
        return b;
    }

    // MARK: - 用量视图

    Control UsageBody(JsonObject data, JsonObject? local, List<(Guid Id, string Name, RemoteAgentData Data)> remotes,
                      UsageSource activeSource)
    {
        var view = ResolveUsage(data);
        const double padV = 12;
        const double gap = 10;
        bool hasCostData = view.HasCost || view.Cost > 0;
        var avgCall = view.Calls > 0 ? FormatTokens(view.Tokens / view.Calls) : "—";

        Control secondTile = hasCostData
            ? AgentMetric(L("预估费用", "Est. Cost"), (view.PartialCost ? "~" : "") + $"${view.Cost:0.00}", Hue.Text, "dollar", Hue.Amber)
                .Tip(view.PartialCost
                    ? L("部分模型缺少单价（表内记为 —），仅统计已匹配价格的调用", "Some models lack pricing (shown as —); total covers matched models only")
                    : L("今日预估花费", "Estimated cost today"))
            : AgentMetric(L("近 7 天", "7d Total"), FormatTokens(view.WeekTokens), Hue.Text, "calendar", Hue.Amber);

        Control fourthTile = view.Speed > 0
            ? AgentMetric(L("输出速度", "Speed"), $"{view.Speed} tok/s", Hue.Cyan, "chart", Hue.Cyan)
                .Tip(L("有计时的流式请求中，输出 Token 除以首字后的总生成时间",
                    "Output tokens divided by generation time after the first token, for timed streaming requests"))
            : AgentMetric(L("单次均值", "Avg / Call"), avgCall, view.Calls > 0 ? Hue.Cyan : Hue.Tertiary, "chart", Hue.Cyan)
                .Tip(L("今日每次调用平均消耗 Token", "Average tokens per call today"));

        var metrics = V(6,
            Row(6, Fill(AgentMetric(L("请求", "Requests"), $"{view.Calls}", Hue.Text, "swap", Hue.Blue)), Fill(secondTile)),
            Row(6, Fill(AgentMetric(L("缓存命中", "Cache Hit"), view.CacheText, Hue.Mint, "bolt", Hue.Mint)
                    .Tip(L("缓存读取 Token 占全部输入 Token 的比例", "Cache-read tokens as a share of input tokens"))),
                Fill(fourthTile)))
            .VA(VerticalAlignment.Center);

        var ringStack = V(4, TokenMixRing(view.Mix, view.Tokens, 88));
        if (view.Days.Length == 7 && view.Days[5] > 0)
            ringStack.Children.Add(DayDeltaLabel(view.Days[6], view.Days[5]));

        var leftCol = V(gap, Row(10, ringStack, Fill(metrics)), TokenLegend(view.Mix), AgentDivider());
        if (view.Days.Length == 7)
        {
            var dailyAvg = view.WeekTokens / 7;
            leftCol.Children.Add(Row(6,
                T(L("近 7 天趋势", "7-Day Trend"), 11.5, FontWeight.SemiBold),
                dailyAvg > 0 ? T(L($"日均 {FormatTokens(dailyAvg)}", $"avg {FormatTokens(dailyAvg)}"), 10, FontWeight.Medium, Hue.Tertiary) : null,
                Spacer, T(FormatTokens(view.WeekTokens), 11.5, FontWeight.SemiBold, Hue.Cyan)));
            leftCol.Children.Add(Chart(view.Days, 52));
        }
        leftCol.Margin(12, padV, 12, padV);

        var rightCol = V(gap, ModelSection(view.Models, view.Tokens));
        if (view.Tools.Count > 0 || (remotes.Count > 0 && activeSource.Kind == UsageSourceKind.All))
        {
            rightCol.Children.Add(AgentDivider());
            bool canSwitch = remotes.Count > 0 && activeSource.Kind == UsageSourceKind.All;
            if (_breakdown == AgentBreakdown.BySource && canSwitch)
                rightCol.Children.Add(SourcesSection(SourceTotals(local, remotes), view.Tokens, hasSwitch: true));
            else
                rightCol.Children.Add(ToolsSection(view.Tools, view.Tokens, canSwitch));
        }
        rightCol.Margin(12, padV, 12, padV);

        var cols = new Grid { ColumnDefinitions = new ColumnDefinitions("284,1,*") };
        var div = AgentVerticalDivider();
        Grid.SetColumn(leftCol, 0);
        Grid.SetColumn(div, 1);
        Grid.SetColumn(rightCol, 2);
        cols.Children.Add(leftCol);
        cols.Children.Add(div);
        cols.Children.Add(rightCol);
        return Scroll(cols, indicators: false);
    }

    sealed record ResolvedUsage(long Tokens, int Calls, double Cost, bool HasCost, bool PartialCost, string CacheText, int Speed,
        long[] Mix, JsonArray Models, long[] Days, long WeekTokens, double WeekCost, List<(string App, long Tokens)> Tools);

    static List<(string App, long Tokens)> ActiveTools(JsonObject? data) =>
        (data?["tools"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(row => (App: row["app"]?.GetValue<string>() ?? "", Tokens: row["today"]?["tokens"]?.GetValue<long>() ?? 0))
            .Where(row => row.App.Length > 0 && row.Tokens > 0)
            .OrderByDescending(row => row.Tokens).ThenBy(row => row.App, StringComparer.Ordinal).ToList();

    static List<(UsageSource Source, string Label, long Tokens, Color Color)> SourceTotals(
        JsonObject? local, List<(Guid Id, string Name, RemoteAgentData Data)> remotes)
    {
        var out_ = new List<(UsageSource Source, string Label, long Tokens, Color Color)>();
        if (local != null) out_.Add((UsageSource.Local, L("本机", "Local"), local["today"]?["tokens"]?.GetValue<long>() ?? 0, Hue.Blue));
        Color[] palette = [Hue.Cyan, Hue.Mint, Hue.Violet, Hue.Amber];
        for (int i = 0; i < remotes.Count; i++)
        {
            var r = remotes[i];
            var tok = AIUsage.RemoteSnapshot(r.Data.Buckets)["today"]?["tokens"]?.GetValue<long>() ?? 0;
            out_.Add((UsageSource.Host(r.Id), r.Name, tok, palette[i % palette.Length]));
        }
        return out_.OrderByDescending(x => x.Tokens).ThenBy(x => x.Label, StringComparer.Ordinal).ToList();
    }

    ResolvedUsage ResolveUsage(JsonObject data)
    {
        var toolsList = ActiveTools(data);
        var gToday = data["today"];
        var gWeek = data["week"];
        var details = data["dashboard"];
        var parts = (details?["mix"] as JsonArray ?? []).Select(node => node?.GetValue<long>() ?? 0).ToArray();
        var cache = parts.Length == 4 && (parts[0] > 0 || parts[2] > 0 || parts[3] > 0)
            ? $"{(gToday?["cache"]?.GetValue<int>() ?? 0) / 10.0:0.0}%" : "—";
        double gCost = gToday?["cost"]?.GetValue<double>() ?? 0;
        bool gHasCost = (data["hasCost"]?.GetValue<bool>() ?? false) || gCost > 0;
        bool gPartial = data["partialCost"]?.GetValue<bool>() ?? false;
        return new ResolvedUsage(
            gToday?["tokens"]?.GetValue<long>() ?? 0, gToday?["calls"]?.GetValue<int>() ?? 0, gCost, gHasCost, gPartial,
            cache, details?["tps"]?.GetValue<int>() ?? 0, parts,
            details?["models"] as JsonArray ?? [], (data["days"] as JsonArray ?? []).Select(n => n?.GetValue<long>() ?? 0).ToArray(),
            gWeek?["tokens"]?.GetValue<long>() ?? 0, gWeek?["cost"]?.GetValue<double>() ?? 0, toolsList);
    }

    Control ModelSection(JsonArray models, long total)
    {
        const int limit = 3;
        var items = models.OfType<JsonObject>().ToList();
        int hidden = Math.Max(0, items.Count - limit);
        var visible = _showAllAgentModels ? items.Take(7).ToList() : items.Take(limit).ToList();
        bool hasAnyCost = visible.Any(e => e["cost"] != null);

        Control? toggle = hidden > 0 ? new Clickable(() => { _showAllAgentModels = !_showAllAgentModels; st.RequestRebuild(); })
        {
            Child = H(3, T(_showAllAgentModels ? L("收起", "Less") : L($"展开 +{hidden}", $"+{hidden} more"), 10, FontWeight.SemiBold, Hue.Cyan),
                new Icon(_showAllAgentModels ? "chevronUp" : "chevronDown", 8.5, Hue.Cyan.B(), 2.8)),
        } : null;

        var table = V(5, Row(6, T(L("今日按模型", "By Model Today"), 11.5, FontWeight.SemiBold), Spacer, toggle));
        if (items.Count == 0)
        {
            table.Children.Add(T(L("今日暂无模型记录", "No model calls today"), 11, color: Hue.Secondary).Margin(0, 6, 0, 6));
            return table;
        }
        table.Children.Add(ModelRow(L("模型", "Model"), "Token", L("占比", "Share"), L("请求", "Calls"),
            hasAnyCost ? L("费用", "Cost") : null, hasAnyCost, null));
        foreach (var entry in visible)
        {
            var name = entry["model"]?.GetValue<string>();
            long count = entry["tokens"]?.GetValue<long>() ?? 0;
            int calls = entry["calls"]?.GetValue<int>() ?? 0;
            double? c = entry["cost"] is { } costNode ? costNode.GetValue<double>() : null;
            double share = (double)count / Math.Max(1, total);
            var costLabel = hasAnyCost
                ? (c is not { } cv ? "—" : cv >= 0.01 ? $"${cv:0.00}" : cv > 0 ? "<$0.01" : "$0.00")
                : null;
            table.Children.Add(ModelRow(string.IsNullOrEmpty(name) ? L("未知模型", "Unknown Model") : name,
                FormatTokens(count), share is > 0 and < 0.01 ? "<1%" : $"{share:0%}", $"{calls}",
                costLabel, hasAnyCost, share));
        }
        return table;
    }

    static Color ToolColor(string app) => app switch
    {
        "antigravity" => Hue.Mint,
        "claude" or "claude-desktop" => Hue.Violet,
        "opencode" => Hue.Amber,
        _ => Hue.Cyan,
    };

    Control BreakdownSwitch() => H(6,
        new Clickable(() => { _breakdown = AgentBreakdown.ByTool; st.RequestRebuild(); })
        { Child = T(L("工具", "Tool"), 9.5, _breakdown == AgentBreakdown.ByTool ? FontWeight.SemiBold : FontWeight.Medium, _breakdown == AgentBreakdown.ByTool ? Hue.Cyan : Hue.Tertiary) },
        T("·", 9.5, color: Hue.Tertiary),
        new Clickable(() => { _breakdown = AgentBreakdown.BySource; st.RequestRebuild(); })
        { Child = T(L("来源", "Source"), 9.5, _breakdown == AgentBreakdown.BySource ? FontWeight.SemiBold : FontWeight.Medium, _breakdown == AgentBreakdown.BySource ? Hue.Cyan : Hue.Tertiary) });

    Control ToolsSection(List<(string App, long Tokens)> tools, long total, bool canSwitchSource)
    {
        var box = V(6, Row(6, T(L("今日按工具", "By Tool Today"), 11.5, FontWeight.SemiBold), Spacer, canSwitchSource ? BreakdownSwitch() : null));
        foreach (var (app, count) in tools.Take(6))
        {
            var name = DisplayLink.ToolName(app);
            var color = ToolColor(app);
            var row = Row(7, new Border { Width = 5.5, Height = 5.5, CornerRadius = new CornerRadius(3), Background = color.B(), VerticalAlignment = VerticalAlignment.Center },
                T(name, 10.5, FontWeight.Medium, Hue.Text).W(96).Tip(name),
                Fill(AgentMeter((double)count / Math.Max(1, total), color.WithAlpha(0.85))),
                T(FormatTokens(count), 10.5, FontWeight.Medium, Hue.Secondary).MinW(44).HA(HorizontalAlignment.Right));
            row.Margin(0, 1, 0, 1);
            box.Children.Add(row);
        }
        return box;
    }

    Control SourcesSection(List<(UsageSource Source, string Label, long Tokens, Color Color)> sources, long total, bool hasSwitch)
    {
        var box = V(6, Row(6, T(L("今日按来源", "By Source Today"), 11.5, FontWeight.SemiBold), Spacer, hasSwitch ? BreakdownSwitch() : null));
        foreach (var item in sources.Take(4))
        {
            var cap = item.Source;
            box.Children.Add(new Clickable(() => { _selectedSource = cap; st.RequestRebuild(); })
            {
                Child = Row(7, new Border { Width = 5.5, Height = 5.5, CornerRadius = new CornerRadius(3), Background = item.Color.B(), VerticalAlignment = VerticalAlignment.Center },
                    T(item.Label, 10.5, FontWeight.Medium, Hue.Text).W(96).Tip(item.Label),
                    Fill(AgentMeter((double)item.Tokens / Math.Max(1, total), item.Color.WithAlpha(0.85))),
                    T(FormatTokens(item.Tokens), 10.5, FontWeight.Medium, Hue.Secondary).MinW(42).HA(HorizontalAlignment.Right)),
            }.Tip(L($"点击只看 {item.Label}", $"Filter to {item.Label}")));
        }
        return box;
    }

    // MARK: - 会话视图

    Control SessionsBody(List<AgentSession> sessions, List<(Guid Id, string Name, RemoteAgentData Data)> remotes, UsageSource activeSessionSource)
    {
        var filtered = sessions.Where(s =>
        {
            if (_sessionStatus == AgentSessionFilter.Attention && s.State != AgentState.Attention) return false;
            if (_sessionStatus == AgentSessionFilter.Working && s.State != AgentState.Working) return false;
            return activeSessionSource.Kind switch
            {
                UsageSourceKind.Local => s.HostName.Length == 0,
                UsageSourceKind.Host => s.HostID == activeSessionSource.HostId ||
                    (remotes.FirstOrDefault(r => r.Id == activeSessionSource.HostId).Name is { Length: > 0 } n && s.HostName == n),
                _ => true,
            };
        }).ToList();

        var list = V(0);
        foreach (var session in filtered)
        {
            if (list.Children.Count > 0) list.Children.Add(AgentDivider());
            list.Children.Add(SessionRow(session));
        }
        if (filtered.Count == 0)
        {
            var emptyCol = V(8, new PetView(PetMood.Idle, 31, role: PetRole.Agent).HA(HorizontalAlignment.Center),
                T(sessions.Count == 0 ? L("暂无会话", "No sessions yet") : L("没有匹配的会话", "No matching sessions"),
                    12, FontWeight.Medium, Hue.Secondary).HA(HorizontalAlignment.Center));
            if (sessions.Count > 0 && (_sessionStatus != AgentSessionFilter.All || activeSessionSource.Kind != UsageSourceKind.All))
            {
                emptyCol.Children.Add(new Clickable(() => { _sessionStatus = AgentSessionFilter.All; _sessionSource = UsageSource.All; st.RequestRebuild(); })
                {
                    CornerRadius = new CornerRadius(100), Padding = new Thickness(10, 3.5), HorizontalAlignment = HorizontalAlignment.Center,
                    Normal = Hue.Cyan.WithAlpha(0.15), Hover = Hue.Cyan.WithAlpha(0.24),
                    Child = T(L("清除筛选", "Clear Filters"), 10.5, FontWeight.SemiBold, Hue.Cyan),
                });
            }
            list.Children.Add(emptyCol.Margin(0, 48, 0, 48));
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
            metaLeft.Children.Add(Capsule(H(3, new Icon("server", 8.5, Hue.Cyan.B(), 2.4), T(session.HostName, 9.5, FontWeight.SemiBold, Hue.Cyan)),
                Hue.Cyan.WithAlpha(0.14), 5.5, 1.5));
        metaLeft.Children.Add(T(tool, 10.5, FontWeight.Medium, Hue.Secondary));
        if (project.Length > 0)
            metaLeft.Children.Add(Capsule(H(3, new Icon("folder", 8.5, Hue.Secondary.B(), 2.2), T(project, 9.5, FontWeight.Medium, Hue.Secondary).Middle()),
                Hue.W(0.06), 5.5, 1.5).Tip(session.Cwd));

        var metaRight = H(4, T(Format.Relative(session.ChangedAt), 10.5, FontWeight.Medium, Hue.Tertiary),
            T("·", 10.5, color: Hue.Tertiary), T(label, 10.5, FontWeight.Medium, color));

        var titleRight = H(6);
        if (session.Model.Length > 0)
            titleRight.Children.Add(Capsule(T(session.Model.Length > 22 ? session.Model[..21] + "…" : session.Model, 9.5, color: Hue.Tertiary, mono: true),
                Hue.W(0.05), 5, 1).Tip(session.Model));
        if (session.Tokens > 0)
            titleRight.Children.Add(T(FormatTokens(session.Tokens), 9.5, FontWeight.SemiBold, Hue.Secondary)
                .Tip(L("本次会话累计 Token", "Total tokens in this session")));
        if (resume != null)
            titleRight.Children.Add(CopyButton(resume, L($"复制恢复命令：{resume}", $"Copy resume command: {resume}")));
        else if (session.Cwd.Length > 0)
            titleRight.Children.Add(CopyButton(session.Cwd, L("复制工作目录", "Copy directory")));
        if (canOpenTerminal)
            titleRight.Children.Add(SmallIconButton("terminal",
                session.HostName.Length == 0 ? L("在终端中打开目录", "Open directory in Terminal") : L("在终端中 ssh 到目录", "Open in Terminal (ssh)"),
                () => OpenAgentInTerminal(session)));

        var info = V(4,
            Row(5, Fill(metaLeft), metaRight),
            Row(6, Fill(T(title, 12.5, FontWeight.SemiBold).Tip(title)), titleRight));
        if (detail.Length > 0 && detail != title)
        {
            var text = T(detail, 11, color: Hue.Secondary).Tip(detail);
            text.TextWrapping = TextWrapping.Wrap;
            text.MaxLines = 2;
            info.Children.Add(text);
        }
        if (hasPlan)
        {
            var planItems = session.Plan.Items.Where(i => i.Status != "deleted").ToList();
            bool canExpand = planItems.Count > 0;
            bool isExpanded = _expandedAgentPlans.Contains(session.Id);
            var barRow = Row(7,
                Fill(AgentMeter((double)session.Plan.Done / session.Plan.Total, Hue.Progress)),
                T($"{session.Plan.Done}/{session.Plan.Total}", 10, color: Hue.Secondary, mono: true),
                canExpand ? new Icon(isExpanded ? "chevronUp" : "chevronDown", 8.5, Hue.Tertiary.B(), 2.6) : null);
            if (canExpand)
            {
                info.Children.Add(new Clickable(() =>
                {
                    if (!_expandedAgentPlans.Remove(session.Id))
                        _expandedAgentPlans.Add(session.Id);
                    st.RequestRebuild();
                }) { Child = barRow, Normal = Colors.Transparent, Hover = Colors.Transparent, Padding = new Thickness(0) });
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
        if (session.State != AgentState.Attention) return row.Margin(0, 9, 0, 9);
        return new Border
        {
            Child = row,
            Background = Hue.Amber.WithAlpha(0.06).B(),
            BorderBrush = Hue.Amber.WithAlpha(0.22).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(6, 7),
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

    static Control TokenMixRing(long[] parts, long tokens, double size)
    {
        var ring = new Grid { Width = size, Height = size };
        ring.Children.Add(new TokenRing(parts));
        ring.Children.Add(V(2,
            T(FormatTokens(tokens), 19, FontWeight.Bold).HA(HorizontalAlignment.Center),
            T(L("今日 Token", "Today"), 9, FontWeight.Medium, Hue.Secondary).HA(HorizontalAlignment.Center))
            .VA(VerticalAlignment.Center));
        return ring.Tip(L($"今日共 {tokens} Token", $"{tokens} tokens today"));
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
            T(FormatTokens(parts.ElementAtOrDefault(i)), 10.5, FontWeight.SemiBold, Hue.Text.WithAlpha(0.88)).Margin(8.5, 0, 0, 0))
            .Tip($"{labels[i]} · {FormatTokens(parts.ElementAtOrDefault(i))} Token"))).ToArray());
    }

    static Control AgentMetric(string label, string value, Color valueColor, string? icon = null, Color? tint = null)
    {
        var head = H(3.5);
        if (icon != null) head.Children.Add(new Icon(icon, 8.5, (tint ?? valueColor).WithAlpha(0.85).B(), 2.4));
        head.Children.Add(T(label, 9.5, FontWeight.Medium, Hue.Secondary));
        return new Border
        {
            Child = V(2.5, head, T(value, 13.5, FontWeight.SemiBold, valueColor)),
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

    static Control ModelRow(string name, string tokens, string share, string calls, string? costText, bool showCostCol, double? ratio)
    {
        var color = ratio.HasValue ? Hue.Text : Hue.Tertiary;
        Control shareCell;
        if (ratio is { } r)
        {
            var pct = T(share, 10.5, FontWeight.Medium, color).W(38);
            pct.TextAlignment = TextAlignment.Right;
            shareCell = Row(4, AgentMeter(r, Hue.Progress).W(16).VA(VerticalAlignment.Center), pct).W(58);
        }
        else
        {
            var hdr = T(share, 10.5, FontWeight.Medium, color).W(58);
            hdr.TextAlignment = TextAlignment.Right;
            shareCell = hdr;
        }
        TextBlock NumCell(string v, double w, Color? c = null)
        {
            var cell = T(v, 10.5, FontWeight.Medium, c ?? color).W(w);
            cell.TextAlignment = TextAlignment.Right;
            return cell;
        }
        return Row(4, Fill(T(name, 10.5, FontWeight.Medium, color).Middle().Tip(name)),
            NumCell(tokens, 46), shareCell, NumCell(calls, 32),
            showCostCol ? NumCell(costText ?? "", 40, ratio == null ? Hue.Tertiary : costText == "—" ? Hue.Tertiary : Hue.Amber) : null);
    }

    static Control Chart(long[] days, double barHeight)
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
            var label = i == 6 ? L("今天", "Today") : (i == 0 || date.Day == 1) ? $"{date.Month}/{date.Day}" : $"{date.Day}";
            return Fill(V(4, bar, T(label, 9.5, i == 6 ? FontWeight.SemiBold : FontWeight.Medium, i == 6 ? Hue.Mint : Hue.Secondary)
                .HA(HorizontalAlignment.Center)).Tip($"{date:MMM d} · {FormatTokens(value)} Token"));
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

    sealed class DashedAvgLine : Control
    {
        static readonly Pen DashPen = new(Hue.Secondary.WithAlpha(0.32).B(), 1, new DashStyle([3, 3], 0));
        public override void Render(DrawingContext ctx) => ctx.DrawLine(DashPen, new Point(0, 0.5), new Point(Bounds.Width, 0.5));
    }

    static Control AgentMeter(double fraction, Color color) => AgentMeter(fraction, color.B());
    static Control AgentMeter(double fraction, IBrush fill) => new SlimBar { Fraction = fraction > 0 ? fraction : null, Fill = fill };

    static string FormatTokens(long count)
    {
        if (count >= 1_000_000) return $"{count / 1_000_000.0:0.0}M";
        if (count >= 1_000) return $"{count / 1_000.0:0}k";
        return $"{count}";
    }
}
