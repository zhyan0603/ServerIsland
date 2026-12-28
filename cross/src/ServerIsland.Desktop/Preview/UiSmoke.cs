using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ServerIsland.Core;
using ServerIsland.Desktop.Island;

namespace ServerIsland.Desktop.Preview;

/// `--ui-smoke <目录>`：在真实窗口系统上用演示数据把界面走一遍（展开、详情页、弹窗、收起、桌宠模式、设置窗口），
/// 每一步把窗口内容存成 PNG，并记录有没有异常。用于在 Windows / Linux 真机上快速自查，不需要人去点。
public static class UiSmoke
{
    public static string? Directory;
    static int _step;
    static int _dockedY;
    public static readonly List<string> Errors = [];

    public static void Run(App app, MonitorEngine engine, ConfigStore store, IslandWindow island)
    {
        if (Directory == null) return;
        System.IO.Directory.CreateDirectory(Directory);
        var steps = new List<(double Delay, string Name, Action Act, Func<Window?> Capture)>
        {
            (2.5, "1-collapsed", () => { }, () => { _dockedY = island.Position.Y; return island; }),
            (0.2, "2-expanded", () => { island.State.Pinned = true; island.SetHovering(true); }, () => island),
            (0.2, "3-job-detail", () =>
            {
                var host = store.Settings.Hosts[1];
                var job = engine.Snapshots[host.Id].Jobs[0];
                island.State.PinnedJob = job;
                island.State.Page = new IslandPage(PageKind.Job, host.Id, job.Id);
            }, () => island),
            (0.2, "4-all-jobs", () => island.State.OpenAllJobs(), () => island),
            (0.2, "4a-calendar", () =>
            {
                island.State.Jobs = new JobsFilter(Timeline: true, Horizon: 28);
                island.State.RequestRebuild();
            }, () =>
            {
                if (!island.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text is "今天" or "Today"))
                    Errors.Add("Calendar did not render");
                return island;
            }),
            (0.2, "4b-all-jobs-starred", () =>
            {
                // 关注一个任务，再只看关注的任务
                var host = store.Settings.Hosts[0];
                var job = engine.Snapshots[host.Id].Jobs.Last(j => j.ArrayJobID == null || j.Array != null);
                if (!engine.IsStarred(host.Id, job.Id)) engine.ToggleStar(host.Id, job);
                island.State.Jobs = new JobsFilter(StarredOnly: true);
                island.State.RequestRebuild();
            }, () =>
            {
                if (!store.Settings.StarredJobs.Any()) Errors.Add("4b-all-jobs-starred: star was not saved");
                return island;
            }),
            (0.2, "4c-agent-expanded", () => island.State.ToggleAgentMode(), () =>
            {
                if (island.State.Page.Kind != PageKind.List ||
                    !island.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "AgentIsland"))
                    Errors.Add("AgentIsland did not replace the server page");
                return island;
            }),
            (0.2, "4c-agent-perf", () => { island.State.AgentModelPerf = true; island.RequestRebuild(); }, () =>
            {
                if (!island.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text is "缓存" or "Cache"))
                    Errors.Add("AgentIsland Perf view did not render Cache column");
                island.State.AgentModelPerf = false;
                return island;
            }),
            (0.2, "4d-agent-collapsed", () => island.SetHovering(false), () =>
            {
                if (IslandLayout.PrefersAgentMode(1, [AgentState.Working, AgentState.Attention])
                    || !IslandLayout.PrefersAgentMode(0, [AgentState.Working])
                    || !IslandLayout.PrefersAgentMode(0, [AgentState.Attention])
                    || IslandLayout.PrefersAgentMode(0, [AgentState.Done, AgentState.Error])
                    || IslandLayout.PrefersAgentMode(false, IslandStartMode.Agent, true, true, 0, [AgentState.Attention])
                    || !IslandLayout.PrefersAgentMode(IslandStartMode.Remember, true, 3, [AgentState.Done])
                    || IslandLayout.PrefersAgentMode(IslandStartMode.Remember, false, 0, [AgentState.Working])
                    || IslandLayout.PrefersAgentMode(IslandStartMode.Server, true, 0, [AgentState.Attention])
                    || !IslandLayout.PrefersAgentMode(IslandStartMode.Agent, false, 5, [])
                    || IslandLayout.PrefersAgentMode(true, IslandStartMode.Server, true, false, 1, [AgentState.Working])
                    || !IslandLayout.PrefersAgentMode(true, IslandStartMode.Server, true, false, 0, [AgentState.Working])
                    || !IslandLayout.PrefersAgentMode(true, IslandStartMode.Agent, true, false, 1, [AgentState.Working])
                    || IslandLayout.PrefersAgentMode(true, IslandStartMode.Agent, true, false, 1, [AgentState.Done])
                    || IslandLayout.PrefersAgentMode(true, IslandStartMode.Remember, true, true, 1, [AgentState.Done])
                    || !IslandLayout.PrefersAgentMode(true, IslandStartMode.Remember, true, false, 0, [AgentState.Working]))
                    Errors.Add("AgentIsland priority does not match server, agent activity, or start mode");
                return island;
            }),
            (0.2, "4e-server-reopened", () =>
            {
                island.State.Pinned = true;
                island.SetHovering(true);
            }, () =>
            {
                if (!island.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "ServerIsland"))
                    Errors.Add("ServerIsland did not reopen while server jobs were running");
                return island;
            }),
            (0.2, "5-toast", () =>
            {
                island.State.Pinned = false;
                island.SetHovering(false);
                engine.Emit(new IslandEvent(EventKind.Failed, "eval_mmlu 失败", "OUT_OF_MEMORY · 用时 0:42:18", store.Settings.Hosts[0].DisplayName, store.Settings.Hosts[0].Id));
            }, () => island),
            (0.2, "6-pet", () => { engine.DismissEvent(); app.SetDisplayMode(DisplayMode.Pet); }, () =>
            {
                double size = store.Settings.PetSize.WindowSize();
                if (app.PetWindow?.Content is Control pet &&
                    (Math.Abs(pet.Bounds.Width - size) > 1 || Math.Abs(pet.Bounds.Height - size) > 1))
                    Errors.Add($"6-pet: expected {size} × {size}, got {pet.Bounds.Size}");
                return app.PetWindow;
            }),
            (0.2, "7-pet-panel", island.TogglePinned, () =>
            {
                Console.WriteLine($"   pet panel opens {(island.ShapeAtTop ? "downward" : "upward")}");
                return island;
            }),
            (0.2, "8-back-to-island", () =>
            {
                island.State.Pinned = false;
                island.SetPetHover(false);
                app.SetDisplayMode(DisplayMode.Island);
            }, () =>
            {
                if (!island.ShapeAtTop) Errors.Add("8-back-to-island: island is not at the top of its window");
                if (Math.Abs(island.Position.Y - _dockedY) > 2)
                    Errors.Add($"8-back-to-island: window y={island.Position.Y}, was {_dockedY} before pet mode");
                return island;
            }),
            (0.2, "8a-workbench-server", () => app.ShowWorkbench(false), () =>
            {
                if (app.Workbench == null || !app.Workbench.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.Text == engine.Snapshots[store.Settings.Hosts[0].Id].Jobs.Last().Name))
                    Errors.Add("Workbench server job list missing");
                return app.Workbench;
            }),
            (0.2, "8b-workbench-agent", () => app.ShowWorkbench(true), () =>
            {
                var window = app.Workbench!;
                var labels = window.GetVisualDescendants().OfType<TextBlock>().ToList();
                var usage = labels.FirstOrDefault(t => t.Text is "Token 用量" or "Token Usage");
                var sessions = labels.FirstOrDefault(t => t.Text?.StartsWith("会话 ") == true || t.Text?.StartsWith("Sessions ·") == true);
                if (usage?.TranslatePoint(default, window) is not { } top ||
                    sessions?.TranslatePoint(default, window) is not { } bottom || bottom.Y <= top.Y)
                    Errors.Add("Workbench sessions should appear below token usage");
                return window;
            }),
            (0.2, "8c-workbench-search", () =>
            {
                var query = DemoData.AgentSessions.First(s => s.Plan.Total > 0).Plan.Now;
                app.Workbench!.GetVisualDescendants().OfType<TextBox>().Single().Text = query;
            }, () =>
            {
                var window = app.Workbench!;
                if (window.State.ExpandedAgentSessions != true || !window.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.Text is "会话 1" or "Sessions · 1"))
                    Errors.Add("Searching the current plan step should show one session");
                return window;
            }),
            (0.2, "8d-workbench-clear", () => app.Workbench!.GetVisualDescendants().OfType<TextBox>().Single().Text = "", () =>
            {
                if (app.Workbench!.State.ExpandedAgentSessions != null ||
                    !app.Workbench.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text is "Token 用量" or "Token Usage"))
                    Errors.Add("Clearing search should restore both sections");
                return app.Workbench;
            }),
            (0.2, "8e-workbench-host", () => app.Workbench!.SelectMode(false, store.Settings.Hosts[0].Id), () =>
            {
                var w = app.Workbench!;
                if (!w.State.CanWorkbenchGoBack || !w.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.Text is "系统资源" or "System Resources"))
                    Errors.Add("Workbench host dashboard did not render System Resources or back breadcrumb");
                return w;
            }),
            (0.2, "8f-workbench-schedule", () => app.Workbench!.OpenSchedule(ScheduleMode.Timeline), () =>
            {
                var w = app.Workbench!;
                if (!w.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text is "下一个完成" or "Next to Finish"))
                    Errors.Add("Workbench schedule board did not render");
                return w;
            }),
            (0.2, "8g-workbench-light", () =>
            {
                store.Settings.WorkbenchTheme = WorkbenchTheme.Light;
                store.Touch();
                app.Workbench!.SelectMode(false, store.Settings.Hosts[0].Id);
            }, () =>
            {
                var w = app.Workbench!;
                if (!w.IsLightTheme) Errors.Add("Workbench light theme did not activate");
                if (!w.State.WorkbenchGoBack() || w.State.WorkbenchHost != null)
                    Errors.Add("Workbench back navigation from host to overview failed");
                store.Settings.WorkbenchTheme = WorkbenchTheme.Dark;
                store.Touch();
                return w;
            }),
            (0.2, "8h-statusbar-mode", () => { app.Workbench?.Close(); app.SetDisplayMode(DisplayMode.StatusBar); }, () =>
            {
                if (island.IsVisible) Errors.Add("8h-statusbar-mode: island should be hidden in tray-only mode");
                app.SetDisplayMode(DisplayMode.Island);
                app.ShowSettings();
                return app.Settings;
            }),
            (0.2, "9-settings", () => app.ShowSettings(), () => app.Settings),
        };
        _step = 0;
        void Next()
        {
            if (_step >= steps.Count)
            {
                var report = Path.Combine(Directory!, "result.txt");
                File.WriteAllText(report, Errors.Count == 0 ? "OK\n" : string.Join("\n", Errors));
                Console.WriteLine(Errors.Count == 0 ? "UI smoke: OK" : "UI smoke: " + Errors.Count + " error(s)");
                app.Quit();
                return;
            }
            var (delay, name, act, capture) = steps[_step++];
            DispatcherTimer.RunOnce(() =>
            {
                try { act(); }
                catch (Exception e) { Errors.Add($"{name}: {e}"); }
                // 等动画结束再截图
                DispatcherTimer.RunOnce(() =>
                {
                    try { Snapshot(capture(), name); }
                    catch (Exception e) { Errors.Add($"{name} snapshot: {e.Message}"); }
                    Next();
                }, TimeSpan.FromSeconds(1.2));
            }, TimeSpan.FromSeconds(delay));
        }
        Next();
    }

    static void Snapshot(Window? w, string name)
    {
        if (w?.Content is not Control c || c.Bounds.Width < 1) { Errors.Add($"{name}: window not visible"); return; }
        var scale = w.RenderScaling;
        var size = new PixelSize((int)Math.Ceiling(c.Bounds.Width * scale), (int)Math.Ceiling(c.Bounds.Height * scale));
        using var bmp = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
        bmp.Render(c);
        bmp.Save(Path.Combine(Directory!, name + ".png"));
        if (Environment.GetEnvironmentVariable("SI_DUMP_TEXT") == "1")
        {
            var all = c.GetVisualDescendants().OfType<TextBlock>().ToList();
            Console.WriteLine($"   {all.Count} text blocks; island content = {(c as Panel)?.Children.Count}");
            foreach (var t in all.Where(t => (t.Text ?? "").Contains("ancel") || (t.Text ?? "").Contains("Settings")))
            {
                Console.WriteLine($"   text '{t.Text}' bounds={t.Bounds} desired={t.DesiredSize} visible={t.IsEffectivelyVisible}");
                if (t.Parent is Panel pp)
                {
                    Console.WriteLine($"     parent {pp.GetType().Name} bounds={pp.Bounds} desired={pp.DesiredSize}");
                    foreach (var ch in pp.Children) Console.WriteLine($"     child {ch.GetType().Name} bounds={ch.Bounds} desired={ch.DesiredSize}");
                    if (pp.Parent is Control g) Console.WriteLine($"     grand {g.GetType().Name} bounds={g.Bounds} desired={g.DesiredSize}");
                }
            }
        }
        Console.WriteLine("✓ " + name);
    }
}
