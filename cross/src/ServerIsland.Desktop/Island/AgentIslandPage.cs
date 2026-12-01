using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using ServerIsland.Core;
using ServerIsland.Desktop.Ui;
using static ServerIsland.Core.Lang;
using static ServerIsland.Desktop.Ui.Kit;

namespace ServerIsland.Desktop.Island;

/// AgentIsland 的主面板（对应 Swift 版 AgentIslandPage）：默认全宽展示 Token 用量，支持按客户端筛选、模型折叠，会话列表点击切换。
public sealed partial class IslandPages
{
    JsonObject? _agentUsage;
    DateTime _agentUsageReadAt = DateTime.MinValue;
    bool _agentUsageReading;
    bool _agentSessionsTab;
    string? _selectedAgentTool;
    bool _showAllAgentModels;

    public IReadOnlyList<AgentSession> AgentSessions => engine.Demo || Preview.PreviewRenderer.Active
        ? DemoData.AgentSessions : engine.DisplayLink?.AgentList ?? [];

    public async void RefreshAgentUsage()
    {
        if (engine.Demo || Preview.PreviewRenderer.Active || _agentUsageReading ||
            DateTime.UtcNow - _agentUsageReadAt < TimeSpan.FromMinutes(3)) return;
        _agentUsageReading = true;
        try
        {
            _agentUsage = await Task.Run(() => AIUsage.Snapshot(dashboard: true));
            _agentUsageReadAt = DateTime.UtcNow;
            if (st.IsAgentMode && st.Hovering) st.RequestRebuild();
        }
        finally { _agentUsageReading = false; }
    }

    public Control AgentsPage()
    {
        RefreshAgentUsage();
        var sessions = AgentSessions.OrderBy(s => Status(s.State).Rank).ThenByDescending(s => s.ChangedAt).ToList();
        var waitingSessions = sessions.Where(s => s.State == AgentState.Attention).ToList();
        var data = engine.Demo || Preview.PreviewRenderer.Active ? DemoData.AgentUsage : _agentUsage;

        var rows = new Grid();
        if (_agentSessionsTab)
        {
            rows.RowDefinitions = new RowDefinitions("38,1,*");
            var header = AgentHeader(data, sessions.Count, waitingSessions.Count);
            var divider = AgentDivider();
            var body = SessionsBody(sessions);
            Grid.SetRow(divider, 1);
            Grid.SetRow(body, 2);
            rows.Children.Add(header);
            rows.Children.Add(divider);
            rows.Children.Add(body);
        }
        else if (waitingSessions.Count > 0)
        {
            rows.RowDefinitions = new RowDefinitions("38,1,Auto,1,*");
            var header = AgentHeader(data, sessions.Count, waitingSessions.Count);
            var d1 = AgentDivider();
            var banner = AttentionBanner(waitingSessions[0], waitingSessions.Count);
            var d2 = AgentDivider();
            var body = UsageOrEmpty(data, hasAttentionBanner: true);
            Grid.SetRow(d1, 1);
            Grid.SetRow(banner, 2);
            Grid.SetRow(d2, 3);
            Grid.SetRow(body, 4);
            rows.Children.Add(header);
            rows.Children.Add(d1);
            rows.Children.Add(banner);
            rows.Children.Add(d2);
            rows.Children.Add(body);
        }
        else
        {
            rows.RowDefinitions = new RowDefinitions("38,1,*");
            var header = AgentHeader(data, sessions.Count, 0);
            var divider = AgentDivider();
            var body = UsageOrEmpty(data, hasAttentionBanner: false);
            Grid.SetRow(divider, 1);
            Grid.SetRow(body, 2);
            rows.Children.Add(header);
            rows.Children.Add(divider);
            rows.Children.Add(body);
        }

        return RoundedCard(rows, 16, Hue.Card, 0);
    }

    Control UsageOrEmpty(JsonObject? data, bool hasAttentionBanner) => data != null
        ? UsageBody(data, hasAttentionBanner)
        : T(_agentUsageReading ? L("正在读取用量…", "Loading usage…") : L("暂无 CC Switch 用量数据", "No CC Switch usage data"),
            12, FontWeight.Medium, Hue.Secondary)
            .HA(HorizontalAlignment.Center).VA(VerticalAlignment.Center);

    static Control AgentDivider() => new Border { Height = 1, Background = Hue.Hairline.B() };
    static Control AgentVerticalDivider() => new Border { Width = 1, Background = Hue.Hairline.B() };

    Control AgentHeader(JsonObject? data, int sessionCount, int waiting)
    {
        if (_agentSessionsTab)
        {
            var back = new Clickable(() => { _agentSessionsTab = false; st.RequestRebuild(); })
            {
                Child = H(4, new Icon("chart", 10, Hue.Text.B(), 2.6), T(L("返回用量", "Usage"), 11, FontWeight.SemiBold)),
                Normal = Hue.W(0.08),
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(9, 4),
            };
            return Row(8, new Icon("terminal", 11, Hue.Violet.B(), 2.8), T(L("会话", "Sessions"), 13, FontWeight.SemiBold),
                waiting > 0 ? Capsule(T(L($"待处理 {waiting}", $"Needs You · {waiting}"), 10.5, FontWeight.SemiBold, Hue.Amber),
                    Hue.Amber.WithAlpha(0.14), 7, 2.5) : null,
                Spacer, back).Margin(14, 0, 14, 0);
        }

        var tools = ActiveTools(data);
        var left = H(8, new Icon("chart", 11, Hue.Cyan.B(), 2.8), T(L("用量", "Usage"), 13, FontWeight.SemiBold));
        if (tools.Count > 0)
        {
            left.Children.Add(new Border { Width = 1, Height = 14, Background = Hue.Hairline.B(), Margin = new Thickness(2, 0) });
            var pills = H(4);
            pills.Children.Add(FilterPill(L("全部", "All"), _selectedAgentTool == null, () =>
            {
                _selectedAgentTool = null;
                st.RequestRebuild();
            }));
            foreach (var (app, _) in tools.Take(4))
            {
                var captured = app;
                pills.Children.Add(FilterPill(DisplayLink.ToolName(app), _selectedAgentTool == app, () =>
                {
                    _selectedAgentTool = _selectedAgentTool == captured ? null : captured;
                    st.RequestRebuild();
                }));
            }
            left.Children.Add(pills);
        }

        var sessionBtn = new Clickable(() => { _agentSessionsTab = true; st.RequestRebuild(); })
        {
            Child = H(4, new Icon(waiting > 0 ? "warning" : "terminal", 10, (waiting > 0 ? Hue.Amber : Hue.Secondary).B(), 2.6),
                T(waiting > 0 ? L($"待确认 {waiting}", $"Needs You · {waiting}") : L($"会话 {sessionCount}", $"Sessions · {sessionCount}"),
                    10.5, FontWeight.SemiBold, waiting > 0 ? Hue.Amber : Hue.Secondary)),
            Normal = waiting > 0 ? Hue.Amber.WithAlpha(0.14) : Hue.W(0.06),
            BorderBrush = (waiting > 0 ? Hue.Amber.WithAlpha(0.30) : Hue.Hairline).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(8, 3.5),
        }.Tip(L("查看 AI 工具会话", "View AI tool sessions"));

        return Row(8, left, Spacer,
            T("CC Switch", 10, FontWeight.Medium, Hue.Tertiary),
            sessionBtn).Margin(14, 0, 14, 0);
    }

    static Control FilterPill(string title, bool selected, Action onClick) => new Clickable(onClick)
    {
        Child = T(title, 10.5, selected ? FontWeight.SemiBold : FontWeight.Medium, selected ? Hue.Text : Hue.Secondary),
        Normal = selected ? Hue.Cyan.WithAlpha(0.20) : Hue.W(0.04),
        BorderBrush = (selected ? Hue.Cyan.WithAlpha(0.45) : Colors.Transparent).B(),
        BorderThickness = new Thickness(0.75),
        CornerRadius = new CornerRadius(14),
        Padding = new Thickness(8, 3.5),
    };

    Control AttentionBanner(AgentSession session, int total)
    {
        var project = DisplayLink.Project(session.Cwd);
        var tool = DisplayLink.ToolName(session.Tool);
        var head = project.Length == 0 ? tool : $"{tool} · {project}";
        var msg = session.Message.Length > 0 ? session.Message : session.Title;
        var row = Row(7,
            new Icon("warning", 10.5, Hue.Amber.B(), 2.8),
            T(head, 11, FontWeight.SemiBold, Hue.Amber),
            msg.Length > 0 ? Fill(T(msg, 11, color: Hue.Text)) : Spacer,
            msg.Length > 0 ? Spacer : null,
            T(total > 1 ? L($"共 {total} 项 · 查看", $"{total} items · View") : L("查看", "View"), 10.5, FontWeight.SemiBold, Hue.Amber),
            new Icon("chevronRight", 9, Hue.Amber.B(), 2.8));
        return new Clickable(() => { _agentSessionsTab = true; st.RequestRebuild(); })
        {
            Child = row,
            Normal = Hue.Amber.WithAlpha(0.08),
            Padding = new Thickness(14, 7),
        };
    }

    // MARK: - 用量视图（双列铺满，无需翻页）

    Control UsageBody(JsonObject data, bool hasAttentionBanner)
    {
        var view = ResolveUsage(data);
        double padV = hasAttentionBanner ? 10 : 13;
        double gap = hasAttentionBanner ? 8 : 10;

        var metrics = V(6,
            Row(6, Fill(AgentMetric(L("请求", "Requests"), $"{view.Calls}", Hue.Text)),
                Fill(AgentMetric(L("预估费用", "Est. Cost"), $"${view.Cost:0.00}", Hue.Text))),
            Row(6, Fill(AgentMetric(L("缓存命中", "Cache Hit"), view.CacheText, Hue.Mint)
                    .Tip(L("缓存读取 Token 占全部输入 Token 的比例", "Cache-read tokens as a share of input tokens"))),
                Fill(AgentMetric(L("输出速度", "Output Speed"), view.Speed > 0 ? $"{view.Speed} tok/s" : "—", Hue.Cyan)
                    .Tip(L("有计时的流式请求中，输出 Token 除以首字后的总生成时间",
                        "Output tokens divided by generation time after the first token, for timed streaming requests")))))
            .VA(VerticalAlignment.Center);

        var leftCol = V(gap,
            Row(14, TokenMixRing(view.Mix, view.Tokens, hasAttentionBanner ? 86 : 94), Fill(metrics)),
            TokenLegend(view.Mix),
            AgentDivider());
        if (view.Days.Length == 7)
        {
            leftCol.Children.Add(Row(6, T(L("近 7 天 Token", "Tokens · Last 7 Days"), 11.5, FontWeight.SemiBold),
                Spacer, T(FormatTokens(view.WeekTokens), 11.5, FontWeight.SemiBold)));
            leftCol.Children.Add(Chart(view.Days, hasAttentionBanner ? 40 : 48));
        }
        leftCol.Margin(14, padV, 14, padV);

        var rightCol = V(gap, ModelSection(view.Models, view.Tokens));
        if (_selectedAgentTool == null && view.Tools.Count > 0)
        {
            rightCol.Children.Add(AgentDivider());
            rightCol.Children.Add(ToolsSection(view.Tools, view.Tokens));
        }
        else if (_selectedAgentTool != null)
        {
            rightCol.Children.Add(AgentDivider());
            rightCol.Children.Add(SelectedToolFooter(_selectedAgentTool, view));
        }
        rightCol.Margin(14, padV, 14, padV);

        return Row(0, Fill(leftCol), AgentVerticalDivider(), Fill(rightCol));
    }

    sealed record ResolvedUsage(long Tokens, int Calls, double Cost, string CacheText, int Speed,
        long[] Mix, JsonArray Models, long[] Days, long WeekTokens, double WeekCost, List<(string App, long Tokens)> Tools);

    static List<(string App, long Tokens)> ActiveTools(JsonObject? data) =>
        (data?["tools"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(row => (App: row["app"]?.GetValue<string>() ?? "", Tokens: row["today"]?["tokens"]?.GetValue<long>() ?? 0))
            .Where(row => row.App.Length > 0 && row.Tokens > 0)
            .OrderByDescending(row => row.Tokens).ThenBy(row => row.App, StringComparer.Ordinal).ToList();

    ResolvedUsage ResolveUsage(JsonObject data)
    {
        var toolsList = ActiveTools(data);
        if (_selectedAgentTool != null &&
            (data["tools"] as JsonArray ?? []).OfType<JsonObject>()
                .FirstOrDefault(r => r["app"]?.GetValue<string>() == _selectedAgentTool) is { } row)
        {
            var today = row["today"] as JsonObject;
            var week = row["week"] as JsonObject;
            var mix = (today?["mix"] as JsonArray ?? []).Select(n => n?.GetValue<long>() ?? 0).ToArray();
            int cacheRaw = today?["cache"]?.GetValue<int>() ?? -1;
            return new ResolvedUsage(
                today?["tokens"]?.GetValue<long>() ?? 0,
                today?["calls"]?.GetValue<int>() ?? 0,
                today?["cost"]?.GetValue<double>() ?? 0,
                cacheRaw >= 0 ? $"{cacheRaw / 10.0:0.0}%" : "—",
                today?["tps"]?.GetValue<int>() ?? 0,
                mix,
                row["models"] as JsonArray ?? [],
                (row["days"] as JsonArray ?? []).Select(n => n?.GetValue<long>() ?? 0).ToArray(),
                week?["tokens"]?.GetValue<long>() ?? 0,
                week?["cost"]?.GetValue<double>() ?? 0,
                toolsList);
        }

        var gToday = data["today"];
        var gWeek = data["week"];
        var details = data["dashboard"];
        var parts = (details?["mix"] as JsonArray ?? []).Select(node => node?.GetValue<long>() ?? 0).ToArray();
        var cache = parts.Length == 4 && (parts[0] > 0 || parts[2] > 0 || parts[3] > 0)
            ? $"{(gToday?["cache"]?.GetValue<int>() ?? 0) / 10.0:0.0}%" : "—";
        return new ResolvedUsage(
            gToday?["tokens"]?.GetValue<long>() ?? 0,
            gToday?["calls"]?.GetValue<int>() ?? 0,
            gToday?["cost"]?.GetValue<double>() ?? 0,
            cache,
            details?["tps"]?.GetValue<int>() ?? 0,
            parts,
            details?["models"] as JsonArray ?? [],
            (data["days"] as JsonArray ?? []).Select(n => n?.GetValue<long>() ?? 0).ToArray(),
            gWeek?["tokens"]?.GetValue<long>() ?? 0,
            gWeek?["cost"]?.GetValue<double>() ?? 0,
            toolsList);
    }

    Control ModelSection(JsonArray models, long total)
    {
        const int limit = 3;
        var items = models.OfType<JsonObject>().ToList();
        int hidden = Math.Max(0, items.Count - limit);
        var visible = _showAllAgentModels ? items.Take(7) : items.Take(limit);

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
        table.Children.Add(ModelRow(L("模型", "Model"), "Token", L("占比", "Share"), L("请求", "Calls")));
        foreach (var entry in visible)
        {
            var name = entry["model"]?.GetValue<string>();
            long count = entry["tokens"]?.GetValue<long>() ?? 0;
            int calls = entry["calls"]?.GetValue<int>() ?? 0;
            double share = (double)count / Math.Max(1, total);
            table.Children.Add(ModelRow(string.IsNullOrEmpty(name) ? L("未知模型", "Unknown Model") : name,
                FormatTokens(count), share is > 0 and < 0.01 ? "<1%" : $"{share:0%}", $"{calls}", share));
        }
        return table;
    }

    Control ToolsSection(List<(string App, long Tokens)> tools, long total)
    {
        var box = V(6, T(L("今日按工具", "By Tool Today"), 11.5, FontWeight.SemiBold));
        foreach (var (app, count) in tools.Take(4))
        {
            var captured = app;
            var name = DisplayLink.ToolName(app);
            box.Children.Add(new Clickable(() => { _selectedAgentTool = captured; st.RequestRebuild(); })
            {
                Child = Row(8, T(name, 10.5, FontWeight.Medium, Hue.Secondary).W(82).Tip(name),
                    Fill(AgentMeter((double)count / Math.Max(1, total), Hue.Progress)),
                    T(FormatTokens(count), 10.5, FontWeight.Medium, Hue.Secondary).MinW(42).HA(HorizontalAlignment.Right)),
            }.Tip(L($"点击只看 {name}", $"Filter to {name}")));
        }
        return box;
    }

    Control SelectedToolFooter(string app, ResolvedUsage view)
    {
        var header = Row(6,
            T(L($"{DisplayLink.ToolName(app)} · 本周", $"{DisplayLink.ToolName(app)} · Week"), 11.5, FontWeight.SemiBold),
            Spacer,
            new Clickable(() => { _selectedAgentTool = null; st.RequestRebuild(); })
            {
                Child = T(L("查看全部 ›", "All Tools ›"), 10.5, FontWeight.SemiBold, Hue.Cyan),
            });
        return V(6, header, Row(8,
            Fill(AgentMetric(L("近 7 天 Token", "7d Tokens"), FormatTokens(view.WeekTokens), Hue.Text)),
            Fill(AgentMetric(L("近 7 天费用", "7d Cost"), $"${view.WeekCost:0.00}", Hue.Text))));
    }

    // MARK: - 会话视图

    static Control SessionsBody(List<AgentSession> sessions)
    {
        var list = V(0);
        foreach (var session in sessions)
        {
            if (list.Children.Count > 0) list.Children.Add(AgentDivider());
            list.Children.Add(SessionRow(session));
        }
        if (sessions.Count == 0)
        {
            list.Children.Add(V(8, new PetView(PetMood.Idle, 31, role: PetRole.Agent).HA(HorizontalAlignment.Center),
                T(L("暂无会话", "No sessions yet"), 12, FontWeight.Medium, Hue.Secondary).HA(HorizontalAlignment.Center))
                .Margin(0, 48, 0, 48));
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

    static Control SessionRow(AgentSession session)
    {
        var (_, label, color) = Status(session.State);
        var project = DisplayLink.Project(session.Cwd);
        var tool = DisplayLink.ToolName(session.Tool);
        var title = session.Title.Length > 0 ? session.Title : project.Length > 0 ? project : tool;
        var context = project.Length == 0 || project == title ? tool : $"{tool} · {project}";
        bool hasPlan = session.State == AgentState.Working && session.Plan.Total > 0;
        var detail = hasPlan && session.Plan.Now.Length > 0 ? session.Plan.Now : session.Message;

        var info = V(4, Row(5, Fill(T(context, 10.5, FontWeight.Medium, Hue.Secondary).Middle().Tip(context)),
            T(label, 10.5, FontWeight.Medium, color)),
            T(title, 12.5, FontWeight.SemiBold).Tip(title));
        if (detail.Length > 0 && detail != title)
        {
            var text = T(detail, 11, color: Hue.Secondary).Tip(detail);
            text.TextWrapping = TextWrapping.Wrap;
            text.MaxLines = 2;
            info.Children.Add(text);
        }
        if (hasPlan)
            info.Children.Add(Row(7, Fill(AgentMeter((double)session.Plan.Done / session.Plan.Total, Hue.Progress)),
                T($"{session.Plan.Done}/{session.Plan.Total}", 10, color: Hue.Secondary, mono: true)));

        var mark = new Border { Width = 3, MinHeight = 23, CornerRadius = new CornerRadius(1.5),
            Background = color.B(), VerticalAlignment = VerticalAlignment.Stretch, Margin = new Thickness(0, 2, 0, 2) };
        var row = Row(9, mark, Fill(info));
        if (session.State != AgentState.Attention) return row.Margin(0, 10, 0, 10);
        return new Border
        {
            Child = row,
            Background = Hue.Amber.WithAlpha(0.06).B(),
            BorderBrush = Hue.Amber.WithAlpha(0.22).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(6, 7),
            Margin = new Thickness(-6, 4, -6, 4),
        };
    }

    // MARK: - 小部件

    static readonly Color[] TokenColors = [Hue.Cyan, Hue.Mint, Hue.Violet, Hue.Amber];

    static Control TokenMixRing(long[] parts, long tokens, double size)
    {
        var ring = new Grid { Width = size, Height = size };
        ring.Children.Add(new TokenRing(parts));
        ring.Children.Add(V(2,
            T(FormatTokens(tokens), 20, FontWeight.SemiBold).HA(HorizontalAlignment.Center),
            T(L("今日 Token", "Tokens Today"), 9, FontWeight.Medium, Hue.Secondary).HA(HorizontalAlignment.Center))
            .VA(VerticalAlignment.Center));
        return ring.Tip(L($"今日共 {tokens} Token", $"{tokens} tokens today"));
    }

    /// 圆环的每一段表示不同类型的 Token，颜色和图例相同。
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
                if (!separated)
                {
                    ctx.DrawEllipse(null, pen, center, radius, radius);
                    break;
                }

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
                    path.ArcTo(At(start + share - gap), new Size(radius, radius), 0,
                        share - 2 * gap > 0.5, SweepDirection.Clockwise);
                    path.EndFigure(false);
                }
                ctx.DrawGeometry(null, pen, arc);
                start += share;
            }
        }
    }

    static Control TokenLegend(long[] parts)
    {
        string[] labels = [L("输入", "Input"), L("输出", "Output"), L("缓存读", "Cache Read"), L("缓存写", "Cache Write")];
        return Row(4, labels.Select((label, i) => (object)Fill(H(3,
            new Border { Width = 5, Height = 5, CornerRadius = new CornerRadius(3), Background = TokenColors[i].B(),
                VerticalAlignment = VerticalAlignment.Center },
            T(label, 9.5, FontWeight.Medium, Hue.Secondary)).HA(HorizontalAlignment.Center)
            .Tip($"{label} · {FormatTokens(parts.ElementAtOrDefault(i))} Token"))).ToArray());
    }

    static Control AgentMetric(string label, string value, Color color) =>
        new Border
        {
            Child = V(2, T(label, 9.5, FontWeight.Medium, Hue.Secondary), T(value, 13.5, FontWeight.SemiBold, color)),
            Background = Hue.W(0.035).B(),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 6),
        };

    static Control ModelRow(string name, string tokens, string share, string calls, double? ratio = null)
    {
        var color = ratio.HasValue ? Hue.Text : Hue.Secondary;
        Control shareCell;
        if (ratio is { } r)
        {
            var pct = T(share, 10.5, FontWeight.Medium, color).W(30);
            pct.TextAlignment = TextAlignment.Right;
            shareCell = Row(4, AgentMeter(r, Hue.Cyan).W(22).VA(VerticalAlignment.Center), pct).W(56);
        }
        else
        {
            var hdr = T(share, 10.5, FontWeight.Medium, color).W(56);
            hdr.TextAlignment = TextAlignment.Right;
            shareCell = hdr;
        }
        return Row(6, Fill(T(name, 10.5, FontWeight.Medium, color).Middle().Tip(name)),
            NumberCell(tokens, 42), shareCell, NumberCell(calls, 32));

        TextBlock NumberCell(string value, double width)
        {
            var cell = T(value, 10.5, FontWeight.Medium, color).W(width);
            cell.TextAlignment = TextAlignment.Right;
            return cell;
        }
    }

    static Control Chart(long[] days, double barHeight)
    {
        var peak = Math.Max(1, days.Max());
        var today = DateTime.Today;
        var todayBrush = Hue.Vertical(Hue.Mint, Hue.Cyan);
        return Row(6, days.Select((value, i) =>
        {
            var date = today.AddDays(i - 6);
            var fill = i == 6 ? todayBrush : Hue.Cyan.WithAlpha(0.38).B();
            var bar = new Grid { Width = 20, Height = barHeight, HorizontalAlignment = HorizontalAlignment.Center };
            bar.Children.Add(new Border { CornerRadius = new CornerRadius(4), Background = Hue.Track.B() });
            if (value > 0)
                bar.Children.Add(new Border { Height = Math.Max(3, barHeight * value / peak), CornerRadius = new CornerRadius(4),
                    Background = fill, VerticalAlignment = VerticalAlignment.Bottom });
            var label = i == 6 ? L("今天", "Today") : $"{date.Day}";
            return Fill(V(4, bar, T(label, 9.5, FontWeight.Medium, i == 6 ? Hue.Cyan : Hue.Secondary)
                .HA(HorizontalAlignment.Center)).Tip($"{date:MMM d} · {FormatTokens(value)} Token"));
        }).Cast<object>().ToArray());
    }

    static Control AgentMeter(double fraction, Color color) =>
        AgentMeter(fraction, color.B());

    static Control AgentMeter(double fraction, IBrush fill) =>
        new SlimBar { Fraction = fraction > 0 ? fraction : null, Fill = fill };

    static string FormatTokens(long count)
    {
        if (count >= 1_000_000) return $"{count / 1_000_000.0:0.0}M";
        if (count >= 1_000) return $"{count / 1_000.0:0}k";
        return $"{count}";
    }
}
