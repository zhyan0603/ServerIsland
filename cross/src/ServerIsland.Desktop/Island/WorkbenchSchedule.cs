using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ServerIsland.Core;
using ServerIsland.Desktop.Ui;
using static ServerIsland.Core.Lang;
using static ServerIsland.Desktop.Ui.Kit;

namespace ServerIsland.Desktop.Island;

public enum ScheduleMode { Timeline, Calendar }

public sealed class WorkbenchScheduleState
{
    public ScheduleMode Mode = ScheduleMode.Timeline;
    /// 1=24h, 3=3d, 7=7d, 14=14d, 28=28d, 0=全部
    public int Horizon = 7;
    public Guid? HostFilter;
    public bool StarredOnly;
    public bool AtRiskOnly;
    public bool IncludeTimeLimits;
    public DateTime? SelectedDay;
    public Vector ScrollOffset;
}

/// 工作台大屏「预计完成」排期看板：
/// 默认展示甘特时间轴视图（可切到大日历网格），完全复用已有快照中的真实速度 ETA，不发额外 SSH。
/// 另提供默认关闭的轻开关，按需以虚线叠加无进度作业的调度时限上限，绝不与真实进度混淆。与 Swift 版 WorkbenchSchedule.swift 对应。
public sealed class WorkbenchScheduleView(MonitorEngine engine, ConfigStore store, WorkbenchScheduleState s, Action rebuild)
{
    sealed record Entry(HostConfig Host, RemoteJob Job, DateTime Finish, double Remaining,
                        DateTime? LimitDate, double? Overrun, bool IsTimeLimitOnly, bool Starred);
    sealed record TimeTick(double Fraction, string Label);

    static readonly int[] TimelineHorizons = [1, 3, 7, 14, 0];
    static readonly int[] CalendarHorizons = [7, 14, 28];

    int CalendarDaysCount => s.Horizon is 14 or 28 ? s.Horizon : 7;

    static double? HorizonSeconds(int h) => h == 0 ? null : h * 86_400.0;

    static string HorizonLabel(int h) => h switch
    {
        1 => L("24 小时", "24h"),
        3 => L("3 天", "3d"),
        7 => L("7 天", "7d"),
        14 => L("14 天", "14d"),
        28 => L("28 天", "28d"),
        _ => L("全部", "All"),
    };

    List<Entry> BuildEntries(DateTime now, string query)
    {
        var outList = new List<Entry>();
        var q = query.Trim();
        foreach (var (host, snap) in engine.OrderedHosts)
        {
            if (host.Paused || snap.Health.IsProblem) continue;
            if (s.HostFilter is { } hf && hf != host.Id) continue;
            if (snap.LastUpdate is not { } sample) continue;
            foreach (var job in snap.Jobs)
            {
                if (job.State != JobState.Running) continue;
                bool starred = engine.IsStarred(host.Id, job.Id);
                if (s.StarredOnly && !starred) continue;
                if (q.Length > 0)
                {
                    bool hit = host.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || job.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || job.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || (job.Workdir?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                        || (job.App?.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
                    if (!hit) continue;
                }
                double quiet = job.App?.UpdatedAt is { } u ? (sample - u).TotalSeconds : 0;
                bool stalled = job.App is { Finished: false }
                    && quiet >= Math.Max(store.Settings.StalledMinutes * 60, store.Interval(host) * 10);
                DateTime? limitDate = job.Limit is { } lim && job.Elapsed is { } el && lim > el
                    ? sample.AddSeconds(lim - el) : null;
                if (!stalled && job.Eta is { } eta && double.IsFinite(eta) && eta > 0 && job.App?.HasTarget == true)
                {
                    var finish = sample.AddSeconds(eta);
                    if (finish > now)
                    {
                        var entry = new Entry(host, job, finish, (finish - now).TotalSeconds, limitDate, job.Overrun, false, starred);
                        if (!s.AtRiskOnly || entry.Overrun != null) outList.Add(entry);
                    }
                }
                else if (s.IncludeTimeLimits && limitDate is { } ld && ld > now && !s.AtRiskOnly)
                {
                    outList.Add(new Entry(host, job, ld, (ld - now).TotalSeconds, ld, null, true, starred));
                }
            }
        }
        return outList.OrderBy(e => e.Finish).ToList();
    }

    double EffectiveSpan(List<Entry> entries)
    {
        if (HorizonSeconds(s.Horizon) is { } fixedSpan) return fixedSpan;
        double maxRem = entries.Count > 0 ? entries.Max(e => e.Remaining) : 86_400;
        return Math.Max(3600 * 4, maxRem * 1.12);
    }

    public Control Build(string query, Action<HostConfig, RemoteJob> onOpen)
    {
        var now = DateTime.Now;
        var allEntries = BuildEntries(now, query);
        double span = EffectiveSpan(allEntries);
        List<Entry> visible;
        if (s.Mode == ScheduleMode.Calendar)
        {
            var today = now.Date;
            var end = today.AddDays(CalendarDaysCount);
            visible = allEntries.Where(e => e.Finish >= today && e.Finish < end).ToList();
        }
        else if (HorizonSeconds(s.Horizon) is { } limit)
        {
            visible = allEntries.Where(e => e.Remaining <= limit).ToList();
        }
        else
        {
            visible = allEntries;
        }
        int laterCount = Math.Max(0, allEntries.Count - visible.Count);

        var body = s.Mode == ScheduleMode.Timeline
            ? TimelineCard(now, span, visible, laterCount, onOpen)
            : CalendarSection(now, visible, laterCount, onOpen);
        var scroll = WorkbenchWindow.ScrollArea(V(16, body).Margin(0, 0, 0, 12));
        var restore = s.ScrollOffset;
        scroll.ScrollChanged += (_, _) => s.ScrollOffset = scroll.Offset;
        Dispatcher.UIThread.Post(() => scroll.Offset = restore, DispatcherPriority.Loaded);

        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,16,Auto,16,*") };
        var summary = SummaryStrip(now, allEntries, onOpen);
        var controls = ControlsBar();
        Grid.SetRow(controls, 2);
        Grid.SetRow(scroll, 4);
        grid.Children.Add(summary);
        grid.Children.Add(controls);
        grid.Children.Add(scroll);
        return grid;
    }

    // —— 顶部 3 项摘要卡 ——

    Control SummaryStrip(DateTime now, List<Entry> entries, Action<HostConfig, RemoteJob> onOpen)
    {
        var todayEnd = now.Date.AddDays(1);
        var next = entries.FirstOrDefault(e => !e.IsTimeLimitOnly) ?? entries.FirstOrDefault();
        int todayCount = entries.Count(e => e.Finish < todayEnd && !e.IsTimeLimitOnly);
        int riskCount = entries.Count(e => e.Overrun != null);

        var nextText = V(2, T(L("下一个完成", "Next to Finish"), 11, FontWeight.Medium, Hue.Secondary));
        if (next != null)
        {
            nextText.Children.Add(Row(6, Fill(T(next.Job.Name, 15, FontWeight.SemiBold).Middle()),
                T(L("约 ", "in ") + Format.ShortDuration(next.Remaining), 12.5, FontWeight.SemiBold, Hue.Mint)));
            nextText.Children.Add(T(next.Host.DisplayName + " · " + LocalTimeLabel(next.Finish, now), 11, color: Hue.Tertiary));
        }
        else
        {
            nextText.Children.Add(T(L("暂无预计完成任务", "No active estimates"), 14, FontWeight.Medium, Hue.Tertiary));
        }

        var nextContent = Row(12,
            RoundedCard(new Icon("flag", 15, Hue.Mint.B(), 2.4), 18, Hue.Mint.WithAlpha(0.12), 10).W(36).Hgt(36),
            Fill(nextText.VA(VerticalAlignment.Center)));
        Border nextCard = next != null
            ? new Clickable(() => onOpen(next.Host, next.Job)) { Normal = Hue.Card, Hover = Hue.SurfaceHover }
            : new Border { Background = Hue.Card.B() };
        nextCard.Child = nextContent;
        nextCard.CornerRadius = new CornerRadius(14);
        nextCard.Padding = new Thickness(14, 12);
        nextCard.MinHeight = 72;
        nextCard.BorderBrush = Hue.CardBorder.B();
        nextCard.BorderThickness = new Thickness(1);
        if (Hue.IsLight) nextCard.BoxShadow = new BoxShadows(new BoxShadow { Blur = 10, OffsetY = 2, Color = Hue.CardShadow });

        var dueToday = SummaryStatCard("sun", L("今日预计完成", "Due Today"), $"{todayCount}",
            L("以本地午夜前为准", "Before local midnight"), Hue.Cyan, false, () =>
            {
                s.Mode = ScheduleMode.Timeline;
                s.Horizon = 1;
                s.AtRiskOnly = false;
                rebuild();
            });
        var risk = SummaryStatCard("warning", L("时限风险", "Overrun Risk"), $"{riskCount}",
            riskCount > 0 ? L("按当前速度将超出时限", "May exceed time limit") : L("全部在时限内", "All within limits"),
            riskCount > 0 ? Hue.Coral : Hue.Secondary, s.AtRiskOnly, () =>
            {
                s.AtRiskOnly = !s.AtRiskOnly;
                rebuild();
            });
        return Row(12, Fill(nextCard), dueToday, risk);
    }

    static Control SummaryStatCard(string icon, string title, string value, string subtitle, Color tint, bool active, Action action)
    {
        var card = new Clickable(action)
        {
            Width = 218, MinHeight = 72,
            Normal = Hue.Card, Hover = Hue.SurfaceHover,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 10),
            BorderBrush = (active ? tint : Hue.CardBorder).B(),
            BorderThickness = new Thickness(active ? 1.5 : 1),
            Child = Row(12,
                RoundedCard(new Icon(icon, 14, tint.B(), 2.4), 18, tint.WithAlpha(0.12), 11).W(36).Hgt(36),
                Fill(V(2, T(title, 11, FontWeight.Medium, Hue.Secondary),
                    T(value, 22, FontWeight.SemiBold),
                    T(subtitle, 10.5, color: Hue.Tertiary)).VA(VerticalAlignment.Center))),
        };
        if (Hue.IsLight) card.BoxShadow = new BoxShadows(new BoxShadow { Blur = 10, OffsetY = 2, Color = Hue.CardShadow });
        return card;
    }

    // —— 顶部控制栏 ——

    Control ControlsBar()
    {
        var modeSwitch = H(2);
        foreach (var (m, icon, label) in new[] {
            (ScheduleMode.Timeline, "timeline", L("时间轴", "Timeline")),
            (ScheduleMode.Calendar, "calendar", L("日历", "Calendar")) })
        {
            bool on = s.Mode == m;
            var captured = m;
            modeSwitch.Children.Add(new Clickable(() =>
            {
                s.Mode = captured;
                s.SelectedDay = null;
                if (captured == ScheduleMode.Calendar && s.Horizon is not (7 or 14 or 28)) s.Horizon = 7;
                rebuild();
            })
            {
                Normal = on ? Hue.SurfaceStrong : Colors.Transparent,
                Hover = Hue.SurfaceHover,
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 0),
                Height = 26,
                Child = H(5, new Icon(icon, 11, (on ? Hue.Text : Hue.Secondary).B(), 2.4),
                    T(label, 12, on ? FontWeight.SemiBold : FontWeight.Medium, on ? Hue.Text : Hue.Secondary)),
            });
        }
        var modePill = new Border
        {
            Background = Hue.Surface.B(),
            BorderBrush = Hue.Hairline.B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(2),
            Child = modeSwitch,
        };

        var horizons = s.Mode == ScheduleMode.Calendar ? CalendarHorizons : TimelineHorizons;
        var hSwitch = H(2);
        foreach (var h in horizons)
        {
            bool on = s.Horizon == h;
            var captured = h;
            hSwitch.Children.Add(new Clickable(() => { s.Horizon = captured; s.SelectedDay = null; rebuild(); })
            {
                Normal = on ? Hue.SurfaceStrong : Colors.Transparent,
                Hover = Hue.SurfaceHover,
                CornerRadius = new CornerRadius(100),
                Padding = new Thickness(9, 0),
                Height = 26,
                Child = T(HorizonLabel(h), 11.5, on ? FontWeight.SemiBold : FontWeight.Medium, on ? Hue.Text : Hue.Secondary),
            });
        }
        var horizonPill = new Border
        {
            Background = Hue.Surface.B(),
            BorderBrush = Hue.Hairline.B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(100),
            Padding = new Thickness(2),
            Child = hSwitch,
        };

        var starBtn = new Clickable(() => { s.StarredOnly = !s.StarredOnly; rebuild(); })
        {
            Normal = s.StarredOnly ? Hue.Amber.WithAlpha(0.16) : Hue.Surface,
            Hover = s.StarredOnly ? Hue.Amber.WithAlpha(0.24) : Hue.SurfaceHover,
            BorderBrush = (s.StarredOnly ? Hue.Amber.WithAlpha(0.35) : Hue.Hairline).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(100),
            Padding = new Thickness(9, 0),
            Height = 26,
            Child = H(4, new Icon(s.StarredOnly ? "starFill" : "star", 10, (s.StarredOnly ? Hue.Amber : Hue.Secondary).B()),
                T(L("关注", "Starred"), 11.5, FontWeight.Medium, s.StarredOnly ? Hue.Amber : Hue.Secondary)),
        };

        var limitCheck = new Border
        {
            Width = 12, Height = 12, CornerRadius = new CornerRadius(3),
            Background = (s.IncludeTimeLimits ? Hue.Cyan : Colors.Transparent).B(),
            BorderBrush = (s.IncludeTimeLimits ? Hue.Cyan : Hue.Tertiary).B(),
            BorderThickness = new Thickness(1.2),
            Child = s.IncludeTimeLimits ? new Icon("check", 8.5, Brushes.White, 2.8) { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } : null,
        };
        var limitBtn = new Clickable(() => { s.IncludeTimeLimits = !s.IncludeTimeLimits; rebuild(); })
        {
            Normal = s.IncludeTimeLimits ? Hue.Cyan.WithAlpha(0.12) : Hue.Surface,
            Hover = s.IncludeTimeLimits ? Hue.Cyan.WithAlpha(0.20) : Hue.SurfaceHover,
            BorderBrush = (s.IncludeTimeLimits ? Hue.Cyan.WithAlpha(0.30) : Hue.Hairline).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(100),
            Padding = new Thickness(9, 0),
            Height = 26,
            Child = H(5, limitCheck,
                T(L("含无进度时限", "Show time limits"), 11.5, FontWeight.Medium, s.IncludeTimeLimits ? Hue.Text : Hue.Secondary)),
        }.Tip(L("对没有识别到真实软件进度的作业，用虚线单独标出调度系统的最晚时限（不等同于实际完成时间）",
                "Show dashed scheduler time-limit ceilings for jobs without real software progress (not actual completion estimates)"));

        return Row(10, modePill, horizonPill, Spacer, HostFilterMenu(), starBtn, limitBtn);
    }

    Control HostFilterMenu()
    {
        var hosts = engine.OrderedHosts.Select(x => x.Host).ToList();
        var title = hosts.FirstOrDefault(h => h.Id == s.HostFilter)?.DisplayName ?? L("全部服务器", "All Servers");
        var fg = s.HostFilter == null ? Hue.Secondary : Hue.Cyan;
        Clickable? btn = null;
        btn = new Clickable(() =>
        {
            var menu = new ContextMenu();
            void Add(string label, bool check, Action act)
            {
                var mi = new MenuItem { Header = (check ? "✓  " : "    ") + label };
                mi.Click += (_, _) => act();
                menu.Items.Add(mi);
            }
            Add(L("全部服务器", "All Servers"), s.HostFilter == null, () => { s.HostFilter = null; rebuild(); });
            if (hosts.Count > 0) menu.Items.Add(new Separator());
            foreach (var h in hosts)
            {
                var id = h.Id;
                Add(h.DisplayName, s.HostFilter == id, () => { s.HostFilter = id; rebuild(); });
            }
            menu.Open(btn!);
        })
        {
            Normal = s.HostFilter == null ? Hue.Surface : Hue.Cyan.WithAlpha(0.14),
            Hover = s.HostFilter == null ? Hue.SurfaceHover : Hue.Cyan.WithAlpha(0.22),
            BorderBrush = (s.HostFilter == null ? Hue.Hairline : Hue.Cyan.WithAlpha(0.35)).B(),
            BorderThickness = new Thickness(0.75),
            CornerRadius = new CornerRadius(100),
            Padding = new Thickness(10, 0),
            Height = 26,
            Child = H(5, new Icon("server", 10, fg.B()), T(title, 11.5, FontWeight.Medium, fg).Middle(), new Icon("chevronDown", 8.5, fg.B(), 2.8)),
        };
        return btn;
    }

    // —— 视图 A：甘特时间轴 ——

    Control TimelineCard(DateTime now, double span, List<Entry> entries, int laterCount, Action<HostConfig, RemoteJob> onOpen)
    {
        if (entries.Count == 0)
            return WorkbenchPanel(EmptyScheduleView(laterCount), 16, 18);

        var ticks = MakeTicks(now, span);
        var col = V(0);
        var finishHead = T(L("预计完成", "Est. Finish"), 11.5, FontWeight.SemiBold, Hue.Secondary).W(118);
        finishHead.TextAlignment = TextAlignment.Right;
        col.Children.Add(Row(14,
            T(L("任务与进度", "Job & Progress"), 11.5, FontWeight.SemiBold, Hue.Secondary).W(242),
            Fill(new TicksHeader(ticks) { Height = 22 }),
            finishHead)
            .Margin(0, 0, 0, 10));

        foreach (var entry in entries)
        {
            col.Children.Add(new Border { Height = 1, Background = Hue.Hairline.B() });
            col.Children.Add(TimelineRow(entry, now, span, ticks, onOpen));
        }

        if (laterCount > 0)
        {
            col.Children.Add(new Border { Height = 1, Background = Hue.Hairline.B() });
            col.Children.Add(new Clickable(() => { s.Horizon = 0; rebuild(); })
            {
                Padding = new Thickness(8, 4),
                CornerRadius = new CornerRadius(6),
                Child = T(L($"还有 {laterCount} 项更晚结束 · 查看全部", $"{laterCount} more finishing later · Show all"), 12, FontWeight.Medium, Hue.Cyan),
            }.HA(HorizontalAlignment.Center).Margin(0, 12, 0, 0));
        }

        var legend = Row(16,
            LegendDot(Hue.Mint, L("实时进度推算", "Live ETA")),
            LegendDot(Hue.Coral, L("竖线 = 触达时限（可能超时）", "Vertical bar = Time limit (overrun risk)")),
            s.IncludeTimeLimits ? LegendDot(Hue.Tertiary, L("虚线 = 仅调度时限上限", "Dashed = Time-limit ceiling only")) : null,
            Spacer,
            T(L("本地时间", "Local time"), 10.5, color: Hue.Tertiary));
        col.Children.Add(legend.Margin(0, 14, 0, 0));
        return WorkbenchPanel(col, 16, 18);
    }

    Control TimelineRow(Entry entry, DateTime now, double span, List<TimeTick> ticks, Action<HostConfig, RemoteJob> onOpen)
    {
        double ratio = Math.Clamp(entry.Remaining / Math.Max(span, 1), 0.02, 1);
        double? limitRatio = entry.LimitDate is { } ld ? Math.Clamp((ld - now).TotalSeconds / Math.Max(span, 1), 0.01, 1) : null;
        bool hasOverrun = entry.Overrun != null && limitRatio != null && limitRatio.Value < ratio;

        Control dot = entry.Starred
            ? new Icon("starFill", 10, Hue.Amber.B())
            : new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), Background = (entry.IsTimeLimitOnly ? Hue.Tertiary : hasOverrun ? Hue.Coral : Hue.Mint).B() };

        var titleLine = Row(6, Fill(T(entry.Job.Name, 13, FontWeight.SemiBold).Middle()),
            entry.IsTimeLimitOnly ? Capsule(T(L("时限", "Limit"), 9.5, FontWeight.SemiBold, Hue.Tertiary), Hue.Surface, 5, 1)
            : entry.Job.Progress is { } p ? T(Format.Percent(p), 11, FontWeight.SemiBold, Hue.Mint) : null);
        var subText = entry.Job.App?.SpeedLabel ?? entry.Job.App?.Summary ?? "";
        var subLine = Row(6, Capsule(T(entry.Host.DisplayName, 10.5, FontWeight.Medium, Hue.Cyan), Hue.Cyan.WithAlpha(0.12), 6, 1),
            subText.Length > 0 ? Fill(T(subText, 10.5, color: Hue.Tertiary)) : null);
        var left = Row(7, new Border { Width = 12, Child = dot.HA(HorizontalAlignment.Center).VA(VerticalAlignment.Center) },
            Fill(V(3, titleLine, subLine))).W(242);

        var bar = new GanttBar(ratio, limitRatio, hasOverrun, entry.IsTimeLimitOnly, entry.Job.Progress ?? 0, ticks) { Height = 36 };

        var right = V(2,
            T(LocalTimeLabel(entry.Finish, now), 12, FontWeight.SemiBold,
                entry.IsTimeLimitOnly ? Hue.Secondary : hasOverrun ? Hue.Coral : Hue.Text).HA(HorizontalAlignment.Right),
            entry.Overrun is { } extra
                ? T(L("超时约 ", "Over ") + Format.ShortDuration(extra), 10.5, FontWeight.SemiBold, Hue.Coral).HA(HorizontalAlignment.Right)
                : T(L("还需 ", "in ") + Format.ShortDuration(entry.Remaining), 10.5, FontWeight.Medium, Hue.Secondary).HA(HorizontalAlignment.Right))
            .W(118).VA(VerticalAlignment.Center);

        return new Clickable(() => onOpen(entry.Host, entry.Job))
        {
            Normal = Colors.Transparent, Hover = Hue.SurfaceHover,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4, 10),
            Child = Row(14, left, Fill(bar), right),
        }.Tip(RowHelp(entry, now));
    }

    // —— 视图 B：大日历网格 + 当日详情 ——

    Control CalendarSection(DateTime now, List<Entry> entries, int laterCount, Action<HostConfig, RemoteJob> onOpen)
    {
        var today = now.Date;
        int count = CalendarDaysCount;
        var days = Enumerable.Range(0, count).Select(d => today.AddDays(d)).ToList();
        var grouped = entries.GroupBy(e => e.Finish.Date).ToDictionary(g => g.Key, g => g.ToList());
        var activeDay = s.SelectedDay is { } sd && days.Contains(sd) ? sd : (DateTime?)null;
        var detailEntries = activeDay is { } ad ? (grouped.GetValueOrDefault(ad) ?? []) : entries;

        // 星期头 + 日历网格
        var culture = CultureInfo.GetCultureInfo(L("zh-CN", "en-US"));
        var weekHeader = new Grid { ColumnSpacing = 8 };
        for (int c = 0; c < 7; c++)
        {
            weekHeader.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            var d = days[c];
            var txt = T(d == today ? L("今天", "Today") : d.ToString("ddd", culture), 11, FontWeight.SemiBold, d == today ? Hue.Mint : Hue.Secondary)
                .HA(HorizontalAlignment.Center);
            Grid.SetColumn(txt, c);
            weekHeader.Children.Add(txt);
        }

        int rows = (days.Count + 6) / 7;
        var calGrid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        for (int c = 0; c < 7; c++) calGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        for (int r = 0; r < rows; r++) calGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        for (int i = 0; i < days.Count; i++)
        {
            var day = days[i];
            var items = grouped.GetValueOrDefault(day) ?? [];
            var cell = CalendarCell(day, today, items, activeDay == day, count == 7);
            Grid.SetRow(cell, i / 7);
            Grid.SetColumn(cell, i % 7);
            calGrid.Children.Add(cell);
        }
        var calCard = WorkbenchPanel(V(8, weekHeader, calGrid), 16, 16);

        // 当日/范围明细卡
        var heading = activeDay is { } selDay ? DayHeading(selDay, today) : L("日程明细", "Scheduled Finishes");
        Control? trailing = activeDay != null
            ? new Clickable(() => { s.SelectedDay = null; rebuild(); })
            {
                Padding = new Thickness(6, 2), CornerRadius = new CornerRadius(6),
                Child = T(L("显示全部日期", "Show All Dates"), 12, FontWeight.Medium, Hue.Cyan),
            }
            : laterCount > 0 ? new Clickable(() => { s.Mode = ScheduleMode.Timeline; s.Horizon = 0; rebuild(); })
            {
                Padding = new Thickness(6, 2), CornerRadius = new CornerRadius(6),
                Child = T(L($"还有 {laterCount} 项更晚 · 切到时间轴查看", $"{laterCount} later · View in Timeline"), 12, FontWeight.Medium, Hue.Cyan),
            } : null;

        var detailCol = V(0, Row(8, T(heading, 15, FontWeight.SemiBold), T($"{detailEntries.Count}", 12.5, FontWeight.Medium, Hue.Secondary), Spacer, trailing).Margin(0, 0, 0, 10));
        if (detailEntries.Count == 0)
        {
            detailCol.Children.Add(T(L("这一天没有预计完成的任务", "No jobs estimated to finish on this day"), 12.5, color: Hue.Secondary)
                .HA(HorizontalAlignment.Center).Margin(0, 28, 0, 28));
        }
        else
        {
            foreach (var entry in detailEntries)
            {
                detailCol.Children.Add(new Border { Height = 1, Background = Hue.Hairline.B() });
                detailCol.Children.Add(DayDetailRow(entry, now, onOpen));
            }
        }
        return V(16, calCard, WorkbenchPanel(detailCol, 16, 18));
    }

    Control CalendarCell(DateTime day, DateTime today, List<Entry> items, bool selected, bool weekView)
    {
        int maxChips = weekView ? 3 : 2;
        bool hasRisk = items.Any(e => e.Overrun != null);
        var badgeTint = hasRisk ? Hue.Coral : Hue.Mint;
        var col = V(5, Row(4,
            T($"{day.Month}/{day.Day}", 11.5, day == today ? FontWeight.Bold : FontWeight.SemiBold,
                day == today ? Hue.Mint : items.Count == 0 ? Hue.Tertiary : Hue.Text),
            Spacer,
            items.Count > 0 ? Capsule(T($"{items.Count}", 10, FontWeight.SemiBold, badgeTint), badgeTint.WithAlpha(0.14), 5, 1) : null));

        foreach (var item in items.Take(maxChips))
        {
            var tint = item.Overrun != null ? Hue.Coral : item.IsTimeLimitOnly ? Hue.Secondary : Hue.Mint;
            var chip = new Border
            {
                Background = tint.WithAlpha(item.IsTimeLimitOnly ? 0.08 : 0.13).B(),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5, 2.5),
                Child = Row(4,
                    new Border { Width = 4.5, Height = 4.5, CornerRadius = new CornerRadius(2.5), Background = tint.B() },
                    T(item.Finish.ToString("HH:mm", CultureInfo.InvariantCulture), 9.5, FontWeight.Medium, tint, mono: true),
                    Fill(T(item.Job.Name, 10, FontWeight.Medium))),
            };
            col.Children.Add(chip);
        }
        if (items.Count > maxChips)
            col.Children.Add(T(L($"+{items.Count - maxChips} 项", $"+{items.Count - maxChips} more"), 9.5, FontWeight.Medium, Hue.Tertiary));

        return new Clickable(() => { s.SelectedDay = selected ? null : day; rebuild(); })
        {
            MinHeight = weekView ? 112 : 84,
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(10),
            Normal = selected ? Hue.Mint.WithAlpha(0.11) : Hue.Surface,
            Hover = selected ? Hue.Mint.WithAlpha(0.16) : Hue.SurfaceHover,
            BorderBrush = (selected ? Hue.Mint : day == today ? Hue.Mint.WithAlpha(0.35) : Hue.Hairline).B(),
            BorderThickness = new Thickness(selected ? 1.5 : 0.75),
            Child = col.VA(VerticalAlignment.Top),
        };
    }

    Control DayDetailRow(Entry entry, DateTime now, Action<HostConfig, RemoteJob> onOpen)
    {
        var timeTint = entry.Overrun != null ? Hue.Coral : entry.IsTimeLimitOnly ? Hue.Secondary : Hue.Mint;
        Control dot = entry.Starred
            ? new Icon("starFill", 10, Hue.Amber.B())
            : new Border { Width = 5.5, Height = 5.5, CornerRadius = new CornerRadius(3), Background = (entry.IsTimeLimitOnly ? Hue.Tertiary : entry.Overrun != null ? Hue.Coral : Hue.Mint).B() };

        var info = V(2, T(entry.Job.Name, 13, FontWeight.SemiBold));
        if (!string.IsNullOrEmpty(entry.Job.App?.Summary))
            info.Children.Add(T(entry.Job.App.Summary, 11, color: Hue.Secondary));
        else if (entry.IsTimeLimitOnly)
            info.Children.Add(T(L("按调度时限推算的最晚结束时间", "Latest end from scheduler time limit"), 11, color: Hue.Tertiary));

        Control? prog = entry.Job.Progress is { } p
            ? Row(6, new SlimBar { Fraction = Math.Clamp(p, 0, 1), BarHeight = 5 }.W(72),
                  T(Format.Percent(p), 11.5, FontWeight.SemiBold, Hue.Mint)).W(118)
            : null;
        var remText = T(L("还需 ", "in ") + Format.ShortDuration(entry.Remaining), 11.5, FontWeight.Medium, Hue.Secondary).W(84);
        remText.TextAlignment = TextAlignment.Right;
        Control rem = entry.Overrun is { } extra
            ? Capsule(T(L("超限约 ", "Over ") + Format.ShortDuration(extra), 11, FontWeight.SemiBold, Hue.Coral), Hue.Coral.WithAlpha(0.14), 7, 2)
            : remText;

        return new Clickable(() => onOpen(entry.Host, entry.Job))
        {
            Normal = Colors.Transparent, Hover = Hue.SurfaceHover,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4, 10),
            Child = Row(12,
                T(LocalTimeLabel(entry.Finish, now), 12, FontWeight.SemiBold, timeTint, mono: true).W(96),
                new Border { Width = 14, Child = dot.HA(HorizontalAlignment.Center).VA(VerticalAlignment.Center) },
                Fill(info),
                Capsule(T(entry.Host.DisplayName, 11, FontWeight.Medium, Hue.Cyan), Hue.Cyan.WithAlpha(0.12), 7, 2),
                prog, rem,
                new Icon("chevronRight", 10, Hue.Tertiary.B())),
        };
    }

    // —— 辅助 ——

    Control EmptyScheduleView(int laterCount)
    {
        var btns = H(10);
        if (laterCount > 0)
            btns.Children.Add(PillButton(L($"查看全部 {laterCount} 项", $"Show All {laterCount}"), Hue.Mint, () => { s.Horizon = 0; rebuild(); }));
        if (!s.IncludeTimeLimits)
            btns.Children.Add(PillButton(L("叠加显示无进度时限", "Show Time-Limit Ceilings"), Hue.Cyan, () => { s.IncludeTimeLimits = true; rebuild(); }));
        var hint = new TextBlock
        {
            Text = L("识别到 NEP / GPUMD / VASP / LAMMPS 或自定义规则的目标步数后，会自动推算完成时刻。",
                     "Jobs with recognized target steps (NEP / GPUMD / VASP / LAMMPS or custom rules) appear here automatically."),
            FontFamily = Hue.Sans, FontSize = 11.5, Foreground = Hue.Tertiary.B(),
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 420,
        };
        var col = V(10,
            new PetView(PetMood.Idle, 36).HA(HorizontalAlignment.Center),
            T(laterCount > 0
                ? L("当前时间范围内没有预计完成的任务", "No jobs finishing within this range")
                : L("暂无带真实进度速度的任务", "No jobs with reliable speed-based estimates"), 13.5, FontWeight.Medium, Hue.Secondary).HA(HorizontalAlignment.Center),
            hint.HA(HorizontalAlignment.Center));
        if (btns.Children.Count > 0) col.Children.Add(btns.HA(HorizontalAlignment.Center).Margin(0, 4, 0, 0));
        return col.Margin(0, 48, 0, 48);
    }

    static Control LegendDot(Color color, string text) =>
        H(5, new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), Background = color.B() }, T(text, 10.5, color: Hue.Tertiary));

    static List<TimeTick> MakeTicks(DateTime now, double span)
    {
        var list = new List<TimeTick> { new(0, L("现在", "Now")) };
        for (int i = 1; i <= 4; i++)
        {
            double frac = i / 4.0;
            var d = now.AddSeconds(span * frac);
            list.Add(new(frac, span <= 86_400 ? d.ToString("HH:mm", CultureInfo.InvariantCulture) : ShortDateClock(d, now)));
        }
        return list;
    }

    static string ShortDateClock(DateTime d, DateTime now)
    {
        if (d.Date == now.Date) return L("今天 ", "Today ") + d.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (d.Date == now.Date.AddDays(1)) return L("明天 ", "Tmrw ") + d.ToString("HH:mm", CultureInfo.InvariantCulture);
        return d.ToString("MM/dd HH:00", CultureInfo.InvariantCulture);
    }

    static string LocalTimeLabel(DateTime d, DateTime now)
    {
        if (d.Date == now.Date) return L("今天 ", "Today ") + d.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (d.Date == now.Date.AddDays(1)) return L("明天 ", "Tmrw ") + d.ToString("HH:mm", CultureInfo.InvariantCulture);
        return d.ToString("MM/dd HH:mm", CultureInfo.InvariantCulture);
    }

    static string DayHeading(DateTime day, DateTime today)
    {
        var md = $"{day.Month}/{day.Day}";
        return day.Date == today.Date ? L($"今天（{md}）预计完成", $"Due Today ({md})") : L($"{md} 预计完成", $"Due on {md}");
    }

    static string RowHelp(Entry entry, DateTime now)
    {
        var lines = new List<string>
        {
            $"{entry.Job.Name} · {entry.Host.DisplayName}",
            L("预计完成：", "Estimated finish: ") + LocalTimeLabel(entry.Finish, now)
                + "（" + L("还需 ", "in ") + Format.ShortDuration(entry.Remaining) + "）",
        };
        if (entry.Overrun is { } extra)
            lines.Add(L("⚠ 按当前速度预计超出时限约 ", "⚠ Projected to exceed time limit by ") + Format.ShortDuration(extra));
        return string.Join('\n', lines);
    }

    /// 甘特时间刻度头：与下方竖向参考线精确对齐。
    sealed class TicksHeader(List<TimeTick> ticks) : Control
    {
        readonly bool _light = Hue.IsLight;

        public override void Render(DrawingContext ctx)
        {
            using (Hue.Scope(_light))
            {
                double w = Bounds.Width, h = Bounds.Height;
                for (int i = 0; i < ticks.Count; i++)
                {
                    var t = ticks[i];
                    var ft = new FormattedText(t.Label, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                        new Typeface(Hue.Sans, FontStyle.Normal, i == 0 ? FontWeight.SemiBold : FontWeight.Medium),
                        10.5, (i == 0 ? Hue.Mint : Hue.Tertiary).B());
                    double x = i == 0 ? 0 : i == ticks.Count - 1 ? Math.Max(0, w - ft.Width) : Math.Clamp(w * t.Fraction - ft.Width / 2, 0, Math.Max(0, w - ft.Width));
                    ctx.DrawText(ft, new Point(x, (h - ft.Height) / 2));
                }
            }
        }
    }

    /// 甘特进度条 + 纵向时间辅助线 + 时限红线 / 虚线时限上限。
    sealed class GanttBar(double ratio, double? limitRatio, bool hasOverrun, bool isTimeLimitOnly, double progressFrac, List<TimeTick> ticks) : Control
    {
        readonly bool _light = Hue.IsLight;

        public override void Render(DrawingContext ctx)
        {
            using (Hue.Scope(_light))
            {
                double w = Bounds.Width, h = Bounds.Height;
                if (w <= 0) return;

                // 纵向时间辅助线
                for (int i = 0; i < ticks.Count; i++)
                {
                    double x = w * ticks[i].Fraction;
                    ctx.DrawRectangle((i == 0 ? Hue.Mint.WithAlpha(0.45) : Hue.Hairline).B(), null,
                        new Rect(x, 0, i == 0 ? 1.5 : 1, h));
                }

                double barH = 16;
                double barY = (h - barH) / 2;
                double barW = Math.Max(12, w * ratio);

                // 背景轨道
                ctx.DrawRectangle(Hue.Surface.B(), null, new RoundedRect(new Rect(0, barY, w, barH), 6));

                if (isTimeLimitOnly)
                {
                    var pen = new Pen(Hue.Tertiary.WithAlpha(0.55).B(), 1, new DashStyle([4, 3], 0));
                    ctx.DrawRectangle(Hue.Track.B(), pen, new RoundedRect(new Rect(0, barY, barW, barH), 6));
                }
                else if (hasOverrun && limitRatio is { } lr)
                {
                    double safeW = Math.Max(6, w * lr);
                    var clip = new RoundedRect(new Rect(0, barY, barW, barH), 6);
                    using (ctx.PushClip(clip))
                    {
                        ctx.DrawRectangle(Hue.Mint.WithAlpha(0.45).B(), null, new Rect(0, barY, safeW, barH));
                        ctx.DrawRectangle(Hue.Coral.WithAlpha(0.55).B(), null, new Rect(safeW, barY, Math.Max(4, barW - safeW), barH));
                    }
                    ctx.DrawRectangle(null, new Pen(Hue.Coral.WithAlpha(0.5).B(), 0.75), clip);
                    // 时限红线
                    ctx.DrawRectangle(Hue.Coral.B(), null, new Rect(safeW - 1, (h - 24) / 2, 2, 24));
                }
                else
                {
                    var clip = new RoundedRect(new Rect(0, barY, barW, barH), 6);
                    using (ctx.PushClip(clip))
                    {
                        ctx.DrawRectangle(Hue.Horizontal(Hue.Mint.WithAlpha(0.32), Hue.Cyan.WithAlpha(0.24)), null, new Rect(0, barY, barW, barH));
                        if (progressFrac > 0.02)
                        {
                            double pw = Math.Max(6, barW * Math.Clamp(progressFrac, 0, 1));
                            ctx.DrawRectangle(Hue.Progress, null, new RoundedRect(new Rect(0, barY, pw, barH), 6));
                        }
                    }
                    ctx.DrawRectangle(null, new Pen(Hue.Mint.WithAlpha(0.45).B(), 0.75), clip);
                }
            }
        }
    }
}
