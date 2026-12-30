using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
namespace ServerIsland.Core;

/// 自检：异常情况下不误报（队列查询失败、结果未知、通知合并）、配置文件损坏时不被覆盖（和 Mac 版 SelfTestMonitor.swift 对应）。
public static class SelfTestMonitor
{
    public static void Run(Action<bool, string> check)
    {
        // —— 队列查询失败：沿用上一份任务列表，不当成任务结束 ——
        {
            var risk = new RemoteJob("1", "md", JobState.Running, JobSource.Slurm) {
                Elapsed = 900, Limit = 1200, Eta = 990, App = new AppProgress(AppKind.Gpumd, ".") { Total = 1000, Rate = 1 }
            };
            RemoteJob? priorRisk = null;
            for (int step = 10; step <= 12; step++) {
                risk.App.Current = step;
                risk.TrackRisk(priorRisk);
                priorRisk = risk.Clone();
            }
            check(risk.OverrunSamples == 3 && risk.Overrun == 690, "超时风险：连续三次稳定推进");
            risk.App.HasTarget = false;
            risk.TrackRisk(priorRisk);
            check(risk.OverrunSamples == 0 && risk.Overrun == null, "超时风险：没有明确目标时重置");
            var relaxation = new AppProgress(AppKind.Vasp, ".") { EndMarker = true, Vasp = VaspMode.Relax };
            var normalExit = relaxation.ResultSummary;
            relaxation.Converged = true;
            check(normalExit != relaxation.ResultSummary, "VASP：正常结束与结构收敛分开");
        }
        var host = new HostConfig("x", kind: HostKind.Slurm);
        List<RemoteJob> before = [new RemoteJob("101", "relax", JobState.Running, JobSource.Slurm)];
        bool Listed(int rc, params string[] lines) =>
            MonitorEngine.JobsListed(host, RemoteScript.Parse(string.Join("\n", new[] { "@@SI:BEGIN", "@@SI:SEC squeue" }.Concat(lines).Append($"@@SI:RC {rc}"))));
        var failed = Listed(1, "slurm_load_jobs error: Socket timed out on send/recv operation");
        check(!failed && MonitorEngine.JobsAfterPoll([], before, failed).Select(j => j.Id).SequenceEqual(["101"]),
              "squeue 出错：沿用上一份任务列表，不产生结束提醒");
        var empty = Listed(0);
        check(empty && MonitorEngine.JobsAfterPoll([], before, empty).Count == 0, "squeue 成功且为空：任务确实离开了队列");

        // —— 离开队列的 Slurm 作业：只有 COMPLETED 才算成功 ——
        (string, EventKind) Outcome(string? raw) =>
            MonitorEngine.SlurmOutcome(raw == null ? null : new SacctFinal(JobStates.FromSlurm(raw), raw, null, ""));
        check(Outcome(null) == (HistoryEntry.EndedUnknown, EventKind.Info), "没有 sacct：历史记成“已结束”，提醒为结果未知");
        check(Outcome("RUNNING") == (HistoryEntry.EndedUnknown, EventKind.Info) && Outcome("COMPLETING") == (HistoryEntry.EndedUnknown, EventKind.Info),
              "sacct 仍显示运行中：不当成完成");
        check(Outcome("COMPLETED") == ("COMPLETED", EventKind.Finished) && Outcome("OUT_OF_MEMORY") == ("OUT_OF_MEMORY", EventKind.Failed)
              && Outcome("CANCELLED by 123") == ("CANCELLED by 123", EventKind.Failed) && Outcome("SPECIAL_EXIT") == ("SPECIAL_EXIT", EventKind.Info),
              "sacct 结束状态：完成 / 失败 / 已取消 / 不认识的状态");

        // —— 数组整体结束：sacct 里还有运行中的元素时不算成功 ——
        var arr = MonitorEngine.ArrayCounts(Parsers.Sacct(["500_1|scan|COMPLETED|00:10:00|0:0", "500_2|scan|RUNNING|00:09:00|0:0"]).Values.Select(f => f.State));
        check(arr == (1, 0, 1) && MonitorEngine.ArrayOutcome(arr.Failed, arr.Unknown == 0) == (HistoryEntry.EndedUnknown, EventKind.Info),
              "数组：还有元素显示运行中时，记成结果未知");
        check(MonitorEngine.ArrayOutcome(0, true) == ("COMPLETED", EventKind.Finished) && MonitorEngine.ArrayOutcome(1, false) == ("FAILED", EventKind.Failed),
              "数组：全部确认完成才算成功，有失败就算失败");
        var partial = MonitorEngine.ArrayCounts([JobState.Completed], 2);
        check(partial == (1, 0, 1) && MonitorEngine.ArrayOutcome(partial.Failed, partial.Unknown == 0) == (HistoryEntry.EndedUnknown, EventKind.Info),
              "数组：已知 2 个元素、只返回 1 个完成记录时不报成功");
        var complete = MonitorEngine.ArrayCounts([JobState.Completed, JobState.Completed], 2);
        check(complete == (2, 0, 0) && MonitorEngine.ArrayOutcome(complete.Failed, complete.Unknown == 0) == ("COMPLETED", EventKind.Finished),
              "数组：返回全部元素的完成记录才报成功");

        // —— 完整的处理流程（Ingest：解析 → 任务列表 → 事件），用样例输出走几轮 ——
        var lang = Lang.Setting;   // 新建的 ConfigStore 会把语言设成默认值，测完改回来
        IngestScenarios(check).GetAwaiter().GetResult();
        Lang.Setting = lang;

        // —— 多条通知合并：按种类计数 ——
        List<IslandEvent> Events(params EventKind[] kinds) => kinds.Select((k, i) => new IslandEvent(k, $"t{i}", "", "h")).ToList();
        var unknown = MonitorEngine.Merged(Events(EventKind.Info, EventKind.Info, EventKind.Info), "h", null);
        check(unknown.Kind == EventKind.Info && unknown.Title == "3 个结果未知", "合并：3 条结果未知不会变成“开始运行”");
        var mixed = MonitorEngine.Merged(Events(EventKind.Started, EventKind.Started, EventKind.Warning), "h", null);
        check(mixed.Kind == EventKind.Warning && mixed.Title == "2 个开始运行，1 条警告", "合并：开始运行和磁盘警告分开计数");
        var all = MonitorEngine.Merged(Events(EventKind.Finished, EventKind.Failed, EventKind.Info, EventKind.Started), "h", null);
        check(all.Kind == EventKind.Failed && all.Title == "1 个完成，1 个失败，1 个结果未知，1 个开始运行", "合并：有失败时按失败提醒");

        // —— 关注与提醒设置 ——
        var hid = Guid.NewGuid();
        var st = new AppSettings { StarredJobs = [new StarredJob { HostID = hid, JobID = "101", Name = "relax" }] };
        IslandEvent Ev(EventKind k, string? job) => new(k, "t", "", "h", hid, job);
        check(st.AllowsAlert(Ev(EventKind.Finished, "102")) && st.AllowsAlert(Ev(EventKind.Started, "101")), "提醒设置：默认提醒全部任务");
        st.AlertScope = AlertScope.Starred;
        check(st.AllowsAlert(Ev(EventKind.Finished, "101")) && !st.AllowsAlert(Ev(EventKind.Finished, "102")) && !st.AllowsAlert(Ev(EventKind.Info, "102")),
              "提醒设置：只提醒关注的任务");
        check(st.AllowsAlert(Ev(EventKind.Warning, null)), "提醒设置：磁盘等服务器提醒不受关注范围影响");
        st.AlertFailed = false; st.AlertUnknown = false; st.AlertStarted = false;
        check(!st.AllowsAlert(Ev(EventKind.Failed, "101")) && !st.AllowsAlert(Ev(EventKind.Info, "101")) && !st.AllowsAlert(Ev(EventKind.Started, "101"))
              && st.AllowsAlert(Ev(EventKind.Finished, "101")), "提醒设置：开始 / 失败 / 结果未知分别开关");
        check(MonitorEngine.Alertable([Ev(EventKind.Finished, "4242"), Ev(EventKind.Finished, "4343")], st, ["4242"]).Select(e => e.JobID).SequenceEqual(["4242"]),
              "提醒设置：手动监听的进程在“只提醒关注的任务”时照常提醒");
        var three = new[] { "1", "2", "3" }.Select(x => new RemoteJob { Id = x, Name = x, State = JobState.Running, Source = JobSource.Slurm });
        check(MonitorEngine.StarredFirst(three, x => x.Id == "3").Select(x => x.Id).SequenceEqual(["3", "1", "2"]), "关注：关注的任务排在前面，其余顺序不变");
        var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(st, Json.Options), Json.Options)!;
        check(back.StarredJobs.Count == 1 && back.StarredJobs[0].HostID == hid && back.StarredJobs[0].JobID == "101"
              && back.AlertScope == AlertScope.Starred && !back.AlertFailed && back.AlertFinished, "配置：关注和提醒设置可以保存、读回");
        var oldCfg = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{}", Json.Options)!;
        check(oldCfg.StarredJobs.Count == 0 && oldCfg.AlertScope == AlertScope.All && oldCfg.AlertStarted && oldCfg.AlertFinished && oldCfg.AlertFailed && oldCfg.AlertUnknown,
              "配置：旧配置文件默认提醒全部任务的全部事件");
        // Mac 版写的配置（键名、枚举值、大写 UUID、距 2001 年的秒数）能直接读
        var mac = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            """{"alertScope":"starred","alertStarted":false,"starredJobs":[{"hostID":"0A1B2C3D-0000-4000-8000-000000000001","jobID":"8812101","name":"relax","since":782700000}]}""", Json.Options)!;
        check(mac.AlertScope == AlertScope.Starred && !mac.AlertStarted && mac.StarredJobs.Single().JobID == "8812101"
              && mac.StarredJobs[0].HostID == Guid.Parse("0A1B2C3D-0000-4000-8000-000000000001") && mac.StarredJobs[0].Since?.Year == 2025,
              "配置：读取 Mac 版写的关注列表");

        // —— 勿扰时段 ——
        static DateTime At(int h, int m) => new(2026, 1, 1, h, m, 0);
        var q = new AppSettings();
        check(!q.IsQuiet(At(23, 30)), "勿扰：默认关闭");
        q.QuietHours = true;
        check(q.IsQuiet(At(23, 0)) && q.IsQuiet(At(2, 0)) && q.IsQuiet(At(7, 59)) && !q.IsQuiet(At(8, 0)) && !q.IsQuiet(At(22, 59)), "勿扰：跨午夜 23:00–08:00");
        q.QuietStart = 12 * 60; q.QuietEnd = 14 * 60;
        check(q.IsQuiet(At(13, 0)) && !q.IsQuiet(At(14, 0)) && !q.IsQuiet(At(11, 59)), "勿扰：白天 12:00–14:00");
        q.QuietEnd = 12 * 60;
        check(!q.IsQuiet(At(12, 0)), "勿扰：起止相同时不算勿扰");
        check(q.QuietLabel == "12:00–12:00" && AppSettings.Clock(23 * 60 + 30) == "23:30", "勿扰：时间文字");

        // —— 设置的导入导出 ——
        var a1 = new HostConfig("a1", "A");
        var cur = new AppSettings { Hosts = [a1], IslandScreen = "DELL U2720Q", DisplayMode = DisplayMode.Pet };
        var jump = new HostConfig("jump");
        var b1 = new HostConfig("b1", null, HostKind.Slurm) { JumpHostID = jump.Id };
        var orphan = new HostConfig("c1") { JumpHostID = Guid.NewGuid() };
        var dup = new HostConfig("a1", "A copy");
        var imp = new AppSettings { Hosts = [jump, b1, orphan, dup], DefaultInterval = 300,
            StarredJobs = [new StarredJob { HostID = b1.Id, JobID = "1" }, new StarredJob { HostID = Guid.NewGuid(), JobID = "2" }] };
        var readBack = ConfigTransfer.Read(ConfigTransfer.ExportJson(imp));
        check(readBack.Hosts.Count == 4 && readBack.DefaultInterval == 300, "导入导出：导出的文件可以读回");
        bool Rejects(string json) { try { ConfigTransfer.Read(json); return false; } catch { return true; } }
        check(Rejects("""{"name":"x"}""") && Rejects("not json"), "导入导出：不是设置文件时拒绝");
        var replaced = ConfigTransfer.Apply(cur, imp, ConfigTransfer.Mode.Replace);
        check(replaced.Hosts.Count == 4 && replaced.DefaultInterval == 300 && replaced.IslandScreen == "DELL U2720Q" && replaced.DisplayMode == DisplayMode.Pet,
              "导入导出：替换全部设置，保留本机的显示器和显示方式");
        check(replaced.Hosts.First(h => h.Alias == "b1").JumpHostID == jump.Id && replaced.Hosts.First(h => h.Alias == "c1").JumpHostID == null
              && replaced.StarredJobs.Select(x => x.JobID).SequenceEqual(["1"]), "导入导出：去掉指向不存在服务器的跳板机和关注");
        var added = ConfigTransfer.Apply(cur, imp, ConfigTransfer.Mode.AddHosts);
        check(added.Hosts.Select(h => h.Alias).SequenceEqual(["a1", "jump", "b1", "c1"]) && added.DefaultInterval == cur.DefaultInterval,
              "导入导出：只添加新的服务器（连接目标相同的跳过），其它设置不动");
        // Mac 版导出的文件（大写 UUID、日期是距 2001 年的秒数、包含 displayMode=statusBar 与 workbenchTheme）
        var fromMac = ConfigTransfer.Read("""{"hosts":[{"alias":"hpc","id":"0A1B2C3D-0000-4000-8000-000000000001","kind":"slurm"}],"displayMode":"statusBar","statusBarWindow":"h3","workbenchTheme":"light","quietHours":true,"quietStart":1320,"quietEnd":420,"starredJobs":[{"hostID":"0A1B2C3D-0000-4000-8000-000000000001","jobID":"9","since":782700000}]}""");
        var unknownMode = ConfigTransfer.Read("""{"hosts":[],"displayMode":"futureMode"}""");
        check(fromMac.Hosts.Single().Kind == HostKind.Slurm && fromMac.DisplayMode == DisplayMode.StatusBar && fromMac.StatusBarWindow == StatusBarWindow.H3
              && fromMac.WorkbenchTheme == WorkbenchTheme.Light && unknownMode.DisplayMode == DisplayMode.Island
              && fromMac.QuietHours && fromMac.QuietLabel == "22:00–07:00" && fromMac.StarredJobs.Single().JobID == "9",
              "导入导出：读取 Mac 版导出的设置（statusBar / workbenchTheme 与未知显示方式回退）");

        // —— 状态栏 / 仅托盘配置迁移、时间窗统计与工作台外观持久化 ——
        {
            var def = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("{}", Json.Options)!;
            var light = new AppSettings { WorkbenchTheme = WorkbenchTheme.Light };
            var rt = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(System.Text.Json.JsonSerializer.Serialize(light, Json.Options), Json.Options)!;
            check(def.WorkbenchTheme == WorkbenchTheme.System && rt.WorkbenchTheme == WorkbenchTheme.Light,
                  "工作台外观：缺省跟随系统，浅色/深色可正常持久化");

            var migrated = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("""{"statusBarMetric":"runningPending"}""", Json.Options)!;
            var legacyUnfin = System.Text.Json.JsonSerializer.Deserialize<AppSettings>("""{"statusBarItems":["completed","unfinished","completed"]}""", Json.Options)!;
            var rewritten = System.Text.Json.JsonSerializer.Serialize(migrated, Json.Options);
            check(migrated.StatusBarItems.SequenceEqual([StatusBarItem.Running, StatusBarItem.Pending])
                  && legacyUnfin.StatusBarItems.SequenceEqual([StatusBarItem.Completed, StatusBarItem.Pending])
                  && !rewritten.Contains("statusBarMetric"),
                  "状态栏设置：兼容旧 statusBarMetric 与 unfinished 迁移并去重");

            var hs = new HistoryStore(persist: false);
            var h1 = Guid.NewGuid();
            var now = DateTime.Today.AddHours(15);
            hs.Record(h1, new HistoryEntry { Id = "1", Name = "a", State = "COMPLETED", EndedAt = now.AddMinutes(-30) });
            hs.Record(h1, new HistoryEntry { Id = "2", Name = "b", State = "COMPLETED", EndedAt = now.AddHours(-2) });
            hs.Record(h1, new HistoryEntry { Id = "3", Name = "c", State = "FAILED", EndedAt = now.AddMinutes(-10) });
            hs.Record(h1, new HistoryEntry { Id = "4", Name = "d", State = "COMPLETED", EndedAt = now.AddDays(-2) });
            check(hs.CompletedCount([h1], StatusBarWindow.H1.Cutoff(now)) == 1
                  && hs.CompletedCount([h1], StatusBarWindow.H3.Cutoff(now)) == 2
                  && hs.CompletedCount([h1], StatusBarWindow.Today.Cutoff(now)) == 2
                  && hs.CompletedCount([h1], StatusBarWindow.D7.Cutoff(now)) == 3,
                  "状态栏统计：按 1h / 3h / 今天 / 7d 窗口准确统计正常完成数");
        }

        // —— 配置文件：首次启动 / 正常 / 损坏（先备份） ——
        var dir = Path.Combine(Path.GetTempPath(), "si-config-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "config.json");
            var missing = ConfigStore.Load(file);
            check(missing.Settings == null && missing.Problem == null, "配置：首次启动没有文件，不算出错");
            File.WriteAllText(file, "{}");
            check(ConfigStore.Load(file).Settings != null, "配置：缺字段时补默认值");
            const string broken = "{\"hosts\": [ {\"alias\": \"a\"";
            File.WriteAllText(file, broken);
            var bad = ConfigStore.Load(file);
            var backups = Directory.GetFiles(dir, "config.broken-*");
            check(bad.Settings == null && bad.Problem != null && !bad.BlockSave && backups.Length == 1 && File.ReadAllText(backups[0]) == broken,
                  "配置：读取失败时先备份原文件并说明原因");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }

        Agents(check);
        DisplayMessages(check);
    }

    /// Agent 钩子和会话状态（和 Mac 版 SelfTestMonitor.swift 里同名的检查一一对应）。
    static void Agents(Action<bool, string> check)
    {
        var dir = Path.Combine(Path.GetTempPath(), "si-agent-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // —— Agent 钩子：只追加 / 删除我们自己的那几条，用户原有的钩子和设置不动 ——
            var hookFile = Path.Combine(dir, "settings.json");
            const string original = """{"theme":"dark","hooks":{"Stop":[{"hooks":[{"type":"command","command":"python3 other.py"}]}],"PreToolUse":[{"matcher":"*","hooks":[{"type":"command","command":"x"}]}]}}""";
            File.WriteAllText(hookFile, original);
            var installErr = AgentHooks.SetClaude(true, hookFile, "/Apps/SI");
            var installed = JsonNode.Parse(File.ReadAllText(hookFile)) as JsonObject;
            var hookMap = installed?["hooks"] as JsonObject;
            check(installErr == null && AgentHooks.ClaudeInstalled(hookFile) && (hookMap?["Stop"] as JsonArray)?.Count == 2
                  && (hookMap?["PreToolUse"] as JsonArray)?.Count == 2 && installed?["theme"]?.GetValue<string>() == "dark",
                  "Agent 钩子：安装时保留原有的钩子和设置");
            AgentHooks.SetClaude(false, hookFile);
            check(JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(hookFile)), JsonNode.Parse(original)) && !AgentHooks.ClaudeInstalled(hookFile),
                  "Agent 钩子：卸载后和原来一样");
            File.WriteAllText(hookFile, """{"hooks":{"Stop":[{"matcher":"*","hooks":[{"type":"command","command":"/Apps/SI --agent-event claude"},{"type":"command","command":"echo keep-me"}]}]}}""");
            AgentHooks.SetClaude(true, hookFile, "/Apps/SI");
            AgentHooks.SetClaude(false, hookFile);
            var kept = File.ReadAllText(hookFile);
            check(kept.Contains("keep-me") && kept.Contains("matcher") && !kept.Contains("--agent-event"), "Agent 钩子：同组的其他命令和匹配条件不删除");

            var agHooks = Path.Combine(dir, "hooks.json");
            const string agOriginal = """{"other":{"Stop":[{"command":"echo keep-me"}]}}""";
            File.WriteAllText(agHooks, agOriginal);
            check(AgentHooks.SetAntigravity(true, agHooks, "/Apps/SI") == null && AgentHooks.AntigravityCurrent(agHooks, "/Apps/SI"),
                  "Antigravity：安装运行和结束钩子");
            check(AgentHooks.SetAntigravity(false, agHooks) == null && JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(agHooks)), JsonNode.Parse(agOriginal)),
                  "Antigravity：卸载保留其他钩子");

            var agEvents = Path.Combine(dir, "ag.jsonl");
            var agReader = new AgentMonitor(agEvents, Path.Combine(dir, "empty"));
            var agAlerts = new List<AgentState>();
            agReader.OnAlert = s => agAlerts.Add(s.State);
            void Ag(string hook, string input)
            {
                AgentEvents.Record("antigravity", input, hook, agEvents);
                agReader.Poll();
            }
            const string agStart = """{"conversationId":"demo","workspacePaths":["/demo/project"],"lastUserInput":"Fix failing test"}""";
            const string agDone = """{"conversationId":"demo","terminationReason":"NO_TOOL_CALL","fullyIdle":true}""";
            Ag("PreInvocation", agStart);
            Ag("Stop", """{"conversationId":"demo","terminationReason":"NO_TOOL_CALL","fullyIdle":false}""");
            check(agReader.Sessions.GetValueOrDefault("antigravity|demo")?.State == AgentState.Working && agAlerts.Count == 0
                  && agReader.Sessions.GetValueOrDefault("antigravity|demo")?.Title == "Fix failing test",
                  "Antigravity：后台任务还在运行时不提醒");
            Ag("PreToolUse", """{"conversationId":"demo","toolCall":{"name":"ask_question"}}""");
            check(agReader.Sessions.GetValueOrDefault("antigravity|demo")?.State == AgentState.Attention && agAlerts.SequenceEqual([AgentState.Attention]),
                  "Antigravity：ask_question 进入等待确认并提醒");
            Ag("PreInvocation", agStart);
            Ag("Stop", agDone);
            Ag("Stop", agDone);
            check(agReader.Sessions.GetValueOrDefault("antigravity|demo")?.State == AgentState.Done && agAlerts.SequenceEqual([AgentState.Attention, AgentState.Done]),
                  "Antigravity：同一轮结束只提醒一次");
            Ag("PreInvocation", agStart);
            Ag("Stop", """{"conversationId":"demo","terminationReason":"ERROR","fullyIdle":true}""");
            check(agReader.Sessions.GetValueOrDefault("antigravity|demo")?.State == AgentState.Error && agAlerts.SequenceEqual([AgentState.Attention, AgentState.Done, AgentState.Error]),
                  "Antigravity：出错时提醒");

            agAlerts.Clear();
            foreach (var tool in new[] { "dsh", "kimi", "workbuddy" })
            {
                void Deliver(string ev, string id = "test")
                {
                    AgentEvents.Record(tool, $$"""{"session_id":"{{id}}","hook_event_name":"{{ev}}","prompt":"don't persist","cwd":"/demo"}""", path: agEvents);
                    agReader.Poll();
                }
                var count = agAlerts.Count;
                Deliver("UserPromptSubmit");
                Deliver("Stop", "");
                Deliver("Stop", "another");
                var working = agReader.Sessions.GetValueOrDefault($"{tool}|test")?.State == AgentState.Working && agAlerts.Count == count;
                Deliver("Stop");
                Deliver("Stop");
                check(working && agAlerts.Count == count + 1 && agAlerts[^1] == AgentState.Done,
                      $"{tool}：只在同一条已开始的会话结束时提醒一次");
            }
            AgentEvents.Record("kimi", """{"session_id":"test","hook_event_name":"UserPromptSubmit"}""", path: agEvents);
            AgentEvents.Record("kimi", """{"session_id":"test","hook_event_name":"Interrupt"}""", path: agEvents);
            agReader.Poll();
            check(agAlerts.Count == 3 && agReader.Sessions.GetValueOrDefault("kimi|test")?.State == AgentState.Done &&
                  !File.ReadAllText(agEvents).Contains("don't persist"),
                  "Agent：中断不报完成，钩子不记录提问正文");

            // 用临时会话重现中间消息、错轮次和内部辅助会话导致的完成误报。
            var monitor = new AgentMonitor();
            var alerts = 0;
            monitor.OnAlert = _ => alerts++;
            var root = Path.Combine(dir, "root.jsonl");
            var child = Path.Combine(dir, "child.jsonl");
            void Append(string file, string type, JsonObject payload, DateTime? at = null)
            {
                var obj = new JsonObject
                {
                    ["type"] = type, ["timestamp"] = (at ?? DateTime.Now).ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"), ["payload"] = payload,
                };
                File.AppendAllText(file, obj.ToJsonString() + "\n");
            }
            AgentState? First() => monitor.List.FirstOrDefault()?.State;
            Append(root, "session_meta", new() { ["source"] = "vscode", ["cwd"] = "/demo" });
            Append(root, "event_msg", new() { ["type"] = "task_started", ["turn_id"] = "one" });
            monitor.ReadCodex(root, false);
            Append(root, "response_item", new() { ["role"] = "assistant", ["channel"] = "commentary" });
            Append(root, "event_msg", new() { ["type"] = "task_complete", ["turn_id"] = "old" });
            monitor.ReadCodex(root, true);
            check(alerts == 0 && First() == AgentState.Working, "Codex：中间消息和其它轮次完成不误报");
            Append(root, "event_msg", new() { ["type"] = "task_complete", ["turn_id"] = "one" });
            monitor.ReadCodex(root, true);
            monitor.ReadCodex(root, true);
            check(alerts == 1 && First() == AgentState.Done, "Codex：当前轮次完成只提醒一次");
            Append(root, "event_msg", new() { ["type"] = "task_started", ["turn_id"] = "two" });
            Append(root, "event_msg", new() { ["type"] = "turn_aborted", ["turn_id"] = "two" });
            monitor.ReadCodex(root, true);
            check(alerts == 1, "Codex：中断不报回答完毕");
            Append(child, "session_meta", new() { ["source"] = new JsonObject { ["subagent"] = new JsonObject { ["other"] = "guardian" } }, ["parent_thread_id"] = "parent" });
            Append(child, "response_item", new() { ["text"] = new string('x', 450_000) });
            Append(child, "event_msg", new() { ["type"] = "task_started", ["turn_id"] = "child" });
            Append(child, "event_msg", new() { ["type"] = "task_complete", ["turn_id"] = "child" });
            monitor.ReadCodex(child, true);
            check(alerts == 1 && monitor.Sessions.Count == 1, "Codex：从长文件尾部读取也过滤内部辅助会话");
            Append(root, "event_msg", new() { ["type"] = "task_started", ["turn_id"] = "past" }, DateTime.Now.AddSeconds(-3600));
            Append(root, "event_msg", new() { ["type"] = "task_complete", ["turn_id"] = "past" }, DateTime.Now.AddSeconds(-3500));
            monitor.ReadCodex(root, true);
            check(alerts == 1, "Codex：不补报历史完成事件");

            Append(root, "event_msg", new() { ["type"] = "task_started", ["turn_id"] = "questions" });
            const string args = """{"questions":[{"title":"Pick a mode"},{"title":"Pick a duration"}]}""";
            Append(root, "response_item", new() { ["type"] = "function_call", ["name"] = "request_user_input_async", ["call_id"] = "ask", ["arguments"] = args });
            Append(root, "response_item", new() { ["type"] = "function_call_output", ["call_id"] = "ask", ["output"] = """{"accepted":true}""" });
            monitor.ReadCodex(root, true);
            check(alerts == 2 && First() == AgentState.Attention, "Codex：异步提问会提醒，受理回执不清除等待状态");
            void Answer(int index)
            {
                var id = new JsonArray("request_user_input_async", "ask", index).ToJsonString();
                var replies = new JsonArray(new JsonObject { ["questionItemId"] = id, ["answer"] = "A" }).ToJsonString();
                Append(root, "response_item", new()
                {
                    ["type"] = "message", ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = $"<send_user_message_question_reply>\n{replies}\n</send_user_message_question_reply>" }),
                });
                monitor.ReadCodex(root, true);
            }
            Answer(0);
            check(First() == AgentState.Attention && alerts == 2, "Codex：部分答复仍保留其余待答问题");
            Answer(1);
            check(First() == AgentState.Working && alerts == 2, "Codex：全部答复后恢复工作，不报回答完毕");
            Append(root, "response_item", new() { ["type"] = "function_call", ["name"] = "functions.request_user_input", ["call_id"] = "sync", ["arguments"] = args });
            monitor.ReadCodex(root, true);
            Append(root, "response_item", new() { ["type"] = "function_call_output", ["call_id"] = "sync", ["output"] = """{"answers":{}}""" });
            monitor.ReadCodex(root, true);
            check(alerts == 3 && First() == AgentState.Working, "Codex：同步提问和返回结果配对，不重复提醒");
            Append(root, "response_item", new() { ["type"] = "function_call", ["name"] = "request_user_input_async", ["call_id"] = "ask2", ["arguments"] = """{"questions":[{"title":"Keep title?"}]}""" });
            monitor.ReadCodex(root, false);
            Append(root, "response_item", new()
            {
                ["type"] = "message", ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = "<environment_context>\n<cwd>/demo</cwd>\n</environment_context>" }),
            });
            monitor.ReadCodex(root, false);
            check(First() == AgentState.Attention && monitor.List.FirstOrDefault()?.Title != "<environment_context>",
                  "Codex：<environment_context> 系统块不清除等待状态且不污染标题");
            Append(root, "response_item", new()
            {
                ["type"] = "message", ["role"] = "user",
                ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "input_text", ["text"] = "<environment_context/>" },
                    new JsonObject { ["type"] = "input_text", ["text"] = "继续下一步" }),
            });
            monitor.ReadCodex(root, false);
            check(First() == AgentState.Working && monitor.List.FirstOrDefault()?.Title == "继续下一步",
                  "Codex：多块用户消息里的真实文本清除等待状态并更新标题");

            var tools = new AgentMonitor();
            var needsInput = 0;
            tools.OnAlert = s => { if (s.State == AgentState.Attention) needsInput++; };
            JsonObject Ev(string tool, string session, string ev, params (string K, JsonNode V)[] extra)
            {
                var o = new JsonObject { ["tool"] = tool, ["session"] = session, ["event"] = ev };
                foreach (var (k, v) in extra) o[k] = v;
                return o;
            }
            tools.Apply(Ev("claude", "c", "PreToolUse", ("toolName", "AskUserQuestion"), ("message", "Confirm?")), true);
            check(tools.List.FirstOrDefault()?.State == AgentState.Attention && needsInput == 1, "Claude：AskUserQuestion 进入等待回答并提醒");
            tools.Apply(Ev("claude", "c", "Notification", ("kind", "idle_prompt")), true);
            check(tools.Sessions.GetValueOrDefault("claude|c")?.State == AgentState.Done && tools.Sessions.GetValueOrDefault("claude|c")?.Message == "",
                  "Claude：idle_prompt 结束会话并清空待确认提示语");
            tools.Apply(Ev("claude", "c", "PreToolUse", ("toolName", "AskUserQuestion")), true);
            check(tools.List.FirstOrDefault()?.State == AgentState.Attention && needsInput == 2, "Claude：再次 AskUserQuestion 进入等待回答并提醒");
            tools.Apply(Ev("claude", "c", "PostToolUse", ("toolName", "AskUserQuestion")), true);
            tools.Apply(Ev("claude", "c", "Notification", ("kind", "elicitation_response")), true);
            check(tools.List.FirstOrDefault()?.State == AgentState.Working && needsInput == 2, "Claude：问题答复或 MCP 答复后恢复，不再次报需要确认");
            var t0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 + 10;
            tools.Apply(Ev("claude", "late", "PermissionRequest", ("toolName", "Bash"), ("at", t0)), true);
            tools.Apply(Ev("claude", "late", "PostToolUse", ("toolName", "Bash"), ("at", t0 + 3)), true);
            tools.Apply(Ev("claude", "late", "Notification", ("kind", "permission_prompt"), ("at", t0 + 1)), true);
            check(tools.Sessions.GetValueOrDefault("claude|late")?.State == AgentState.Working && needsInput == 3,
                  "Claude：晚到的 permission_prompt 通知不会把已批准的会话改回需要确认");
            tools.Apply(Ev("opencode", "o", "question.asked", ("message", "Choose a mode")), true);
            check(needsInput == 4, "OpenCode：question.asked 会提醒");
            tools.Apply(Ev("opencode", "o", "question.replied"), true);
            tools.Apply(Ev("opencode", "o", "permission.asked"), true);
            tools.Apply(Ev("opencode", "o", "permission.replied"), true);
            check(needsInput == 5 && tools.Sessions.GetValueOrDefault("opencode|o")?.State == AgentState.Working, "OpenCode：问题及权限答复均解除等待");
            tools.Apply(Ev("opencode", "o", "session.status", ("status", "idle")), false);
            check(tools.Sessions.GetValueOrDefault("opencode|o")?.State == AgentState.Done, "OpenCode：idle 状态不会误判为工作中");

            var oc2 = new AgentMonitor();
            var oc2Alerts = new List<AgentState>();
            oc2.OnAlert = s => oc2Alerts.Add(s.State);
            oc2.Apply(Ev("opencode", "v2", "session.execution.started"), true);
            oc2.Apply(Ev("opencode", "v2", "form.created", ("message", "Pick a target")), true);
            oc2.Apply(Ev("opencode", "v2", "form.replied"), true);
            oc2.Apply(Ev("opencode", "v2", "session.execution.interrupted"), true);
            oc2.Apply(Ev("opencode", "v2", "session.execution.started"), true);
            oc2.Apply(Ev("opencode", "v2", "session.execution.succeeded"), true);
            oc2.Apply(Ev("opencode", "v2", "session.execution.started"), true);
            oc2.Apply(Ev("opencode", "v2", "session.execution.failed"), true);
            check(oc2Alerts.SequenceEqual([AgentState.Attention, AgentState.Done, AgentState.Error])
                  && oc2.Sessions.GetValueOrDefault("opencode|v2")?.State == AgentState.Error,
                  "OpenCode v2：execution 生命周期、form 提问与中断静默处理");
            var ocPlugin = Path.Combine(dir, "serverisland.js");
            var ocErr = AgentHooks.SetOpenCode(true, "/tmp/si-test", ocPlugin);
            var ocJS = File.Exists(ocPlugin) ? File.ReadAllText(ocPlugin) : "";
            check(ocErr == null && AgentHooks.IsOpenCodeCurrent(ocPlugin, "/tmp/si-test")
                  && ocJS.Contains("export default plugin") && ocJS.Contains("function setup(ctx)"),
                  "OpenCode v3 插件：默认导出兼容 v1 / v2");

            tools.Apply(Ev("claude", "late", "Stop", ("at", t0 + 5)), false);
            tools.Apply(Ev("claude", "late", "PostToolUse", ("at", t0 + 4), ("plan", new JsonObject { ["set"] = new JsonArray(new JsonArray("新清单", "completed")) })), false);
            tools.Apply(Ev("claude", "late", "PostToolUse", ("at", t0 + 2), ("plan", new JsonObject { ["set"] = new JsonArray(new JsonArray("旧清单", "pending")) })), false);
            var late = tools.Sessions["claude|late"];
            check(late.State == AgentState.Done && late.Plan.Done == 1, "Agent 清单：晚到的清单不改变完成状态，旧清单不覆盖新清单");

            var events = Path.Combine(dir, "events.jsonl");
            var codexDir = Path.Combine(dir, "sessions", "2000", "01", "01");
            Directory.CreateDirectory(codexDir);
            var reader = new AgentMonitor(events, Path.Combine(dir, "sessions"));
            var replayAlerts = 0;
            reader.OnAlert = _ => replayAlerts++;
            var baseAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 - 10;
            void Hook(string ev, double at, JsonObject? plan = null)
            {
                var o = Ev("claude", "reconnect", ev, ("at", at));
                if (plan != null) o["plan"] = plan;
                File.AppendAllText(events, o.ToJsonString() + "\n");
            }
            Hook("UserPromptSubmit", baseAt);
            Hook("PostToolUse", baseAt + 1, new JsonObject { ["add"] = "A" });
            Hook("PostToolUse", baseAt + 2, new JsonObject { ["add"] = "B" });
            reader.LoadInitial();
            reader.LoadInitial();
            check(reader.Sessions["claude|reconnect"].Plan.Total == 2, "Agent 重连：增量清单不重复回放");
            Hook("Stop", baseAt + 3);
            reader.LoadInitial();
            check(reader.Sessions["claude|reconnect"].State == AgentState.Done && replayAlerts == 0, "Agent 重连：断开期间的完成不补发提醒");
            var old = Path.Combine(codexDir, "old.jsonl");
            Append(old, "session_meta", new JsonObject { ["source"] = "cli", ["cwd"] = "/demo" });
            Append(old, "event_msg", new JsonObject { ["type"] = "task_started", ["turn_id"] = "old-turn" });
            var discovery = new AgentMonitor(events, Path.Combine(dir, "sessions"));
            discovery.LoadInitial();
            check(discovery.Sessions.GetValueOrDefault("codex|old")?.State == AgentState.Working, "Codex：旧日期目录中的活跃会话仍能发现");
            var longFile = Path.Combine(dir, "long.jsonl");
            var longReader = new AgentMonitor(Path.Combine(dir, "none"), Path.Combine(dir, "empty"));
            var longAlerts = 0;
            longReader.OnAlert = _ => longAlerts++;
            Append(longFile, "session_meta", new JsonObject { ["source"] = "cli", ["cwd"] = "/demo" }, DateTime.Now.AddSeconds(-1900));
            Append(longFile, "event_msg", new JsonObject { ["type"] = "task_started", ["turn_id"] = "long" }, DateTime.Now.AddSeconds(-1900));
            longReader.ReadCodex(longFile, false);
            longReader.Poll();
            var retained = longReader.List.FirstOrDefault()?.State == AgentState.Working;
            Append(longFile, "event_msg", new JsonObject { ["type"] = "task_complete", ["turn_id"] = "long" });
            longReader.ReadCodex(longFile, true);
            check(retained && longAlerts == 1, "Codex：超过 30 分钟的轮次仍保留并提醒完成");
            longReader.Apply(Ev("claude", "active", "UserPromptSubmit", ("at", baseAt - 1900)), false);
            longReader.Apply(Ev("claude", "active", "PostToolUse"), false);
            longReader.Poll();
            check(longReader.Sessions.GetValueOrDefault("claude|active")?.State == AgentState.Working, "Agent：按最近活动而不是状态起始时间清理");
            var hosts = new JsonArray();
            for (var i = 0; i < 3; i++)
            {
                var jobs = new JsonArray();
                for (var j = 0; j < 8; j++) jobs.Add(new JsonObject { ["id"] = j.ToString(), ["name"] = new string('任', 80), ["star"] = j == 0,
                    ["detail"] = new string('节', 120), ["dir"] = new string('路', 120), ["msg"] = new string('进', 120) });
                hosts.Add(new JsonObject { ["name"] = $"demo-{i}", ["njobs"] = 8, ["jobs"] = jobs });
            }
            var fit = DisplayLink.FitSnapshot(new JsonObject { ["t"] = "snap", ["hosts"] = hosts }, 1500);
            var fitHosts = (JsonArray)fit["hosts"]!;
            var fitJobs = fitHosts.OfType<JsonObject>().SelectMany(h => (JsonArray)h["jobs"]!).OfType<JsonObject>();
            var wire = new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            check(System.Text.Encoding.UTF8.GetByteCount(fit.ToJsonString(wire)) + 1 <= 1500 && fitHosts.Count == 3 && fitJobs.Count(j => j["star"]?.GetValue<bool>() == true) == 3,
                  "副屏：UTF-8 总字节受限，优先保留关注任务和服务器");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    /// 发给副屏的消息（跨平台版特有：协议字段和 Mac 版一致）。
    static void DisplayMessages(Action<bool, string> check)
    {
        var settings = new AppSettings();
        settings.Deadlines.Add(new Deadline { Title = new string('论', 40), Date = new DateTime(2030, 1, 2, 3, 4, 5, DateTimeKind.Local) });
        settings.Deadlines.Add(new Deadline { Title = "早", Date = new DateTime(2029, 1, 1, 0, 0, 0, DateTimeKind.Local) });
        var cal = DisplayExtras.CalendarMessage(settings);
        var dl = cal["deadlines"] as JsonArray;
        check(cal["t"]?.GetValue<string>() == "cal" && dl?.Count == 2 && dl[0]?["title"]?.GetValue<string>() == "早"
              && dl[1]?["title"]?.GetValue<string>()?.Length == 30 && dl[1]?["at"]?.GetValue<long>() == new DateTimeOffset(settings.Deadlines[0].Date!.Value).ToUnixTimeSeconds(),
              "副屏：截止日期按时间排序、标题截到 30 字、时间是 UTC 秒");
        var json = System.Text.Json.JsonSerializer.Serialize(settings, Json.Options);
        var back = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json, Json.Options)!;
        var fromMac = ConfigTransfer.Read("""{"hosts":[],"usbDisplay":true,"displayLockSync":false,"weatherCity":"北京","deadlines":[{"id":"0A1B2C3D-0000-4000-8000-000000000002","title":"投稿","date":915148800}]}""");
        check(back.Deadlines.Count == 2 && json.Contains("\"deadlines\"") && fromMac.UsbDisplay && !fromMac.DisplayLockSync && fromMac.WeatherCity == "北京"
              && fromMac.Deadlines.Single().Title == "投稿" && fromMac.Deadlines.Single().Date?.ToUniversalTime().Year == 2030,
              "副屏：设置项和 Mac 版的配置文件互通");
        check(DisplayExtras.Describe(0) != "-" && DisplayExtras.Describe(63) == DisplayExtras.Describe(81) && DisplayExtras.Describe(1000) == "-",
              "副屏：WMO 天气代码");
        {
            var times = Enumerable.Range(8, 13).Select(h => $"2026-11-01T{h:00}:00").ToList();
            var codes = Enumerable.Repeat(1, times.Count).ToList();
            var probs = Enumerable.Repeat(10, times.Count).ToList();
            codes[1] = 61; probs[6] = 70; probs[8] = 80;  // 9 点下过雨（已过去），14、16 点可能有雨
            var rain = DisplayExtras.RainAhead(times, codes, probs, "2026-11-01T11:20");
            check(rain is { From: 14, Prob: 80 } && DisplayExtras.RainAhead(times, codes, probs, "2026-11-01T17:05") == null,
                  "副屏：今天接下来的下雨时间");
        }
        {
            // Agent 任务清单：整张清单、桌面 App 的增量操作、TaskCreate / TaskUpdate、Codex 的 plan。
            static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;
            var plan = AgentPlan.Empty.Apply(AgentPlan.Op("mcp__ccd_turn__update_plan", J("""{"items":[{"content":"读代码","status":"in_progress"},{"content":"改界面","status":"pending"},{"content":"截图","status":"pending"}]}"""))!);
            plan = plan.Apply(AgentPlan.Op("mcp__ccd_turn__update_plan", J("""{"advance":true}"""))!);
            check(plan.Done == 1 && plan.Total == 3 && plan.Now == "改界面", "Agent 清单：桌面 App 的 advance");
            plan = plan.Apply(AgentPlan.Op("mcp__ccd_turn__update_plan", J("""{"done":[2],"start":3}"""))!);
            check(plan.Done == 2 && plan.Now == "截图", "Agent 清单：done / start");
            var tasks = AgentPlan.Empty;
            foreach (var t in new[] { "A", "B" }) tasks = tasks.Apply(AgentPlan.Op("TaskCreate", new JsonObject { ["subject"] = t })!);
            tasks = tasks.Apply(AgentPlan.Op("TaskUpdate", J("""{"taskId":"1","status":"completed"}"""))!);
            tasks = tasks.Apply(AgentPlan.Op("TaskUpdate", J("""{"taskId":"2","status":"deleted"}"""))!);
            check(tasks.Done == 1 && tasks.Total == 1, "Agent 清单：TaskCreate / TaskUpdate");
            var todo = AgentPlan.Empty.Apply(AgentPlan.Op("TodoWrite", J("""{"todos":[{"content":"x","status":"completed"},{"content":"y","status":"in_progress"}]}"""))!);
            var codexPlan = AgentPlan.Empty.Apply(AgentPlan.Op("update_plan", J("""{"plan":[{"step":"s1","status":"completed"},{"step":"s2","status":"pending"}]}"""))!);
            check(todo.Now == "y" && codexPlan.Done == 1 && codexPlan.Now == "s2" && AgentPlan.Op("Bash", []) == null,
                  "Agent 清单：TodoWrite、Codex plan，其他工具不算");

            // Claude 的 5 小时窗口（用 CC Switch 的调用记录估算）。
            var b = DateTimeOffset.FromUnixTimeSeconds(1_793_491_200).UtcDateTime;  // 整点
            var w = AIUsage.Window([(b.AddHours(0.2), 10), (b.AddHours(1), 5), (b.AddHours(6), 7), (b.AddHours(7), 3)], b.AddHours(8));
            check(w is { Tokens: 10 } && w.Value.Reset == b.AddHours(11) && AIUsage.Window([(b, 1)], b.AddHours(5)) == null, "AI 用量：Claude 的 5 小时窗口");
        }
        var hook = AgentHooks.HookCommand("/opt/SI");
        check(hook.Contains("--agent-event claude") && (OperatingSystem.IsWindows() ? hook.StartsWith("\"") : hook.StartsWith("'")),
              "Agent 钩子：命令按系统加引号");

        // 远端 AI Agent 多工具（Claude / Codex / Antigravity / OpenCode）解析、缓存与衰减。
        var raNow = new DateTime(2026, 12, 2, 10, 0, 0, DateTimeKind.Utc);
        var tsRecent = new DateTimeOffset(raNow).ToUnixTimeSeconds() - 60;
        var raParsed = Parsers.RemoteAgents([
            "F\t/home/demo/.claude/projects/p1/s1.jsonl\t100:10",
            "U\tclaude\t2026-12-02T02\tclaude-sonnet-4-6\t8\t1000\t400\t6000\t200",
            "U\t2026-12-01T02\tgemini-3-pro\t5\t500\t200\t4300",
            $"S\tclaude\tsid-c\tworking\t{tsRecent}\t/home/demo/proj\tclaude-sonnet-4-6\t7600\t修复脚本",
            $"S\tsid-a\tdone\t{tsRecent - 60}\t检查超算作业",
            "K\t/home/demo/.codex/sessions/2026/12/02/r.jsonl",
        ]);
        check(raParsed.Buckets.Count == 2
              && raParsed.Buckets[0].Tool == "claude" && raParsed.Buckets[0].CacheWriteTokens == 200
              && raParsed.Buckets[1].Tool == "antigravity" && raParsed.Buckets[1].CacheWriteTokens == 0
              && raParsed.Sessions.Count == 2
              && raParsed.Sessions[0].Tool == "claude" && raParsed.Sessions[0].Cwd == "/home/demo/proj"
              && raParsed.Sessions[0].Model == "claude-sonnet-4-6" && raParsed.Sessions[0].Tokens == 7600
              && raParsed.Sessions[1].Tool == "antigravity"
              && raParsed.Files.Count == 1 && raParsed.KeptPaths.Contains("/home/demo/.codex/sessions/2026/12/02/r.jsonl"),
              "远端 Agent：多工具 F/K/U/S 与旧格式兼容解析");

        var cachedCodexFile = new RemoteAgentFile("/home/demo/.codex/sessions/2026/12/02/r.jsonl", "200:20")
        {
            Buckets = { new RemoteAgentBucket("codex", "2026-12-02T03", "gpt-5.4", 2, 300, 100, 600, 0) },
            Sessions = { new RemoteAgentSession("codex-1", "codex", "attention", raNow.AddSeconds(-100), "/home/demo/cx", "gpt-5.4", 1000, "Need confirm") },
        };
        var resolvedRA = MonitorEngine.ResolveRemoteAgents(
            new Dictionary<string, RemoteAgentFile>
            {
                ["/home/demo/.codex/sessions/2026/12/02/r.jsonl"] = cachedCodexFile,
                ["/home/demo/stale.jsonl"] = cachedCodexFile,
            },
            raParsed, raNow);
        check(resolvedRA.Data.Buckets.Count == 3 && resolvedRA.Data.Sessions.Count == 3
              && resolvedRA.Cache.Count == 2 && !resolvedRA.Cache.ContainsKey("/home/demo/stale.jsonl"),
              "远端 Agent：按文件签名复用缓存并清理失效文件");

        var staleWork = new RemoteAgentSession("s1", "claude", "working", raNow.AddSeconds(-350), "/d", "", 0, "w");
        var staleAttn = new RemoteAgentSession("s2", "codex", "attention", raNow.AddSeconds(-1900), "/d", "", 0, "a");
        var expired = new RemoteAgentSession("s3", "opencode", "done", raNow.AddSeconds(-7300), "/d", "", 0, "old");
        check(MonitorEngine.DecayRemoteAgentSession(staleWork, raNow)?.State == "done"
              && MonitorEngine.DecayRemoteAgentSession(staleAttn, raNow)?.State == "done"
              && MonitorEngine.DecayRemoteAgentSession(expired, raNow) == null,
              "远端 Agent：墙钟超时衰减与过期清理");

        var raSnap = AIUsage.RemoteSnapshot(resolvedRA.Data.Buckets, raNow);
        var raHours = raSnap["hours"] as JsonArray;
        check((long?)raSnap["today"]?["tokens"] == 8_600 && (int?)raSnap["today"]?["calls"] == 10
              && (long?)raSnap["week"]?["tokens"] == 13_600 && (int?)raSnap["week"]?["calls"] == 15
              && raHours?.Count == 24 && (long?)raHours[2] == 7_600 && (long?)raHours[3] == 1_000
              && raSnap["month"] == null
              && (raSnap["tools"] as JsonArray)?.Count == 3 && (bool?)raSnap["hasCost"] == false,
              "远端 Agent：多工具聚合、24h 分布与无费用标记");

        var demoUsage = DemoData.AgentUsage;
        var merged = AIUsage.MergedSnapshot(demoUsage, [raSnap]);
        var mergedHours = merged?["hours"] as JsonArray;
        var claudeTool = (merged?["tools"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(r => r["app"]?.GetValue<string>() == "claude");
        long demoH2 = (long?)((demoUsage["hours"] as JsonArray)?[2]) ?? 0;
        check((long?)merged?["today"]?["tokens"] == 8_408_600
              && (int?)merged?["today"]?["calls"] == 146
              && (int?)merged?["today"]?["err"] == 2
              && ((int?)merged?["today"]?["ttft"] ?? 0) > 0
              && ((int?)merged?["week"]?["calls"] ?? 0) > 146
              && ((long?)merged?["month"]?["tokens"] ?? 0) >= ((long?)merged?["week"]?["tokens"] ?? 0)
              && mergedHours?.Count == 24 && (long?)mergedHours[2] == demoH2 + 7_600
              && claudeTool?["window"] != null
              && (bool?)merged?["partialCost"] == true
              && (int?)merged?["dashboard"]?["tps"] == (int?)demoUsage["dashboard"]?["tps"]
              && ((merged?["dashboard"]?["models"] as JsonArray)?.Any(m => (double?)m?["cost"] > 0) == true),
              "远端 Agent：与本机用量合并（partialCost、加权 tps、24h、Claude 窗口、保留模型费用）");

        {
            var def = JsonSerializer.Deserialize<AppSettings>("{}", Json.Options)!;
            var legacyAuto = JsonSerializer.Deserialize<AppSettings>("""{"islandStartMode":"auto"}""", Json.Options)!;
            var custom = new AppSettings
            {
                AgentIslandEnabled = false,
                AgentAutoSwitch = true,
                IslandStartMode = IslandStartMode.Agent,
                AgentDesktopAlerts = true,
            };
            custom.PhonePush.Enabled = true;
            custom.PhonePush.Agents = true;
            var rt = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(custom, Json.Options), Json.Options)!;
            var withDisplay = custom.Clone();
            withDisplay.UsbDisplay = true;
            check(def.AgentIslandEnabled && !def.AgentAutoSwitch && def.IslandStartMode == IslandStartMode.Server
                  && legacyAuto.IslandStartMode == IslandStartMode.Server && !legacyAuto.AgentAutoSwitch
                  && !rt.AgentIslandEnabled && rt.AgentAutoSwitch && rt.IslandStartMode == IslandStartMode.Agent
                  && !custom.WantsAgentDesktopAlerts && !custom.WantsAgentPhonePush && !custom.WantsRemoteAgents
                  && withDisplay.WantsRemoteAgents,
                  "AgentIsland：配置默认值、旧版 auto 兼容迁移与关闭总开关后的后台门控");

            var cur = new AppSettings { LastAgentMode = true };
            var imp = new AppSettings { AgentIslandEnabled = false, AgentAutoSwitch = true, IslandStartMode = IslandStartMode.Remember, LastAgentMode = false };
            var applied = ConfigTransfer.Apply(cur, imp, ConfigTransfer.Mode.Replace);
            check(applied.IslandStartMode == IslandStartMode.Remember && applied.LastAgentMode == true
                  && !applied.AgentIslandEnabled && applied.AgentAutoSwitch,
                  "设置导入导出：替换模式保留上次界面模式记忆并迁移 AgentIsland 开关");
        }

        // 本机直读兜底统计（无 CC Switch 数据库时直接读取 Claude / Codex 本地日志）。
        var localHome = Path.Combine(Path.GetTempPath(), "si-local-ai-" + Guid.NewGuid().ToString("N"));
        try
        {
            var claudeDir = Path.Combine(localHome, ".claude", "projects", "demo");
            var codexDir = Path.Combine(localHome, ".codex", "sessions", "2026", "12", "02");
            Directory.CreateDirectory(claudeDir);
            Directory.CreateDirectory(codexDir);
            File.WriteAllLines(Path.Combine(claudeDir, "s1.jsonl"), [
                """{"type":"assistant","timestamp":"2026-12-02T10:30:00+08:00","message":{"id":"m1","model":"claude-sonnet-4-6","usage":{"input_tokens":100,"output_tokens":20,"cache_read_input_tokens":300,"cache_creation_input_tokens":10}}}""",
                """{"type":"assistant","timestamp":"2026-12-02T10:30:01+08:00","message":{"id":"m1","model":"claude-sonnet-4-6","usage":{"input_tokens":100,"output_tokens":50,"cache_read_input_tokens":300,"cache_creation_input_tokens":20}}}""",
            ]);
            File.WriteAllLines(Path.Combine(codexDir, "r.jsonl"), [
                """{"type":"session_meta","timestamp":"2026-12-02T03:00:00Z","payload":{"source":"cli","cwd":"/home/demo/cx"}}""",
                """{"type":"turn_context","timestamp":"2026-12-02T03:00:01Z","payload":{"model":"gpt-5.4"}}""",
                """{"type":"event_msg","timestamp":"2026-12-02T03:01:00Z","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":100,"cached_input_tokens":40,"output_tokens":20}}}}""",
                """{"type":"event_msg","timestamp":"2026-12-02T03:02:00Z","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":250,"cached_input_tokens":90,"output_tokens":50}}}}""",
            ]);
            long CodexTotal() => AIUsage.CollectLocalAgentBuckets(localHome, [], raNow, true)
                .Where(b => b.Tool == "codex").Sum(b => b.InputTokens + b.OutputTokens + b.CacheReadTokens);
            var filePath = Path.Combine(codexDir, "r.jsonl");
            var lines = File.ReadAllLines(filePath);
            var initialTokens = CodexTotal();
            File.AppendAllText(filePath, lines[^1].Replace("250", "350") + Environment.NewLine);
            var appendedTokens = CodexTotal();
            File.WriteAllLines(filePath, lines);
            check(initialTokens == 300 && appendedTokens == 400 && CodexTotal() == 300, "Codex 用量：增量、截断与累计计数去重");
            var fb = AIUsage.Snapshot(Path.Combine(localHome, "nonexistent.db"), localHome, raNow, dashboard: true);
            check(fb != null && (bool?)fb["hasCost"] == false
                  && (long?)fb["today"]?["tokens"] == 770 && (int?)fb["today"]?["calls"] == 3
                  && (fb["tools"] as JsonArray)?.Count == 2,
                  "AI 用量：无 CC Switch 数据库时直接从本地日志兜底统计");
        }
        finally { try { Directory.Delete(localHome, true); } catch { } }

        // 在本机 bash + python3 上真实跑一遍远端 Agent 采集脚本（4 工具 + SI_ASIG 缓存命中）。
        if (SelfTest.BashPath != null)
        {
            static bool HasPythonSqlite()
            {
                try
                {
                    using var p = Process.Start(new ProcessStartInfo("python3", "-c \"import sqlite3\"")
                    {
                        RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
                    });
                    p?.WaitForExit();
                    return p?.ExitCode == 0;
                }
                catch { return false; }
            }

            if (HasPythonSqlite())
            {
                var rHome = Path.Combine(Path.GetTempPath(), "si-remote-agents-" + Guid.NewGuid().ToString("N"));
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    var dto8 = now.AddSeconds(-20).ToOffset(TimeSpan.FromHours(8));
                    var isoRecent = dto8.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
                    var dayPath = now.UtcDateTime.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);

                    var agDir = Path.Combine(rHome, ".gemini", "antigravity", "brain", "ag-1", ".system_generated", "logs");
                    var clDir = Path.Combine(rHome, ".claude", "projects", "demo");
                    var cxDir = Path.Combine(rHome, ".codex", "sessions", dayPath);
                    var ocDir = Path.Combine(rHome, ".local", "share", "opencode");
                    foreach (var u in new[] { agDir, clDir, cxDir, ocDir }) Directory.CreateDirectory(u);

                    string T(string raw) => raw.Replace("__TS__", isoRecent);
                    File.WriteAllLines(Path.Combine(agDir, "transcript.jsonl"), [
                        T("""{"type":"USER_INPUT","created_at":"__TS__","cwd":"/home/demo/ag","content":"Check nodes"}"""),
                        T("""{"type":"PLANNER_RESPONSE","step_index":0,"created_at":"__TS__","model":"gemini-3-pro","input_tokens":100,"output_tokens":50,"cache_read_tokens":200,"cache_write_tokens":30,"tool_calls":[{"name":"run_command"}]}"""),
                    ]);
                    File.WriteAllLines(Path.Combine(clDir, "cl-1.jsonl"), [
                        T("""{"type":"user","timestamp":"__TS__","cwd":"/home/demo/cl","message":{"content":"<local-command>ignore</local-command>"}}"""),
                        T("""{"type":"user","timestamp":"__TS__","cwd":"/home/demo/cl","message":{"content":"Fix script"}}"""),
                        T("""{"type":"assistant","timestamp":"__TS__","message":{"id":"dup1","model":"claude-sonnet-4-6","stop_reason":"end_turn","usage":{"input_tokens":200,"output_tokens":80,"cache_read_input_tokens":500,"cache_creation_input_tokens":40}}}"""),
                        T("""{"type":"assistant","timestamp":"__TS__","message":{"id":"dup1","model":"claude-sonnet-4-6","stop_reason":"end_turn","usage":{"input_tokens":200,"output_tokens":80,"cache_read_input_tokens":500,"cache_creation_input_tokens":40}}}"""),
                    ]);
                    File.WriteAllLines(Path.Combine(cxDir, "cx-1.jsonl"), [
                        T("""{"type":"session_meta","timestamp":"__TS__","payload":{"source":"cli","cwd":"/home/demo/cx"}}"""),
                        T("""{"type":"turn_context","timestamp":"__TS__","payload":{"model":"gpt-5.4"}}"""),
                        T("""{"type":"event_msg","timestamp":"__TS__","payload":{"type":"task_started","turn_id":"t1"}}"""),
                        T("""{"type":"event_msg","timestamp":"__TS__","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":100,"cached_input_tokens":40,"output_tokens":20}}}}"""),
                        T("""{"type":"event_msg","timestamp":"__TS__","payload":{"type":"token_count","info":{"total_token_usage":{"input_tokens":250,"cached_input_tokens":90,"output_tokens":50}}}}"""),
                    ]);

                    var ocDb = Path.Combine(ocDir, "opencode.db");
                    var tsMs = now.AddSeconds(-15).ToUnixTimeMilliseconds();
                    using (var seed = Process.Start(new ProcessStartInfo("python3")
                    {
                        RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                        ArgumentList =
                        {
                            "-c",
                            """
                            import sqlite3, json, sys
                            conn = sqlite3.connect(sys.argv[1])
                            conn.execute("CREATE TABLE session (id TEXT, title TEXT, directory TEXT, parent_id TEXT)")
                            conn.execute("CREATE TABLE message (session_id TEXT, time_created INTEGER, data TEXT)")
                            conn.execute("INSERT INTO session VALUES ('oc-1', 'OpenCode fix', '/home/demo/oc', '')")
                            conn.execute("INSERT INTO message VALUES ('oc-1', ?, ?)", (int(sys.argv[2]), json.dumps({"role":"assistant","modelID":"qwen-3-coder","tokens":{"input":90,"output":30,"cache":{"read":150,"write":10}},"time":{"completed":int(sys.argv[2])}})))
                            conn.commit()
                            """,
                            ocDb, tsMs.ToString(CultureInfo.InvariantCulture)
                        }
                    })!) { seed.WaitForExit(); }

                    RemoteAgentData RunAgentsScript(IReadOnlyDictionary<string, string>? sigs)
                    {
                        var body = "printf '@@SI:BEGIN\\n@@SI:SEC agents\\n'\n" + RemoteScript.RemoteAgentsScript(sigs) + "\nprintf '@@SI:RC 0\\n@@SI:END\\n'";
                        var utf8NoBom = new UTF8Encoding(false);
                        var psi = new ProcessStartInfo(SelfTest.BashPath!)
                        {
                            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                            StandardInputEncoding = utf8NoBom, StandardOutputEncoding = utf8NoBom, StandardErrorEncoding = utf8NoBom,
                        };
                        psi.Environment["HOME"] = rHome;
                        psi.Environment["USERPROFILE"] = rHome;
                        psi.Environment.Remove("DSH_HOME");
                        psi.Environment["PYTHONIOENCODING"] = "utf-8";
                        psi.ArgumentList.Add("-s");
                        using var p = Process.Start(psi)!;
                        var outTask = p.StandardOutput.ReadToEndAsync();
                        var errTask = p.StandardError.ReadToEndAsync();
                        p.StandardInput.Write(body.Replace("\r\n", "\n"));
                        p.StandardInput.Close();
                        p.WaitForExit();
                        var text = outTask.Result + errTask.Result;
                        var sec = RemoteScript.Parse(text).Sections.GetValueOrDefault("agents");
                        return Parsers.RemoteAgents(sec?.Lines ?? []);
                    }

                    var firstRun = RunAgentsScript(null);
                    var toolsSeen = firstRun.Buckets.Select(b => b.Tool).ToHashSet();
                    var sessToolsSeen = firstRun.Sessions.Select(s => s.Tool).ToHashSet();
                    var clTotal = firstRun.Buckets.Where(b => b.Tool == "claude").Sum(b => b.InputTokens + b.OutputTokens + b.CacheReadTokens + b.CacheWriteTokens);
                    var cxTotal = firstRun.Buckets.Where(b => b.Tool == "codex").Sum(b => b.InputTokens + b.OutputTokens + b.CacheReadTokens + b.CacheWriteTokens);
                    check(toolsSeen.SetEquals(["antigravity", "claude", "codex", "opencode"])
                          && sessToolsSeen.SetEquals(["antigravity", "claude", "codex", "opencode"])
                          && clTotal == 820 && cxTotal == 300
                          && firstRun.Sessions.FirstOrDefault(s => s.Tool == "claude")?.Title == "Fix script"
                          && firstRun.Sessions.FirstOrDefault(s => s.Tool == "codex")?.State == "working",
                          "远端 Agent 采集脚本：4 工具读取、Claude 去重、Codex 增量差值");

                    var cacheMap = firstRun.Files.ToDictionary(f => f.Path, f => f);
                    var sigMap = cacheMap.ToDictionary(kv => kv.Key, kv => kv.Value.Sig);
                    var secondRun = RunAgentsScript(sigMap);
                    var cacheRound = MonitorEngine.ResolveRemoteAgents(cacheMap, secondRun, now.UtcDateTime);
                    check(secondRun.KeptPaths.Count == 4 && secondRun.Buckets.Count == 0
                          && cacheRound.Data.Buckets.Count == firstRun.Buckets.Count
                          && cacheRound.Data.Sessions.Count == firstRun.Sessions.Count,
                          "远端 Agent 采集脚本：未变更文件走 K 行签名缓存复用");

                    var cxPath = Path.Combine(cxDir, "cx-1.jsonl");
                    var cxBaseLines = File.ReadAllLines(cxPath).ToList();
                    const string askArgs = """{"questions":[{"title":"Allow run?"},{"title":"Save log?"}]}""";
                    var reply0 = """[{"answer":"Yes","questionItemId":"[\"request_user_input_async\",\"call_async1\",0]"}]""";
                    var reply1 = """[{"answer":"Yes","questionItemId":"[\"request_user_input_async\",\"call_async1\",1]"}]""";
                    cxBaseLines.Add(T(new JsonObject { ["type"] = "response_item", ["timestamp"] = "__TS__", ["payload"] = new JsonObject { ["type"] = "function_call", ["name"] = "request_user_input_async", ["call_id"] = "call_async1", ["arguments"] = askArgs } }.ToJsonString()));
                    cxBaseLines.Add(T(new JsonObject { ["type"] = "response_item", ["timestamp"] = "__TS__", ["payload"] = new JsonObject { ["type"] = "function_call_output", ["call_id"] = "call_async1", ["output"] = """{"accepted":true}""" } }.ToJsonString()));
                    cxBaseLines.Add(T(new JsonObject { ["type"] = "response_item", ["timestamp"] = "__TS__", ["payload"] = new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = "<environment_context><cwd>/home/demo/cx</cwd></environment_context>" }) } }.ToJsonString()));
                    File.WriteAllLines(cxPath, cxBaseLines);
                    var remAsk = RunAgentsScript(null).Sessions.FirstOrDefault(s => s.Tool == "codex")?.State;
                    cxBaseLines.Add(T(new JsonObject { ["type"] = "response_item", ["timestamp"] = "__TS__", ["payload"] = new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = $"<send_user_message_question_reply>\n{reply0}\n</send_user_message_question_reply>" }) } }.ToJsonString()));
                    File.WriteAllLines(cxPath, cxBaseLines);
                    var remPartial = RunAgentsScript(null).Sessions.FirstOrDefault(s => s.Tool == "codex")?.State;
                    cxBaseLines.Add(T(new JsonObject { ["type"] = "response_item", ["timestamp"] = "__TS__", ["payload"] = new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = $"<send_user_message_question_reply>\n{reply1}\n</send_user_message_question_reply>" }) } }.ToJsonString()));
                    File.WriteAllLines(cxPath, cxBaseLines);
                    var remAnswered = RunAgentsScript(null).Sessions.FirstOrDefault(s => s.Tool == "codex")?.State;
                    cxBaseLines.Add(T(new JsonObject { ["type"] = "response_item", ["timestamp"] = "__TS__", ["payload"] = new JsonObject { ["type"] = "function_call", ["name"] = "request_user_input_async", ["call_id"] = "call_async2", ["arguments"] = askArgs } }.ToJsonString()));
                    cxBaseLines.Add(T(new JsonObject { ["type"] = "response_item", ["timestamp"] = "__TS__", ["payload"] = new JsonObject { ["type"] = "message", ["role"] = "user", ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = "<environment_context/>" }, new JsonObject { ["type"] = "input_text", ["text"] = "继续运行" }) } }.ToJsonString()));
                    File.WriteAllLines(cxPath, cxBaseLines);
                    var remMultiBlock = RunAgentsScript(null).Sessions.FirstOrDefault(s => s.Tool == "codex")?.State;

                    var clPath = Path.Combine(clDir, "cl-1.jsonl");
                    var clLines = File.ReadAllLines(clPath).ToList();
                    clLines.Add(T("""{"type":"assistant","timestamp":"__TS__","message":{"id":"m_ask","model":"claude-sonnet-4-6","stop_reason":"tool_use","content":[{"type":"tool_use","name":"AskUserQuestion"}]}}"""));
                    clLines.Add(T("""{"type":"user","timestamp":"__TS__","cwd":"/home/demo/cl","message":{"content":[{"type":"text","text":"[Request interrupted by user for tool use]"}]}}"""));
                    File.WriteAllLines(clPath, clLines);
                    var remClDone = RunAgentsScript(null).Sessions.FirstOrDefault(s => s.Tool == "claude")?.State;
                    check(remAsk == "attention" && remPartial == "attention" && remAnswered == "working"
                          && remMultiBlock == "working" && remClDone == "done",
                          "远端 Agent 采集脚本：Codex 异步确认回复/多块消息与 Claude 用户中断解除待确认");

                    var v2Home = Path.Combine(Path.GetTempPath(), "si-ocv2-" + Guid.NewGuid().ToString("N"));
                    try
                    {
                        var v2Dir = Path.Combine(v2Home, ".local", "share", "opencode");
                        Directory.CreateDirectory(v2Dir);
                        var v2Db = Path.Combine(v2Dir, "opencode.db");
                        var oldTsMs = now.AddSeconds(-60).ToUnixTimeMilliseconds();
                        var newTsMs = now.AddSeconds(-10).ToUnixTimeMilliseconds();
                        using (var s2 = Process.Start(new ProcessStartInfo("python3")
                        {
                            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                            ArgumentList =
                            {
                                "-c",
                                """
                                import sqlite3, json, sys
                                conn = sqlite3.connect(sys.argv[1])
                                conn.execute("CREATE TABLE session (id TEXT, title TEXT, directory TEXT, parent_id TEXT)")
                                conn.execute("CREATE TABLE message (id TEXT, session_id TEXT, time_created INTEGER, data TEXT)")
                                conn.execute("CREATE TABLE session_v2 (id TEXT, title TEXT, directory TEXT, parent_id TEXT)")
                                conn.execute("CREATE TABLE session_message (id TEXT, session_id TEXT, type TEXT, seq INTEGER, time_created INTEGER, data TEXT)")
                                conn.execute("INSERT INTO session VALUES ('v1', 'Legacy v1', '/home/demo/v1', '')")
                                conn.execute("INSERT INTO message VALUES ('m0', 'v1', ?, ?)", (int(sys.argv[2]), json.dumps({"role":"assistant","modelID":"old-model","tokens":{"input":10,"output":5},"time":{"completed":int(sys.argv[2])}})))
                                conn.execute("INSERT INTO session_v2 VALUES ('v2a', 'Step5 fix', '/home/demo/oc2', '')")
                                conn.execute("INSERT INTO session_v2 VALUES ('v2b', 'Err run', '/home/demo/oc2', '')")
                                conn.execute("INSERT INTO session_message VALUES ('m1', 'v2a', 'assistant', 1, ?, ?)", (int(sys.argv[3]), json.dumps({"model":{"id":"step-5","providerID":"stepfun"},"finish":"tool-calls","tokens":{"input":100,"output":50,"reasoning":20,"cache":{"read":300,"write":0}},"time":{"created":int(sys.argv[3]),"completed":int(sys.argv[3])}})))
                                conn.execute("INSERT INTO session_message VALUES ('m2', 'v2b', 'assistant', 1, ?, ?)", (int(sys.argv[2]), json.dumps({"model":{"id":"step-5","providerID":"stepfun"},"tokens":{"input":40,"output":10,"reasoning":0,"cache":{"read":0,"write":0}},"time":{"completed":int(sys.argv[2])}})))
                                conn.execute("INSERT INTO session_message VALUES ('m3', 'v2b', 'idle', 2, ?, ?)", (int(sys.argv[3]), json.dumps({"outcome":"failed"})))
                                conn.commit()
                                """,
                                v2Db, oldTsMs.ToString(CultureInfo.InvariantCulture), newTsMs.ToString(CultureInfo.InvariantCulture)
                            }
                        })!) { s2.WaitForExit(); }

                        var body2 = "printf '@@SI:BEGIN\\n@@SI:SEC agents\\n'\n" + RemoteScript.RemoteAgentsScript(null) + "\nprintf '@@SI:RC 0\\n@@SI:END\\n'";
                        var utf8NoBom2 = new UTF8Encoding(false);
                        var psi2 = new ProcessStartInfo(SelfTest.BashPath!)
                        {
                            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                            StandardInputEncoding = utf8NoBom2, StandardOutputEncoding = utf8NoBom2, StandardErrorEncoding = utf8NoBom2,
                        };
                        psi2.Environment["HOME"] = v2Home;
                        psi2.Environment["USERPROFILE"] = v2Home;
                        psi2.Environment.Remove("DSH_HOME");
                        psi2.Environment["PYTHONIOENCODING"] = "utf-8";
                        psi2.ArgumentList.Add("-s");
                        using var p2 = Process.Start(psi2)!;
                        var out2 = p2.StandardOutput.ReadToEndAsync();
                        var err2 = p2.StandardError.ReadToEndAsync();
                        p2.StandardInput.Write(body2.Replace("\r\n", "\n"));
                        p2.StandardInput.Close();
                        p2.WaitForExit();
                        var v2Parsed = Parsers.RemoteAgents(RemoteScript.Parse(out2.Result + err2.Result).Sections.GetValueOrDefault("agents")?.Lines ?? []);
                        var v2Tok = v2Parsed.Buckets.Sum(b => b.InputTokens + b.OutputTokens + b.CacheReadTokens + b.CacheWriteTokens);
                        var v2Local = AIUsage.Snapshot(Path.Combine(v2Home, "none.db"), v2Home, now.UtcDateTime, dashboard: true);
                        check(v2Parsed.Buckets.All(b => b.Tool == "opencode" && b.Model == "step-5")
                              && v2Tok == 520
                              && v2Parsed.Sessions.FirstOrDefault(s => s.Id == "v2a")?.State == "working"
                              && v2Parsed.Sessions.FirstOrDefault(s => s.Id == "v2b")?.State == "error"
                              && v2Parsed.Sessions.FirstOrDefault(s => s.Id == "v2b")?.Model == "step-5"
                              && (long?)v2Local?["week"]?["tokens"] == 520,
                              "OpenCode v2：session_v2 / session_message、model.id 与本地兜底统计");

                        var dshHome = Path.Combine(Path.GetTempPath(), "si-dsh-" + Guid.NewGuid().ToString("N"));
                        try
                        {
                            var dshSessDir = Path.Combine(dshHome, ".dsh", "sessions", "ws-demo", "session-a1");
                            var dshProjDir = Path.Combine(dshHome, ".dsh", "storages", "session_projcache", "sessions");
                            Directory.CreateDirectory(dshSessDir);
                            Directory.CreateDirectory(dshProjDir);
                            var tsStr = newTsMs.ToString(CultureInfo.InvariantCulture);
                            string DshTs(string s) => s.Replace("__TS__", tsStr);
                            File.WriteAllLines(Path.Combine(dshSessDir, "session.v4.jsonl"), [
                                "null", // 非对象 JSON 不能中断后续有效事件或其他工具的采集。
                                """{"type":"request/context","time":1e309,"data":[]}""",
                                DshTs("""{"type":"session","id":"session-a1","cwd":"/home/demo/dsh","createdAt":__TS__}"""),
                                DshTs("""{"type":"session/title","time":__TS__,"data":{"title":"DSH Test Task"}}"""),
                                DshTs("""{"type":"turn/start","time":__TS__,"data":{"turn":1}}"""),
                                DshTs("""{"type":"assistant/message","time":__TS__,"data":{"message":{"role":"assistant","source":{"kind":"model","model":"deepseek-flash"}},"usage":{"inputTokens":200,"outputTokens":50,"cacheReadTokens":1000,"cacheWriteTokens":0,"totalTokens":1250}}}"""),
                            ]);
                            // 坏缓存不能阻断后面有效缓存；B2 的坏字段回退读取 turns 和 identity.createdAt。
                            File.WriteAllText(Path.Combine(dshProjDir, "0-invalid.json"), "[]");
                            File.WriteAllText(Path.Combine(dshProjDir, "session-a1.json"),
                                DshTs("""{"version":7,"record":{"identity":{"createdAt":__TS__,"cwd":"/home/demo/dsh"},"rows":{"tokenUsage":{"val":{"totals":{"uncachedInputTokens":200,"outputTokens":50,"cacheReadTokens":1000,"cacheWriteTokens":0}}},"modelSelection":{"val":{"lastUsed":{"model":"deepseek-flash"}}},"sessionStats":{"val":{"steps":1,"turns":1}},"sessionListMetadata":{"val":{"lastPromptAt":__TS__}}}}}"""));
                            File.WriteAllText(Path.Combine(dshProjDir, "session-b2.json"),
                                DshTs("""{"version":7,"record":{"identity":{"createdAt":__TS__,"cwd":"/home/demo/dsh2"},"rows":{"tokenUsage":{"val":{"totals":{"uncachedInputTokens":300,"outputTokens":100,"cacheReadTokens":600,"cacheWriteTokens":0}}},"modelSelection":{"val":{"lastUsed":{"model":"deepseek-reasoner"}}},"sessionStats":{"val":{"steps":"invalid","turns":2}},"sessionListMetadata":{"val":["invalid"]},"title":{"val":"ProjCache Fallback"}}}}"""));

                            var bodyDsh = "printf '@@SI:BEGIN\\n@@SI:SEC agents\\n'\n" + RemoteScript.RemoteAgentsScript(null) + "\nprintf '@@SI:RC %s\\n@@SI:END\\n' \"$?\"";
                            var psiDsh = new ProcessStartInfo(SelfTest.BashPath!)
                            {
                                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                                StandardInputEncoding = utf8NoBom2, StandardOutputEncoding = utf8NoBom2, StandardErrorEncoding = utf8NoBom2,
                            };
                            psiDsh.Environment["HOME"] = dshHome;
                            psiDsh.Environment["USERPROFILE"] = dshHome;
                            psiDsh.Environment.Remove("DSH_HOME");
                            psiDsh.Environment.Remove("XDG_DATA_HOME");
                            psiDsh.Environment["PYTHONIOENCODING"] = "utf-8";
                            psiDsh.ArgumentList.Add("-s");
                            using var pDsh = Process.Start(psiDsh)!;
                            var outDsh = pDsh.StandardOutput.ReadToEndAsync();
                            var errDsh = pDsh.StandardError.ReadToEndAsync();
                            pDsh.StandardInput.Write(bodyDsh.Replace("\r\n", "\n"));
                            pDsh.StandardInput.Close();
                            pDsh.WaitForExit();
                            var dshSection = RemoteScript.Parse(outDsh.Result + errDsh.Result).Sections.GetValueOrDefault("agents");
                            var dshParsed = Parsers.RemoteAgents(dshSection?.Lines ?? []);
                            var dshRemTok = dshParsed.Buckets.Sum(b => b.InputTokens + b.OutputTokens + b.CacheReadTokens + b.CacheWriteTokens);
                            var dshLocal = AIUsage.Snapshot(Path.Combine(dshHome, "none.db"), dshHome, now.UtcDateTime, dashboard: true);
                            check(dshSection?.ExitCode == 0 && dshParsed.Buckets.All(b => b.Tool == "dsh")
                                  && dshRemTok == 2250 && dshParsed.Buckets.Sum(b => b.Calls) == 3
                                  && dshParsed.Sessions.FirstOrDefault(s => s.Id == "session-a1")?.State == "working"
                                  && dshParsed.Sessions.FirstOrDefault(s => s.Id == "session-b2")?.State == "done"
                                  && (long?)dshLocal?["week"]?["tokens"] == 2250,
                                  "DeepSeek Harness (dsh)：jsonl 事件解析、projcache 兜底去重与异常字段容错");
                        }
                        finally { try { Directory.Delete(dshHome, true); } catch { } }
                    }
                    finally { try { Directory.Delete(v2Home, true); } catch { } }
                }
                finally { try { Directory.Delete(rHome, true); } catch { } }
            }
        }
    }

    /// 一段样例输出：每段 (名字, 退出码, 行)；退出码为 null 时这段整个缺失（输出被截断等）。
    static RemoteScript.Parsed Output(params (string Name, int? Rc, string[] Lines)[] secs)
    {
        var lines = new List<string> { "@@SI:BEGIN" };
        foreach (var (name, rc, body) in secs)
        {
            if (rc == null) continue;
            lines.Add($"@@SI:SEC {name}");
            lines.AddRange(body);
            lines.Add($"@@SI:RC {rc}");
        }
        lines.Add("@@SI:END");
        return RemoteScript.Parse(string.Join("\n", lines));
    }

    /// 用一个不连网的引擎（主机设为停用，不会真的轮询）走几轮 Ingest。
    static async Task IngestScenarios(Action<bool, string> check)
    {
        var store = new ConfigStore(persist: false);
        store.Settings.SoundEnabled = false;
        store.Settings.IslandAlerts = false;
        var engine = new MonitorEngine(store, history: new HistoryStore(persist: false));
        var events = new List<IslandEvent>();
        engine.EventEmitted += events.Add;
        HostConfig Host(HostKind kind, Action<HostConfig>? edit = null)
        {
            var h = new HostConfig("x", kind: kind) { Enabled = false };
            edit?.Invoke(h);
            store.Settings.Hosts.Add(h);
            return h;
        }
        Task Ingest(HostConfig h, params (string, int?, string[])[] secs) => engine.Ingest(store.Host(h.Id) ?? h, Output(secs), 0.1);
        const string py = "4242 100 50.0 1000 python train.py";

        // 直连：进程列表出错的那一轮不报结束，下一轮读全了才报
        var d = Host(HostKind.Direct);
        await Ingest(d, ("procs", 0, [py]));
        await Ingest(d, ("procs", 1, []));
        check(events.Count == 0 && engine.Snapshots[d.Id].Jobs.Select(j => j.Id).SequenceEqual(["4242"]), "流程：进程列表出错时不报结束，列表沿用上一轮");
        await Ingest(d, ("procs", 0, []));
        check(events.Count == 1 && events[0].Kind == EventKind.Finished, "流程：之后读全了、进程确实不在了才报结束");

        // Slurm：squeue 出错的那一轮不报结束
        events.Clear();
        var s = Host(HostKind.Slurm);
        await Ingest(s, ("squeue", 0, ["101|relax|RUNNING|1:00:00|2:00:00|1|cn01|cpu"]));
        await Ingest(s, ("squeue", 1, ["slurm_load_jobs error: Socket timed out on send/recv operation"]));
        check(events.Count == 0 && engine.Snapshots[s.Id].Jobs.Select(j => j.Id).SequenceEqual(["101"]), "流程：squeue 出错时不报结束");

        // 关闭"监控任务"、只读进度文件：没有队列 / 进程段也照常更新
        var p = Host(HostKind.Direct, h => h.WatchJobs = false);
        await Ingest(p, ("progress", 0, ["@@SI:FILE /home/u/.serverisland/progress/a.json", """{"name":"train","progress":0.4,"message":"step 4/10"}"""]));
        check(engine.Snapshots[p.Id].Jobs.Count(j => j.Source == JobSource.ProgressFile) == 1, "流程：关闭监控任务时进度文件照常显示");

        // 手动监听：watch 段缺失时不报结束、不取消监听；确实不在了才报
        events.Clear();
        var w = Host(HostKind.Direct, h => h.Watched = [new WatchedProcess { Pid = "999", Name = "sim" }]);
        await Ingest(w, ("procs", 0, []), ("watch", 0, ["999 100 1.0 100 ./sim"]));
        await Ingest(w, ("procs", 0, []), ("watch", null, []));
        check(events.Count == 0 && store.Host(w.Id)?.Watched.Count == 1, "流程：监听段缺失时不报结束、不取消监听");
        await Ingest(w, ("procs", 0, []), ("watch", 0, []));
        check(events.Count == 1 && store.Host(w.Id)?.Watched.Count == 0, "流程：监听的进程确实不在了才报结束");

        // 数组总数随运行中任务保存，重启后用它检查 accounting 的覆盖范围。
        var a = Host(HostKind.Slurm);
        var array = new RemoteJob("500", "scan", JobState.Running, JobSource.Slurm) { Array = new ArrayInfo { BaseID = "500", Total = 2 } };
        var dir = Path.Combine(Path.GetTempPath(), "si-array-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var saved = new HistoryStore(directory: dir);
            saved.SetActive(a.Id, [array]);
            check(new HistoryStore(directory: dir).ActiveJobs(a.Id).FirstOrDefault()?.ArrayTotal == 2, "数组历史：重启后保留已知总数");
            array.Array.Total = 3;
            saved.SetActive(a.Id, [array]);
            check(new HistoryStore(directory: dir).ActiveJobs(a.Id).FirstOrDefault()?.ArrayTotal == 3, "数组历史：总数变化时立即保存");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }

        array.Array.Total = 2;
        engine.History.SetActive(a.Id, [array]);
        var gone = engine.History.ActiveJobs(a.Id);
        events.Clear();
        foreach (var (states, expected, label) in new (string[], string, string)[]
        {
            (["RUNNING"], HistoryEntry.EndedUnknown, "仍运行"),
            (["SPECIAL_EXIT"], HistoryEntry.EndedUnknown, "未知状态"),
            (["COMPLETED"], HistoryEntry.EndedUnknown, "记录不全"),
            ([], HistoryEntry.EndedUnknown, "没有记录"),
            (["COMPLETED", "COMPLETED"], "COMPLETED", "全部完成"),
            (["FAILED"], "FAILED", "明确失败"),
        })
        {
            var finals = Parsers.Sacct(states.Select((s, i) => $"500_{i + 1}|scan|{s}|00:01:00|0:0"));
            engine.RecordEndedWhileAway(a, gone, finals);
            check(engine.History.Entries(a.Id).FirstOrDefault()?.State == expected && events.Count == 0,
                  $"数组补记：{label}时状态正确且不弹提醒");
        }
        // 老版本 active-jobs.json 没有 arrayTotal，仍能读取，但不能据此确认数组整体成功。
        var old = System.Text.Json.JsonSerializer.Deserialize<HistoryStore.ActiveJob>(
            """{"id":"500","name":"scan","slurm":true,"seenAt":"2026-01-01T00:00:00Z"}""", Json.Options)!;
        old.SeenAt = DateTime.Now;
        engine.RecordEndedWhileAway(a, [old], Parsers.Sacct(["500_1|scan|COMPLETED|00:01:00|0:0"]));
        check(old.ArrayTotal == null && engine.History.Entries(a.Id).FirstOrDefault()?.State == HistoryEntry.EndedUnknown,
              "数组补记：旧记录没有总数时保守记为结果未知");

        // 关注：只提醒关注的任务时，没关注的任务结束不提醒；关注的任务结束后自动取消关注
        events.Clear();
        var f = Host(HostKind.Direct);
        string[] two = ["4242 100 50.0 1000 python train.py", "4343 100 50.0 1000 python eval.py"];
        await Ingest(f, ("procs", 0, two));
        if (engine.Snapshots[f.Id].Jobs.FirstOrDefault(j => j.Id == "4242") is { } j1) engine.ToggleStar(f.Id, j1);
        store.Settings.AlertScope = AlertScope.Starred;
        await Ingest(f, ("procs", 0, []));
        check(events.Count == 1 && events[0].JobID == "4242", "关注：只提醒关注的任务时，没关注的任务结束不提醒");
        check(!store.Settings.StarredJobs.Any(x => x.HostID == f.Id), "关注：任务结束后自动取消关注");
        await Ingest(f, ("procs", 0, two));
        if (engine.Snapshots[f.Id].Jobs.FirstOrDefault(j => j.Id == "4343") is { } j2) engine.ToggleStar(f.Id, j2);
        await Ingest(f, ("procs", 1, []));
        check(engine.IsStarred(f.Id, "4343"), "关注：进程列表出错时不取消关注");
        events.Clear();
        store.Settings.AlertFinished = false;
        await Ingest(f, ("procs", 0, []));
        check(events.Count == 0, "提醒设置：关掉“完成”后不提醒结束");
        store.Settings.AlertFinished = true;
        store.Settings.AlertScope = AlertScope.All;
        var sa = Host(HostKind.Slurm);
        await Ingest(sa, ("squeue", 0, ["700_1|scan|RUNNING|0:10|1:00:00|1|cn01|cpu|700|1", "700_[2-5]|scan|PENDING|0:00|1:00:00|1|(Priority)|cpu|700|[2-5]"]));
        if (engine.Snapshots[sa.Id].Jobs.FirstOrDefault() is { } g) engine.ToggleStar(sa.Id, g);
        check(store.Settings.StarredJobs.LastOrDefault()?.JobID == "700" && engine.IsStarred(sa.Id, "700"), "关注：数组作业按主编号关注");

        // 远端 AI Agent：首次采集不误报，状态切换到 done/attention 时触发桌面提醒，静音主机不报。
        events.Clear();
        var prevAgentAlerts = store.Settings.AgentDesktopAlerts;
        store.Settings.AgentDesktopAlerts = true;
        var ra = Host(HostKind.Direct, x => { x.ReadRemoteAgents = true; x.Enabled = true; });
        var nowTs = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await Ingest(ra, ("procs", 0, []), ("agents", 0, [$"S\tclaude\tr1\tworking\t{nowTs}\t/home/demo/app\tclaude-sonnet-4-6\t5000\tFix bug"]));
        var firstSilent = events.Count == 0;
        var hasRemoteMerged = engine.AllAgentSessions.Any(s => s.HostID == ra.Id && s.Model == "claude-sonnet-4-6" && s.Tokens == 5000);
        await Ingest(ra, ("procs", 0, []), ("agents", 0, [$"S\tclaude\tr1\tdone\t{nowTs}\t/home/demo/app\tclaude-sonnet-4-6\t5000\tFix bug"]));
        var doneFired = events.Count == 1 && events[0].IsAgent && events[0].Kind == EventKind.Finished;
        events.Clear();
        if (store.Host(ra.Id) is { } raHost1) raHost1.Muted = true;
        await Ingest(ra, ("procs", 0, []), ("agents", 0, [$"S\tclaude\tr1\tattention\t{nowTs}\t/home/demo/app\tclaude-sonnet-4-6\t5000\tFix bug"]));
        var mutedSilent = events.Count == 0;
        if (store.Host(ra.Id) is { } raHost2) raHost2.Muted = false;
        await Ingest(ra, ("procs", 0, []), ("agents", 0, [$"S\tcodex\tr2\tattention\t{nowTs}\t/home/demo/app\tgpt-5.4\t2000\tConfirm?"]));
        var attnFired = events.Count == 1 && events[0].IsAgent && events[0].Kind == EventKind.Warning;
        await Ingest(ra, ("procs", 0, []), ("agents", 0, [$"S\tcodex\tr3\tattention\t{nowTs - 1900}\t/home/demo/app\tgpt-5.4\t2000\tStale confirm"]));
        var decayedOnRead = engine.RemoteAgentSessions.FirstOrDefault(s => s.Id == "r3")?.State == AgentState.Done;
        store.Settings.AgentDesktopAlerts = prevAgentAlerts;
        check(firstSilent && hasRemoteMerged && doneFired && mutedSilent && attnFired && decayedOnRead,
              "流程：远端 Agent 状态流转提醒、汇总入 AllAgentSessions、静音拦截与读取时衰减");

        // 长时间无新输出疑似卡住提醒：仅关注/监听任务生效，同一次停滞只报一次，恢复后可重触发。
        events.Clear();
        var stHost = Host(HostKind.Slurm);
        var mtimeOld = nowTs - 3600;
        var mtimeOld2 = nowTs - 3500;
        var mtimeFresh = nowTs - 60;
        (string, int?, string[])[] StallApps(long m901) =>
        [
            ("squeue", 0, ["901|relax|RUNNING|1:00:00|2:00:00|1|cn01|cpu", "902|other|RUNNING|1:00:00|2:00:00|1|cn02|cpu"]),
            ("apps", 0, [
                "@@SI:DIR 901|/home/demo/w1", "kind=nep", $"mtime={m901}", "total=100", "last=10 0.1", "done=0",
                "@@SI:DIR 902|/home/demo/w2", "kind=nep", $"mtime={mtimeOld}", "total=100", "last=10 0.1", "done=0",
            ]),
        ];
        await Ingest(stHost, StallApps(mtimeOld));
        if (engine.Snapshots[stHost.Id].Jobs.FirstOrDefault(j => j.Id == "901") is { } j901)
            engine.ToggleStar(stHost.Id, j901);
        var stallOffSilent = events.Count == 0;
        store.Settings.AlertStalled = true;
        await Ingest(stHost, StallApps(mtimeOld));
        var stallStarredFired = events.Count == 1 && events[0].Kind == EventKind.Warning && events[0].JobID == "901";
        events.Clear();
        await Ingest(stHost, StallApps(mtimeOld));
        var stallDeduped = events.Count == 0;
        await Ingest(stHost, StallApps(mtimeFresh));
        await Ingest(stHost, StallApps(mtimeOld2));
        var stallReArmed = events.Count == 1 && events[0].JobID == "901";
        store.Settings.AlertStalled = false;
        check(stallOffSilent && stallStarredFired && stallDeduped && stallReArmed,
              "流程：停滞提醒仅对关注/监听生效，同停滞期不重复，恢复后可重报");

        // v0.6.0：agy 归一化去重、CC Switch 模型单价匹配（未匹配省略 cost 供 UI 显示 —）、错误尾行提取与历史合并。
        var agyNow = DateTime.UtcNow;
        var agyHour = agyNow.ToString("yyyy-MM-ddTHH", CultureInfo.InvariantCulture);
        RemoteAgentBucket[] agyBuckets =
        [
            new RemoteAgentBucket("agy", agyHour, "claude-sonnet-4-6", 2, 1_000_000, 100_000, 0, 0),
            new RemoteAgentBucket("antigravity", agyHour, "mystery-model-x", 1, 10_000, 2_000, 0, 0),
        ];
        var testPrices = new Dictionary<string, AIUsage.ModelPrice>(StringComparer.OrdinalIgnoreCase)
        {
            ["claude-sonnet-4-6"] = new AIUsage.ModelPrice(3e-6, 15e-6, 3e-7, 0),
        };
        var pricedRemote = AIUsage.RemoteSnapshot(agyBuckets, agyNow.ToLocalTime(), prices: testPrices);
        var prTools = pricedRemote["tools"] as JsonArray ?? [];
        var prModels = pricedRemote["dashboard"]?["models"] as JsonArray ?? [];
        double? matchedCost = prModels.OfType<JsonObject>().FirstOrDefault(m => m["model"]?.GetValue<string>() == "claude-sonnet-4-6")?["cost"]?.GetValue<double>();
        bool unmatchedHasKey = prModels.OfType<JsonObject>().FirstOrDefault(m => m["model"]?.GetValue<string>() == "mystery-model-x")?["cost"] != null;
        bool agyMergedOk = DisplayLink.ToolName("agy") == "Antigravity"
            && prTools.Count == 1 && prTools[0]?["app"]?.GetValue<string>() == "antigravity"
            && Math.Abs((matchedCost ?? 0) - 4.5) < 1e-6 && !unmatchedHasKey
            && pricedRemote["partialCost"]?.GetValue<bool>() == true && pricedRemote["hasCost"]?.GetValue<bool>() == true;

        var tailOut = Parsers.FailureTail(["step 1\rstep 2", "", "@@SI:PATH /tmp/a.err", "line a", "line b", "line c", "line d", "line e", "line f"], 5);
        bool tailOk = tailOut == "line b\nline c\nline d\nline e\nline f";

        var hs = new HistoryStore(persist: false);
        hs.Record(stHost.Id, new HistoryEntry { Id = "777", Name = "fail_job", State = "FAILED", Elapsed = 12, EndedAt = DateTime.Now, Dir = "/tmp/w" });
        hs.UpdateErrorTail(stHost.Id, "777", "  CUDA out of memory  \n");
        var mergedErr = HistoryStore.Merge(
            [new HistoryEntry { Id = "777", Name = "fail_job", State = "FAILED", Elapsed = 12, EndedAt = DateTime.Now }],
            hs.Entries(stHost.Id));
        bool histErrOk = mergedErr.FirstOrDefault()?.ErrorTail == "CUDA out of memory";

        var slurmErrScript = RemoteScript.FailureLogScript(stHost, "12345", "/tmp/w");
        var directEmptyScript = RemoteScript.FailureLogScript(Host(HostKind.Direct), "99", "");
        bool errScriptOk = slurmErrScript?.Contains("@@SI:SEC errlog") == true && directEmptyScript == null;

        var tmpRoot = Path.Combine(Path.GetTempPath(), $"si-aiusage-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpRoot);
        bool dbOk = false;
        try
        {
            var dbFile = Path.Combine(tmpRoot, "cc.db");
            var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using (var conn = new SqliteConnection($"Data Source={dbFile};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    CREATE TABLE proxy_request_logs(app_type TEXT, model TEXT, data_source TEXT, status_code INTEGER, created_at INTEGER, input_tokens INTEGER, output_tokens INTEGER, cache_read_tokens INTEGER, cache_creation_tokens INTEGER, input_token_semantics INTEGER, total_cost_usd REAL, latency_ms INTEGER, first_token_ms INTEGER, session_id TEXT, error_message TEXT);
                    CREATE TABLE model_pricing(model_id TEXT, input_cost_per_million REAL, output_cost_per_million REAL, cache_read_cost_per_million REAL, cache_creation_cost_per_million REAL);
                    INSERT INTO proxy_request_logs VALUES('agy', 'gemini-4-pro', 'proxy', 200, {nowSec}, 1000, 200, 0, 0, 0, 0.05, 500, 100, 's1', '');
                    INSERT INTO model_pricing VALUES('claude-opus-4-6', 15.0, 75.0, 1.5, 18.75);
                    """;
                cmd.ExecuteNonQuery();
            }
            var loadedPrices = AIUsage.ModelPrices(dbFile);
            var snap = AIUsage.Snapshot(dbFile, tmpRoot, DateTime.Now, dashboard: true);
            var snapTools = snap?["tools"] as JsonArray ?? [];
            dbOk = loadedPrices.ContainsKey("claude-opus-4-6") && loadedPrices.ContainsKey("gemini-4-pro")
                && snapTools.Count == 1 && snapTools[0]?["app"]?.GetValue<string>() == "antigravity";
        }
        finally { try { Directory.Delete(tmpRoot, true); } catch { } }

        check(agyMergedOk && tailOk && histErrOk && errScriptOk && dbOk,
              "v0.6.0：agy 归并、CC Switch 单价回退（未匹配置空）与失败日志尾部抓取/持久化");

        // 副屏 AiUsageMessage：合并本机与远端用量、生成 sources[]、保证 month >= week 且去掉重模型明细。
        var dlData = new RemoteAgentData { Buckets = agyBuckets.ToList() };
        var dlRemote = new List<(Guid Id, string Name, RemoteAgentData Data)> { (ra.Id, "gpu-01", dlData) };
        var dlMsgMerged = DisplayLink.AiUsageMessage(DemoData.AgentUsage, dlRemote, testPrices, agyNow.ToLocalTime());
        var dlSources = dlMsgMerged?["sources"] as JsonArray ?? [];
        var dlTools = dlMsgMerged?["tools"] as JsonArray ?? [];
        bool dlNoDash = dlMsgMerged?["dashboard"] == null
            && dlMsgMerged?["week"]?["models"] == null
            && dlTools.OfType<JsonObject>().All(t => t["models"] == null && t["hours"] == null && t["month"] == null);
        long dlWeekTok = dlMsgMerged?["week"]?["tokens"]?.GetValue<long>() ?? 0;
        long dlMonthTok = dlMsgMerged?["month"]?["tokens"]?.GetValue<long>() ?? 0;
        var dlRemoteOnly = DisplayLink.AiUsageMessage(null, dlRemote, testPrices, agyNow.ToLocalTime());
        bool dlRemoteOnlyOk = dlRemoteOnly?["monthScope"]?.GetValue<string>() == "7d"
            && dlRemoteOnly["month"]?["calls"]?.GetValue<int>() == 3
            && (dlRemoteOnly["sources"] as JsonArray)?.Count == 1;
        check(dlSources.Count == 2 && dlNoDash && dlMonthTok >= dlWeekTok && dlRemoteOnlyOk,
              "副屏 AI：合并本机与远端用量、按来源列表、month 补齐与裁剪大模型表");

        // Token B 单位 & 按模型缓存率 / 速度 / 首字 / 错误 / provider 去前缀归一化合并
        bool fmtOk = Format.Tokens(2_000_000_000) == "2B"
            && Format.Tokens(1_540_000_000) == "1.5B"
            && Format.Tokens(999_960_000) == "1B"
            && Format.Tokens(999_940_000) == "999.9M"
            && Format.Tokens(120_000_000_000) == "120B";

        bool perfModelOk = false;
        var perfRoot = Path.Combine(Path.GetTempPath(), $"si-perf-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(perfRoot);
        try
        {
            var perfDb = Path.Combine(perfRoot, "perf.db");
            var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using (var conn = new SqliteConnection($"Data Source={perfDb};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    CREATE TABLE proxy_request_logs(app_type TEXT, model TEXT, data_source TEXT, status_code INTEGER, created_at INTEGER, input_tokens INTEGER, output_tokens INTEGER, cache_read_tokens INTEGER, cache_creation_tokens INTEGER, input_token_semantics INTEGER, total_cost_usd REAL, latency_ms INTEGER, first_token_ms INTEGER, session_id TEXT, error_message TEXT);
                    INSERT INTO proxy_request_logs VALUES('claude', 'anthropic/claude-sonnet-4-6', 'proxy', 200, {nowSec}, 100, 100, 800, 100, 2, 0.05, 1100, 100, 's1', '');
                    INSERT INTO proxy_request_logs VALUES('claude', 'claude-sonnet-4-6', 'proxy', 500, {nowSec}, 0, 0, 0, 0, 2, 0.0, 500, 300, 's1', 'err');
                    """;
                cmd.ExecuteNonQuery();
            }
            var snap = AIUsage.Snapshot(perfDb, perfRoot, DateTime.Now, dashboard: true);
            var dashMods = snap?["dashboard"]?["models"] as JsonArray ?? [];
            if (dashMods.Count == 1 && dashMods[0] is JsonObject m)
            {
                perfModelOk = m["model"]?.GetValue<string>() == "claude-sonnet-4-6"
                    && m["calls"]?.GetValue<int>() == 2
                    && m["err"]?.GetValue<int>() == 1
                    && m["cache"]?.GetValue<int>() == 800
                    && m["ttft"]?.GetValue<int>() == 200
                    && m["tps"]?.GetValue<int>() == 100
                    && (m["days"] as JsonArray)?.Count == 7
                    && (m["hours"] as JsonArray)?.Count == 24;
            }
        }
        finally { try { Directory.Delete(perfRoot, true); } catch { } }

        var stepBucket = new RemoteAgentBucket("opencode", agyHour, "stepfun/step-5", 5, 100_000, 20_000, 400_000, 0);
        var remPerfSnap = AIUsage.RemoteSnapshot([stepBucket], agyNow.ToLocalTime());
        var remMod = (remPerfSnap["dashboard"]?["models"] as JsonArray)?[0] as JsonObject;
        bool remPerfOk = remMod?["model"]?.GetValue<string>() == "step-5"
            && remMod?["cache"]?.GetValue<int>() == 800
            && (remMod?["days"] as JsonArray)?.Count == 7
            && (remMod?["hours"] as JsonArray)?.Count == 24;
        check(fmtOk && perfModelOk && remPerfOk,
              "Token 格式化（B 单位）与按模型缓存命中 / 速度 / 首字 / 去前缀归一化");

        // CC Switch 价格增强：split 列全为 0 但 total_cost_usd > 0 的模型、-preview / 档位后缀 / 4 位日期 / 多级前缀 / rollups。
        bool priceFixOk = false;
        var priceRoot = Path.Combine(Path.GetTempPath(), $"si-price-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(priceRoot);
        try
        {
            var priceDb = Path.Combine(priceRoot, "price.db");
            var nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using (var conn = new SqliteConnection($"Data Source={priceDb};Pooling=False"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    CREATE TABLE proxy_request_logs(app_type TEXT, model TEXT, data_source TEXT, status_code INTEGER, created_at INTEGER, input_tokens INTEGER, output_tokens INTEGER, cache_read_tokens INTEGER, cache_creation_tokens INTEGER, input_token_semantics INTEGER, input_cost_usd REAL, output_cost_usd REAL, cache_read_cost_usd REAL, cache_creation_cost_usd REAL, total_cost_usd REAL, latency_ms INTEGER, first_token_ms INTEGER, session_id TEXT, error_message TEXT);
                    CREATE TABLE model_pricing(model_id TEXT, display_name TEXT, input_cost_per_million REAL, output_cost_per_million REAL, cache_read_cost_per_million REAL, cache_creation_cost_per_million REAL);
                    CREATE TABLE usage_daily_rollups(date TEXT, app_type TEXT, model TEXT, input_tokens INTEGER, output_tokens INTEGER, cache_read_tokens INTEGER, cache_creation_tokens INTEGER, total_cost_usd REAL, input_token_semantics INTEGER);
                    INSERT INTO proxy_request_logs VALUES('opencode', 'step-5', 'opencode_session', 200, {nowSec}, 10000, 1000, 0, 0, 0, 0, 0, 0, 0, 0.015, 500, 100, 's1', '');
                    INSERT INTO proxy_request_logs VALUES('opencode', 'custom-total-only', 'opencode_session', 200, {nowSec}, 100000, 20000, 0, 0, 0, 0, 0, 0, 0, 0.20, 500, 100, 's2', '');
                    INSERT INTO model_pricing VALUES('step-5-preview', 'Step 5 Preview', 0.98, 2.80, 0.10, 0);
                    INSERT INTO model_pricing VALUES('gemini-2.5-pro', 'Gemini 2.5 Pro', 1.25, 10.0, 0.125, 0);
                    INSERT INTO model_pricing VALUES('step-3.5-flash-2603', 'Step 3.5 Flash 2603', 0.10, 0.30, 0.02, 0);
                    INSERT INTO model_pricing VALUES('gpt-5.4', 'GPT-5.4', 2.50, 15.0, 0.25, 0);
                    INSERT INTO usage_daily_rollups VALUES('2026-11-01', 'claude', 'legacy-rollup-model', 100000, 20000, 0, 0, 0.40, 2);
                    """;
                cmd.ExecuteNonQuery();
            }
            var loaded = AIUsage.ModelPrices(priceDb);
            var stepMatch = AIUsage.MatchModelPrice("openrouter/stepfun/step-5", loaded);
            var stepCompact = AIUsage.MatchModelPrice("Step5", loaded);
            var stepDisp = AIUsage.MatchModelPrice("Step 5", loaded);
            var hTiered = AIUsage.MatchModelPrice("gemini-2.5-pro-tiered-high", loaded);
            var hParens = AIUsage.MatchModelPrice("Gemini 2.5 Pro (Medium)", loaded);
            var flash35 = AIUsage.MatchModelPrice("step-3.5-flash", loaded);
            var totalOnly = AIUsage.MatchModelPrice("custom-total-only", loaded);
            var rollupMod = AIUsage.MatchModelPrice("legacy-rollup-model", loaded);
            bool noMiniMisMatch = AIUsage.MatchModelPrice("gpt-5.4-mini", loaded) == null;
            priceFixOk = Math.Abs((stepMatch?.InputPerToken ?? 0) - 0.98e-6) < 1e-12
                && Math.Abs((stepCompact?.InputPerToken ?? 0) - 0.98e-6) < 1e-12
                && Math.Abs((stepDisp?.OutputPerToken ?? 0) - 2.80e-6) < 1e-12
                && Math.Abs((hTiered?.InputPerToken ?? 0) - 1.25e-6) < 1e-12
                && Math.Abs((hParens?.InputPerToken ?? 0) - 1.25e-6) < 1e-12
                && Math.Abs((flash35?.InputPerToken ?? 0) - 0.10e-6) < 1e-12
                && (totalOnly?.InputPerToken ?? 0) > 0
                && (rollupMod?.InputPerToken ?? 0) > 0
                && noMiniMisMatch
                && AIUsage.CanonicalModelName("openrouter/stepfun/step-5") == "step-5";
        }
        finally { try { Directory.Delete(priceRoot, true); } catch { } }

        // Agent 本机细粒度提醒开关 + 可调停滞时长阈值
        events.Clear();
        store.Settings.AgentDesktopAlerts = true;
        store.Settings.AgentAlertAttention = true;
        store.Settings.AgentAlertDone = false;
        store.Settings.AgentAlertError = true;
        engine.EmitAgentDesktopAlert(new AgentSession("claude", "g1", "/tmp/p", "t", AgentState.Done, "", DateTime.Now));
        bool doneBlocked = events.Count == 0;
        engine.EmitAgentDesktopAlert(new AgentSession("claude", "g2", "/tmp/p", "t", AgentState.Error, "", DateTime.Now));
        bool errAllowed = events.Count == 1 && events[0].Kind == EventKind.Failed;
        events.Clear();
        store.Settings.AgentIslandEnabled = false;
        engine.EmitAgentDesktopAlert(new AgentSession("claude", "g2", "/tmp/p", "t", AgentState.Error, "", DateTime.Now));
        bool disabledBlocked = events.Count == 0;
        store.Settings.AgentIslandEnabled = true;
        store.Settings.AgentDesktopAlerts = false;
        store.Settings.AgentAlertDone = true;

        events.Clear();
        store.Settings.AlertStalled = true;
        store.Settings.StalledMinutes = 120;
        await Ingest(stHost, StallApps(mtimeFresh));
        await Ingest(stHost, StallApps(nowTs - 3600));
        bool stall2hSilent = events.Count == 0;
        await Ingest(stHost, StallApps(nowTs - 7300));
        bool stall2hFired = events.Count == 1 && events[0].JobID == "901";
        store.Settings.AlertStalled = false;
        store.Settings.StalledMinutes = 30;
        check(priceFixOk && doneBlocked && errAllowed && disabledBlocked && stall2hSilent && stall2hFired,
              "价格匹配（step-5 / 档位 / 总价回退 / rollups）、Agent 细粒度提醒与可调卡住阈值");

        // 副屏通知去重（USB/BLE 握手、服务器/本地 Agent/远端 Agent、失败回退、未转发事件、勿扰、静音、声音跳过）与细分 Tako 心情
        var dlStore = new ConfigStore(persist: false);
        dlStore.Settings.SoundEnabled = true;
        dlStore.Settings.IslandAlerts = true;
        dlStore.Settings.AgentDesktopAlerts = true;
        dlStore.Settings.AgentAlertAttention = true;
        dlStore.Settings.AgentAlertDone = true;
        dlStore.Settings.AgentAlertError = true;
        var moodHost = new HostConfig { Alias = "mood-box", Kind = HostKind.Slurm, Enabled = true };
        var mutedHost = new HostConfig { Alias = "muted-box", Kind = HostKind.Slurm, Enabled = true, Muted = true };
        dlStore.Settings.Hosts.Add(moodHost);
        dlStore.Settings.Hosts.Add(mutedHost);
        var dlEngine = new MonitorEngine(dlStore);
        var dlLocalEvents = new List<IslandEvent>();
        int soundCount = 0;
        dlEngine.EventEmitted += dlLocalEvents.Add;
        dlEngine.PlaySound = (_, _) => soundCount++;
        var link = new DisplayLink(dlEngine, dlStore);
        dlEngine.DisplayLink = link;
        var boardMsgs = new List<JsonObject>();
        bool allowSend = true;
        link.TestWrite = (_, obj) =>
        {
            if (!allowSend) return false;
            boardMsgs.Add(obj);
            return true;
        };
        var srvEv = new IslandEvent(EventKind.Finished, "job done", "1m", "mood-box", moodHost.Id);
        var agLocal = new AgentSession("claude", "la1", "/tmp/p", "q", AgentState.Attention, "ok?", DateTime.Now);
        var agRemote = new AgentSession("antigravity", "ra1", "/tmp/r", "r", AgentState.Done, "", DateTime.Now) { HostName = "mood-box", HostID = moodHost.Id };
        var usageWarn = new IslandEvent(EventKind.Warning, "usage", "2x", "AgentIsland") { IsAgent = true };

        // 1) 未握手：全部走本机（通知 + 弹窗 + 提示音）
        dlEngine.Emit(srvEv);
        link.TriggerAgentAlertForTest(agLocal);
        dlEngine.DispatchAgentAlert(agRemote);
        bool preHandshakeOk = boardMsgs.Count == 0 && dlLocalEvents.Count == 3 && soundCount == 3 && dlEngine.CurrentEvent != null;
        dlEngine.DismissEvent();
        dlLocalEvents.Clear();
        soundCount = 0;

        // 2) USB 握手连接：服务器 / 本地 Agent / 远端 Agent 由板端接管，跳过本机；未转发的 isAgent 警告与勿扰时段仍走本机；静音两边都跳过
        link.ReceiveForTest("{\"t\":\"hello\",\"app\":\"serverisland-display\",\"proto\":1,\"fw\":\"0.4.12\"}", DisplayLink.Transport.Usb);
        boardMsgs.Clear();
        dlEngine.Emit(srvEv);
        link.TriggerAgentAlertForTest(agLocal);
        dlEngine.DispatchAgentAlert(agRemote);
        bool usbDedupOk = dlLocalEvents.Count == 0 && soundCount == 0 && dlEngine.CurrentEvent == null
            && boardMsgs.Count(m => m["t"]?.GetValue<string>() == "event") == 3
            && boardMsgs.Any(m => m["t"]?.GetValue<string>() == "agents" && m["mood"] != null);

        boardMsgs.Clear();
        dlEngine.Emit(usageWarn);
        bool unforwardedLocalOk = boardMsgs.Count == 0 && dlLocalEvents.Count == 1 && soundCount == 1 && dlEngine.CurrentEvent != null;
        dlEngine.DismissEvent();
        dlLocalEvents.Clear();
        soundCount = 0;

        dlStore.Settings.QuietHours = true;
        dlStore.Settings.QuietStart = 0;
        dlStore.Settings.QuietEnd = 24 * 60;
        dlEngine.Emit(srvEv);
        bool quietLocalOk = boardMsgs.Count == 0 && dlLocalEvents.Count == 1 && soundCount == 0 && dlEngine.CurrentEvent == null;
        dlStore.Settings.QuietHours = false;
        dlLocalEvents.Clear();

        dlEngine.Emit(new IslandEvent(EventKind.Failed, "muted", "", "muted-box", mutedHost.Id));
        bool mutedBothSkipOk = boardMsgs.Count == 0 && dlLocalEvents.Count == 0 && soundCount == 0;

        // 3) 已知发送失败：全部回退本机
        allowSend = false;
        dlEngine.Emit(srvEv);
        link.TriggerAgentAlertForTest(agLocal);
        dlEngine.DispatchAgentAlert(agRemote);
        bool failFallbackOk = boardMsgs.Count == 0 && dlLocalEvents.Count == 3 && soundCount == 3 && dlEngine.CurrentEvent != null;
        dlEngine.DismissEvent();
        dlLocalEvents.Clear();
        soundCount = 0;
        allowSend = true;

        // 4) 蓝牙握手连接同样去重；断开后恢复本机
        link.DisconnectForTest();
        link.ReceiveForTest("{\"t\":\"hello\",\"app\":\"serverisland-display\",\"proto\":1,\"fw\":\"0.4.12\"}", DisplayLink.Transport.Ble);
        boardMsgs.Clear();
        dlEngine.Emit(srvEv);
        bool bleDedupOk = dlLocalEvents.Count == 0 && soundCount == 0 && dlEngine.CurrentEvent == null
            && boardMsgs.Count(m => m["t"]?.GetValue<string>() == "event") == 1;
        link.DisconnectForTest();
        boardMsgs.Clear();
        dlEngine.Emit(srvEv);
        bool disconnectLocalOk = boardMsgs.Count == 0 && dlLocalEvents.Count == 1 && soundCount == 1 && dlEngine.CurrentEvent != null;
        dlEngine.DismissEvent();

        // 5) Tako 细分心情：保留旧 mood，同时输出可选 petMood
        var longJob = new RemoteJob { Id = "701", Name = "long", State = JobState.Running, Source = JobSource.Slurm, Elapsed = 12000 };
        dlEngine.SetSnapshot(new HostSnapshot { Health = HostHealth.Ok, Jobs = [longJob], LastUpdate = DateTime.Now }, moodHost.Id);
        var coffeeSnap = DisplayLink.Snapshot(dlEngine, dlStore);
        var shortJob = new RemoteJob { Id = "702", Name = "short", State = JobState.Running, Source = JobSource.Slurm, Elapsed = 60 };
        dlEngine.SetSnapshot(new HostSnapshot { Health = HostHealth.Ok, Jobs = [shortJob], LastUpdate = DateTime.Now }, moodHost.Id);
        var workSnap = DisplayLink.Snapshot(dlEngine, dlStore);
        bool moodSnapOk = coffeeSnap["mood"]?.GetValue<string>() == "working"
            && coffeeSnap["petMood"]?.GetValue<string>() == "coffee"
            && workSnap["mood"]?.GetValue<string>() == "working"
            && workSnap["petMood"] == null;

        check(preHandshakeOk && usbDedupOk && unforwardedLocalOk && quietLocalOk
              && mutedBothSkipOk && failFallbackOk && bleDedupOk && disconnectLocalOk && moodSnapOk,
              "副屏通知去重（USB/BLE 握手、服务器与本地/远端 Agent、失败回退、勿扰/静音）与 Tako 细分心情");

        // 6) 复制排障上下文给 AI 与桌宠 / 工作台新增设置项向后兼容
        var diagHost = new HostConfig { Alias = "hpc-demo", DisplayName = "HPC Demo", Kind = HostKind.Slurm };
        var diagJob = new RemoteJob { Id = "88120", Name = "vasp_relax", State = JobState.Running, Source = JobSource.Slurm, Elapsed = 3660, Limit = 86400, Workdir = "/home/demo/vasp" };
        var diagDetail = new JobDetail { Stderr = new JobDetail.LogTail { Path = "/home/demo/vasp/err.log", Lines = ["ERROR: ZBRENT fatal"] } };
        var mdJob = DebugContext.Format(diagHost, diagJob, diagDetail);
        var diagEntry = new HistoryEntry { Id = "88119", Name = "oom_run", State = "OUT_OF_MEMORY", Elapsed = 1200, EndedAt = DateTime.Now, ExitCode = "0:125", Dir = "/home/demo/oom", ErrorTail = "oom_kill event" };
        var mdHist = DebugContext.Format(diagHost, diagEntry);
        check(mdJob.Contains("vasp_relax") && mdJob.Contains("`88120`") && mdJob.Contains("ZBRENT fatal")
              && mdHist.Contains("oom_run") && mdHist.Contains("0:125") && mdHist.Contains("oom_kill event"),
              "复制排障上下文给 AI：任务详情与失败历史 Markdown 格式");

        var cfgCompat = ConfigTransfer.Read("""{"hosts":[]}""");
        var cfgCustom = ConfigTransfer.Read("""{"hosts":[],"petStyle":"flat2d","petSize":"large","petEdgeDock":true,"workbenchOverviewCards":false,"workbenchW":1280,"workbenchH":860}""");
        var cfgLegacy = ConfigTransfer.Read("""{"hosts":[],"petStyle":"voxel3d"}""");
        check(cfgLegacy.PetStyle == PetStyle.Voxel3d && cfgCompat.PetStyle == PetStyle.Voxel3d && cfgCompat.PetSize == PetSize.Medium
              && !cfgCompat.PetEdgeDock && cfgCompat.WorkbenchOverviewCards
              && cfgCustom.PetStyle == PetStyle.Flat2d && cfgCustom.PetSize == PetSize.Large
              && cfgCustom.PetEdgeDock && !cfgCustom.WorkbenchOverviewCards
              && cfgCustom.WorkbenchW == 1280 && cfgCustom.WorkbenchH == 860,
              "桌宠（软糖/像素/尺寸/贴边）与工作台偏好设置向后兼容且与 Mac 版互通");
    }
}
