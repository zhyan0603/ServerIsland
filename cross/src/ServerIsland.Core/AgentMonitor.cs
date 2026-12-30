using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using static ServerIsland.Core.Lang;

namespace ServerIsland.Core;

/// AI 编程工具（Claude Code、Codex、OpenCode、Antigravity）的会话状态，给副屏的 Agents 页面和提醒用（和 Mac 版 AgentMonitor.swift 对应）。
/// - Claude Code / OpenCode / Antigravity：装了钩子 / 插件后，每个事件会运行 `ServerIsland --agent-event <工具>`，
///   往 `agent-events.jsonl` 追加一行（`AgentEvents.Record`）；App 读这个文件。
/// - Codex：它的 notify 只能设一个程序（常被别的工具占用），所以不装东西，直接读 ~/.codex/sessions 里最近的会话记录。
/// 只读这些工具的记录，不改它们的行为；钩子不干预运行，也不替用户批准或拒绝权限请求。
public static class AgentEvents
{
    public static string FilePath => Path.Combine(AppPaths.ConfigDirectory, "agent-events.jsonl");

    /// 命令行入口：钩子把事件 JSON 从标准输入（OpenCode 插件放在参数里）传进来。整理成一行写进事件文件。
    /// 不往标准输出打印任何东西（对 Claude 的 PermissionRequest 来说，有输出就可能被当成决定）。
    public static void Record(string tool, string? argument, string? hook = null, string? path = null)
    {
        string raw;
        try { raw = argument ?? Console.In.ReadToEnd(); } catch { return; }
        JsonObject? obj;
        try { obj = JsonNode.Parse(raw) as JsonObject; } catch { return; }
        if (obj == null) return;
        if (tool == "antigravity")
        {
            if (Str(obj, "conversationId") is not { Length: > 0 } sid) return;
            string ev;
            string? toolName = null;
            if (hook == "PreInvocation") ev = hook;
            else if (hook == "PreToolUse")
            {
                if (obj["toolCall"] is not JsonObject toolCall || Str(toolCall, "name") != "ask_question") return;
                ev = "PreToolUse";
                toolName = "AskUserQuestion";
            }
            else if (hook == "Stop")
            {
                if (obj["fullyIdle"] is not JsonValue idle || !idle.TryGetValue<bool>(out var finished) || !finished) return;
                ev = Str(obj, "terminationReason") switch
                {
                    "NO_TOOL_CALL" or "INJECTED_RESPONSE" or "TERMINAL_STEP_TYPE" or "model_stop" => "Stop",
                    "ERROR" or "MAX_INVOCATIONS" or "MAX_FORCED_INVOCATIONS" or "MAX_TOKEN_BUDGET_EXCEEDED"
                        or "error" or "max_steps_exceeded" => "StopFailure",
                    _ => "Stopped",
                };
            }
            else return;
            var workspace = Str(obj, "cwd") is { Length: > 0 } cwd ? cwd
                : obj["workspacePaths"] is JsonArray { Count: > 0 } paths && paths[0] is JsonValue entry
                && entry.TryGetValue<string>(out var dir) ? dir : "";
            var mapped = new JsonObject { ["session_id"] = sid, ["cwd"] = workspace, ["hook_event_name"] = ev };
            if (Str(obj, "lastUserInput") is { Length: > 0 } prompt) mapped["prompt"] = prompt;
            if (toolName != null) mapped["tool_name"] = toolName;
            obj = mapped;
        }
        if (tool is "dsh" or "kimi" or "workbuddy")
        {
            // 这些工具共用 Claude 风格的 stdin 字段。没有会话 ID 时不能安全匹配开始和结束。
            var ev = Str(obj, "hook_event_name");
            if (Str(obj, "session_id") is not { Length: > 0 } sid ||
                ev is not ("UserPromptSubmit" or "Stop" or "StopFailure" or "Interrupt")) return;
            obj = new JsonObject
            {
                ["session_id"] = sid, ["cwd"] = Str(obj, "cwd") ?? "",
                ["hook_event_name"] = ev == "Interrupt" ? "Stopped" : ev,
            };
        }
        var line = new JsonObject
        {
            ["tool"] = tool,
            ["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            ["session"] = Str(obj, "session_id") ?? Str(obj, "sessionID") ?? Str(obj, "session") ?? "",
            ["cwd"] = Str(obj, "cwd") ?? Str(obj, "directory") ?? "",
            ["event"] = Str(obj, "hook_event_name") ?? Str(obj, "type") ?? "",
        };
        if (Str(obj, "notification_type") is { } kind) line["kind"] = kind;
        if (Str(obj, "message") is { } m) line["message"] = Prefix(m, 120);
        if (Str(obj, "tool_name") is { } tn) line["toolName"] = tn;
        if (Str(obj, "status") is { } status) line["status"] = status;
        else if (obj["status"] is JsonObject so && Str(so, "type") is { } st) line["status"] = st;
        var input = obj["tool_input"] as JsonObject ?? obj;
        // 任务清单（TodoWrite、update_plan 等）：只记下操作，不记别的参数。
        if (Str(line, "event") == "PostToolUse" && Str(obj, "tool_name") is { } planTool && AgentPlan.Op(planTool, input) is { } op) line["plan"] = op;
        if (input["questions"] is JsonArray qs && qs.Count > 0 && qs[0] is JsonObject q && (Str(q, "question") ?? Str(q, "header")) is { } question)
            line["message"] = Prefix(question, 120);
        // 只留提问的开头当会话标题（本机文件，不外传）。
        if (Str(obj, "prompt") is { } p)
            line["prompt"] = Prefix(p.Split('\n', '\r').FirstOrDefault() ?? "", 60);
        try
        {
            path ??= FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // 追加写：多个钩子同时写也不会交错（单次写入很小）。
            using var f = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            var bytes = Encoding.UTF8.GetBytes(line.ToJsonString() + "\n");
            f.Write(bytes);
        }
        catch { }
    }

    internal static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    internal static string Prefix(string s, int n) => s.Length > n ? s[..n] : s;
}

/// 一个会话的状态。
public sealed record AgentSession(string Tool, string Id, string Cwd, string Title, AgentState State, string Message, DateTime ChangedAt)
{
    public string HostName { get; init; } = "";
    public Guid? HostID { get; init; }
    public string Model { get; init; } = "";
    public long Tokens { get; init; }
    public AgentPlan Plan { get; init; } = AgentPlan.Empty;
    public DateTime PlanAt { get; init; } = DateTime.MinValue;
    public string SessionKey => (HostName.Length == 0 ? "" : HostName + "|") + Tool + "|" + Id;
}

/// 存储的值和 Mac 版一致（working / attention / done / error）。
public enum AgentState { Working, Attention, Done, Error }

public sealed class AgentMonitor
{
    readonly string _eventsPath;
    readonly string _codexRoot;
    bool _loaded;
    readonly Dictionary<string, DateTime> _activity = [];
    readonly HashSet<string> _codexFiles = [];
    DateTime _lastDiscovery = DateTime.MinValue;
    public AgentMonitor(string? eventsPath = null, string? codexRoot = null)
    {
        _eventsPath = eventsPath ?? AgentEvents.FilePath;
        _codexRoot = codexRoot ?? Path.Combine(AppPaths.Home, ".codex", "sessions");
    }
    readonly Dictionary<string, AgentSession> _sessions = [];
    public IReadOnlyDictionary<string, AgentSession> Sessions => _sessions;
    /// 状态变化（需要你确认 / 回答完了）时回调，用来发提醒。
    public Action<AgentSession>? OnAlert;
    public Action? OnChange;

    long _offset;
    readonly record struct FileStat(long Size, long MtimeTicks, long CreationTicks);
    FileStat? _eventsStat;
    readonly Dictionary<string, FileStat> _codexStats = [];
    readonly Dictionary<string, long> _codexOffsets = [];
    readonly Dictionary<string, bool> _codexUserSessions = [];
    readonly Dictionary<string, string> _codexDirectories = [];
    readonly Dictionary<string, string> _codexModels = [];
    readonly Dictionary<string, long> _codexTokens = [];
    readonly Dictionary<string, string> _codexTurns = [];
    sealed record Question(HashSet<int> Unanswered, bool Asynchronous, string Message, List<string> Questions);
    readonly Dictionary<string, Dictionary<string, Question>> _codexQuestions = [];

    static FileStat? StatFile(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            return new FileStat(fi.Length, fi.LastWriteTimeUtc.Ticks, fi.CreationTimeUtc.Ticks);
        }
        catch { return null; }
    }

    /// 识别文件是否被轮转/替换；Linux 上缺少 birthtime 时避免把正常追加误判为替换。
    static bool FileReplaced(FileStat prev, FileStat cur) =>
        cur.CreationTicks != prev.CreationTicks
        && (!OperatingSystem.IsLinux() || cur.CreationTicks != cur.MtimeTicks || prev.CreationTicks != prev.MtimeTicks);

    static bool IsXmlTagBlock(string text)
    {
        var s = text.Trim();
        return s.Length > 1 && s[0] == '<' && (char.IsLetter(s[1]) || s[1] is '/' or '!');
    }

    /// 会话多久没动静就不再显示（已完成的）/ 不再认为在跑（工作中的，可能被强制退出了）。
    public static readonly TimeSpan DoneTTL = TimeSpan.FromHours(2);
    public static readonly TimeSpan StaleWorking = TimeSpan.FromMinutes(30);

    /// 启动时只看最近的事件，不把以前的提醒再发一遍。
    public void LoadInitial()
    {
        var path = _eventsPath;
        try
        {
            // 文件太大就截掉前面的部分（只是缓冲，不需要保留历史）。
            if (!_loaded && File.Exists(path) && new FileInfo(path).Length > 2_000_000)
            {
                var data = File.ReadAllBytes(path);
                File.WriteAllBytes(path, data[^200_000..]);
            }
        }
        catch { }
        _loaded = true;
        ReadEvents(false);
        ScanCodex(false);
        Prune();
    }

    public void Poll()
    {
        var onChange = OnChange;
        var before = onChange != null ? Snapshot() : null;
        ReadEvents(true);
        ScanCodex(true);
        Prune();
        if (onChange != null && !Snapshot().SequenceEqual(before!)) onChange();
    }

    List<AgentSession> Snapshot() => _sessions.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => kv.Value).ToList();

    /// 发给副屏的列表：需要你的排最前，然后是在跑的，再后是刚完成的。
    public List<AgentSession> List
    {
        get
        {
            static int Order(AgentState s) => s switch { AgentState.Attention => 0, AgentState.Working => 1, AgentState.Error => 2, _ => 3 };
            return _sessions.Values.OrderBy(s => Order(s.State)).ThenByDescending(s => s.ChangedAt).ToList();
        }
    }

    void ReadEvents(bool alert)
    {
        if (StatFile(_eventsPath) is not { } st) return;
        if (_eventsStat is { } prev)
        {
            if (FileReplaced(prev, st) || st.Size < _offset) _offset = 0;
            else if (st.Size == _offset && st.MtimeTicks == prev.MtimeTicks) return;
        }
        byte[] data;
        try
        {
            using var f = new FileStream(_eventsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (f.Length < _offset) _offset = 0;
            f.Seek(_offset, SeekOrigin.Begin);
            using var ms = new MemoryStream();
            f.CopyTo(ms);
            data = ms.ToArray();
        }
        catch { return; }
        _eventsStat = StatFile(_eventsPath) ?? st;
        // 只处理完整的行，剩下半行下次再读。
        var last = Array.LastIndexOf(data, (byte)'\n');
        if (last < 0) return;
        _offset += last + 1;
        foreach (var line in Encoding.UTF8.GetString(data, 0, last).Split('\n'))
        {
            if (line.Length == 0) continue;
            try { if (JsonNode.Parse(line) is JsonObject o) Apply(o, alert); } catch { }
        }
    }

    public void Apply(JsonObject o, bool alert)
    {
        var tool = AgentEvents.Str(o, "tool") ?? "?";
        var sid = AgentEvents.Str(o, "session") ?? "";
        var key = tool + "|" + sid;
        var at = o["at"] is JsonValue av && av.TryGetValue<double>(out var secs)
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(secs * 1000)).LocalDateTime : DateTime.Now;
        var ev = AgentEvents.Str(o, "event") ?? "";
        var known = _sessions.TryGetValue(key, out var existing);
        // 第一次见到的会话先当作空闲：只有看到它开始干活，之后的"完成"才提醒。
        var s = existing ?? new AgentSession(tool, sid, "", "", AgentState.Done, "", at);
        // 钩子是异步跑的，写进文件的顺序可能和发生顺序不同：比上一次状态变化还早的事件（比如晚到的
        // permission_prompt 通知，而工具其实已经批准并跑完了）不能再把状态改回去。
        if (o["plan"] is JsonObject planOp && at >= s.PlanAt) s = s with { Plan = s.Plan.Apply(planOp), PlanAt = at };
        if (known && at < s.ChangedAt && ev != "SessionEnd" && ev != "session.deleted")
        {
            _sessions[key] = s;
            return;
        }
        if (AgentEvents.Str(o, "cwd") is { Length: > 0 } c) s = s with { Cwd = c };
        if (AgentEvents.Str(o, "prompt") is { Length: > 0 } p) s = s with { Title = p };
        var old = s.State;
        var toolName = AgentEvents.Str(o, "toolName");
        var message = AgentEvents.Str(o, "message");
        switch (tool, ev)
        {
            case ("claude", "SessionEnd") or ("opencode", "session.deleted"):
                _sessions.Remove(key);
                return;
            case ("claude", "UserPromptSubmit" or "PostToolUse" or "PostToolUseFailure" or "SessionStart" or "ElicitationResult")
                or ("dsh" or "kimi" or "workbuddy", "UserPromptSubmit")
                or ("antigravity", "PreInvocation")
                or ("opencode", "session.execution.started" or "question.replied" or "question.rejected" or "permission.replied" or "form.replied" or "form.cancelled"):
                s = s with { State = ev == "SessionStart" ? AgentState.Done : AgentState.Working, Message = "" };
                break;
            case ("opencode", "session.status"):
                var status = AgentEvents.Str(o, "status") ?? "";
                if (status == "idle") s = s with { State = AgentState.Done, Message = "" };
                else if (status is "busy" or "retry") s = s with { State = AgentState.Working, Message = "" };
                else return;
                break;
            case ("claude" or "antigravity", "PreToolUse"):
                if (toolName is not ("AskUserQuestion" or "ExitPlanMode")) return;
                s = s with { State = AgentState.Attention, Message = message ?? L("有问题等你回答", "Waiting for your answer") };
                break;
            case ("claude", "Elicitation") or ("opencode", "question.asked" or "form.created"):
                s = s with { State = AgentState.Attention, Message = message ?? L("有问题等你回答", "Waiting for your answer") };
                break;
            case ("claude", "PermissionRequest") or ("opencode", "permission.asked"):
                s = s with { State = AgentState.Attention, Message = toolName != null ? L($"要用 {toolName}，等你确认", $"Wants to use {toolName}") : L("等你确认", "Needs your OK") };
                break;
            case ("claude", "Notification"):
                var kind = AgentEvents.Str(o, "kind") ?? "";
                if (kind is "permission_prompt" or "elicitation_dialog" or "elicitation_url_dialog" or "agent_needs_input")
                    s = s with { State = AgentState.Attention, Message = message ?? L("等你确认", "Needs your OK") };
                else if (kind is "elicitation_complete" or "elicitation_response")
                    s = s with { State = AgentState.Working, Message = "" };
                else if (kind == "idle_prompt")
                    s = s with { State = AgentState.Done, Message = "" };
                break;
            case ("claude", "Stop") or ("opencode", "session.idle" or "session.execution.succeeded" or "session.execution.interrupted")
                or ("antigravity", "Stop" or "Stopped")
                or ("dsh" or "kimi" or "workbuddy", "Stop") or ("kimi" or "workbuddy", "Stopped"):
                s = s with { State = AgentState.Done, Message = "" };
                break;
            case ("claude", "StopFailure") or ("opencode", "session.error" or "session.execution.failed") or ("antigravity", "StopFailure")
                or ("kimi" or "workbuddy", "StopFailure"):
                s = s with { State = AgentState.Error, Message = L("出错了", "Error") };
                break;
            default:
                return;
        }
        if (s.State != old || !known) s = s with { ChangedAt = at };
        _sessions[key] = s;
        _activity[key] = _activity.GetValueOrDefault(key) > at ? _activity[key] : at;
        // 提醒：变成"需要你确认"，或者从"工作中"变成"完成 / 出错"（手动中断不报完成）。
        if (alert && ev is not ("Stopped" or "session.execution.interrupted") && s.State != old
            && (s.State == AgentState.Attention || (old == AgentState.Working && s.State is AgentState.Done or AgentState.Error)))
            OnAlert?.Invoke(s);
    }

    /// 只接收用户会话；子 agent 和内部辅助任务的完成不代表用户这一轮结束。
    public static bool IsCodexUserSession(JsonObject metadata)
    {
        if (AgentEvents.Str(metadata, "parent_thread_id") is { Length: > 0 }) return false;
        if (AgentEvents.Str(metadata, "source") is not { Length: > 0 } source) return false;
        return source != "subagent";
    }

    /// Codex：读最近 6 小时有改动的用户会话，按 turn_id 匹配开始和结束。
    void ScanCodex(bool alert)
    {
        var now = DateTime.Now;
        var didDiscovery = now - _lastDiscovery >= TimeSpan.FromMinutes(10);
        if (didDiscovery) _lastDiscovery = now;
        var root = _codexRoot;
        if (Directory.Exists(root))
        {
            var cutoffUtcTicks = now.ToUniversalTime().AddHours(-6).Ticks;
            // 旧会话可能仍在使用：每 10 分钟发现一次，其余轮询只检查已知文件和最近三天。
            if (didDiscovery)
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories))
                        if (File.GetLastWriteTimeUtc(f).Ticks > cutoffUtcTicks) _codexFiles.Add(f);
                }
                catch { }
            }
            for (var back = 0; back <= 2; back++)
            {
                var dir = Path.Combine(root, now.AddDays(-back).ToString("yyyy/MM/dd", CultureInfo.InvariantCulture).Replace('/', Path.DirectorySeparatorChar));
                IEnumerable<string> files;
                try { files = Directory.Exists(dir) ? Directory.EnumerateFiles(dir, "*.jsonl").ToList() : []; } catch { continue; }
                _codexFiles.UnionWith(files);
            }
            foreach (var f in _codexFiles.ToArray())
            {
                if (StatFile(f) is not { } st || st.MtimeTicks <= cutoffUtcTicks) { _codexFiles.Remove(f); continue; }
                ReadCodex(f, alert, st);
            }
        }
        if (didDiscovery) CleanupStaleState(now);
    }

    /// 仅清理已从磁盘消失的 Codex 文件缓存与 24 小时无活动的非在跑会话辅助键，避免续跑丢模型或重复提醒。
    void CleanupStaleState(DateTime now)
    {
        var trackedPaths = new HashSet<string>(_codexOffsets.Keys, StringComparer.Ordinal);
        trackedPaths.UnionWith(_codexUserSessions.Keys);
        trackedPaths.UnionWith(_codexDirectories.Keys);
        trackedPaths.UnionWith(_codexModels.Keys);
        trackedPaths.UnionWith(_codexTokens.Keys);
        trackedPaths.UnionWith(_codexStats.Keys);
        foreach (var path in trackedPaths)
        {
            if (File.Exists(path)) continue;
            _codexOffsets.Remove(path);
            _codexUserSessions.Remove(path);
            _codexDirectories.Remove(path);
            _codexModels.Remove(path);
            _codexTokens.Remove(path);
            _codexStats.Remove(path);
        }
        var staleCutoff = now.AddHours(-24);
        foreach (var (key, at) in _activity.ToList())
        {
            if (_sessions.ContainsKey(key) || at >= staleCutoff) continue;
            _activity.Remove(key);
            _codexTurns.Remove(key);
            _codexQuestions.Remove(key);
        }
        foreach (var key in _codexTurns.Keys.ToList())
            if (!_sessions.ContainsKey(key) && _activity.GetValueOrDefault(key, DateTime.MinValue) < staleCutoff)
                _codexTurns.Remove(key);
        foreach (var key in _codexQuestions.Keys.ToList())
            if (!_sessions.ContainsKey(key) && _activity.GetValueOrDefault(key, DateTime.MinValue) < staleCutoff)
                _codexQuestions.Remove(key);
    }

    static readonly string[] CodexMarkers = ["\"session_meta\"", "\"turn_context\"", "\"token_count\"", "\"task_started\"", "\"task_complete\"", "\"turn_aborted\"", "\"user_message\"",
                                             "\"function_call\"", "\"function_call_output\""];

    public void ReadCodex(string path, bool alert) => ReadCodex(path, alert, null);

    void ReadCodex(string path, bool alert, FileStat? preStat)
    {
        if ((preStat ?? StatFile(path)) is not { } st) return;
        if (_codexStats.TryGetValue(path, out var prev) && _codexUserSessions.TryGetValue(path, out var isUser))
        {
            if (FileReplaced(prev, st))
            {
                _codexOffsets.Remove(path);
                _codexUserSessions.Remove(path);
                _codexDirectories.Remove(path);
                _codexModels.Remove(path);
                _codexTokens.Remove(path);
            }
            else if (!isUser)
            {
                if (st.Size >= prev.Size)
                {
                    if (st.Size != prev.Size || st.MtimeTicks != prev.MtimeTicks) _codexStats[path] = st;
                    return;
                }
                _codexUserSessions.Remove(path);
                _codexOffsets.Remove(path);
            }
            else if (_codexOffsets.TryGetValue(path, out var cachedOff))
            {
                if (st.Size < cachedOff) _codexOffsets[path] = 0;
                else if (st.Size == cachedOff && st.MtimeTicks == prev.MtimeTicks) return;
            }
        }
        FileStream h;
        try { h = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); } catch { return; }
        using var _ = h;
        // 元数据在文件头；增量读取从尾部开始时也必须先检查，不能漏掉子任务标记。
        if (!_codexUserSessions.ContainsKey(path))
        {
            var header = new byte[Math.Min(256_000, h.Length)];
            var n = h.Read(header, 0, header.Length);
            var nl = Array.IndexOf(header, (byte)'\n', 0, n);
            if (nl < 0) return;
            JsonObject? meta;
            try { meta = JsonNode.Parse(Encoding.UTF8.GetString(header, 0, nl)) as JsonObject; } catch { return; }
            if (meta == null || AgentEvents.Str(meta, "type") != "session_meta" || meta["payload"] is not JsonObject metadata) return;
            _codexUserSessions[path] = IsCodexUserSession(metadata);
            if (AgentEvents.Str(metadata, "cwd") is { } cwd) _codexDirectories[path] = cwd;
        }
        if (_codexUserSessions[path] != true)
        {
            _codexStats[path] = st;
            return;
        }
        var end = h.Length;
        var start = _codexOffsets.TryGetValue(path, out var o0) ? o0 : (end > 400_000 ? end - 400_000 : 0);
        if (end < start) start = 0;
        h.Seek(start, SeekOrigin.Begin);
        var data = new byte[end - start];
        var read = 0;
        while (read < data.Length) { var r = h.Read(data, read, data.Length - read); if (r <= 0) break; read += r; }
        _codexStats[path] = StatFile(path) ?? st;
        var last = Array.LastIndexOf(data, (byte)'\n', Math.Max(0, read - 1));
        if (read == 0 || last < 0) return;
        _codexOffsets[path] = start + last + 1;
        var key = "codex|" + Path.GetFileNameWithoutExtension(path);
        var lineStart = 0;
        for (var i = 0; i <= last; i++)
        {
            if (data[i] != (byte)'\n') continue;
            var len = i - lineStart;
            var from = lineStart;
            lineStart = i + 1;
            // 先粗筛，避免每行都解析大段 JSON。
            if (len <= 0 || len >= 200_000) continue;
            var text = Encoding.UTF8.GetString(data, from, len);
            if (!CodexMarkers.Any(text.Contains) && !(text.Contains("\"message\"") && text.Contains("\"user\""))) continue;
            JsonObject? o;
            try { o = JsonNode.Parse(text) as JsonObject; } catch { continue; }
            if (o == null) continue;
            ApplyCodex(key, path, o, alert);
        }
    }

    void ApplyCodex(string key, string path, JsonObject o, bool alert)
    {
        var payload = o["payload"] as JsonObject ?? [];
        var at = AgentEvents.Str(o, "timestamp") is { } ts && DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? d.LocalDateTime : DateTime.Now;
        var known = _sessions.TryGetValue(key, out var existing);
        var s = existing ?? new AgentSession("codex", key, _codexDirectories.GetValueOrDefault(path, ""), "", AgentState.Done, "", at)
        {
            Model = _codexModels.GetValueOrDefault(path, ""),
            Tokens = _codexTokens.GetValueOrDefault(path, 0),
        };
        var old = existing?.State ?? (_codexTurns.ContainsKey(key) ? AgentState.Working : s.State);
        var newQuestion = false;
        var questions = _codexQuestions.TryGetValue(key, out var qd) ? qd : null;
        bool NoQuestions() => !_codexQuestions.TryGetValue(key, out var q) || q.Count == 0;
        var type = AgentEvents.Str(o, "type");
        var ptype = AgentEvents.Str(payload, "type");
        switch (type, ptype)
        {
            case ("session_meta", _):
                s = s with { Cwd = AgentEvents.Str(payload, "cwd") ?? s.Cwd };
                break;
            case ("turn_context", _):
                if (AgentEvents.Str(payload, "model") is { Length: > 0 } mod)
                {
                    _codexModels[path] = mod;
                    s = s with { Model = mod };
                }
                break;
            case ("event_msg", "token_count"):
                if (payload["info"] is JsonObject info && info["total_token_usage"] is JsonObject tot)
                {
                    long tok = (tot["total_tokens"]?.GetValue<long?>()) ?? ((tot["input_tokens"]?.GetValue<long?>() ?? 0) + (tot["output_tokens"]?.GetValue<long?>() ?? 0));
                    if (tok > s.Tokens) { _codexTokens[path] = tok; s = s with { Tokens = tok }; }
                }
                break;
            case ("event_msg", "user_message"):
                if (AgentEvents.Str(payload, "message") is { } m)
                {
                    var trimmed = m.Trim();
                    if (trimmed.Length > 0 && !IsXmlTagBlock(trimmed))
                    {
                        _codexQuestions.Remove(key);
                        s = s with
                        {
                            State = _codexTurns.ContainsKey(key) ? AgentState.Working : AgentState.Done,
                            Message = "",
                            Title = FirstLine(trimmed),
                        };
                    }
                }
                break;
            case ("event_msg", "task_started"):
                if (AgentEvents.Str(payload, "turn_id") is not { } turn) return;
                _codexTurns[key] = turn;
                s = s with { State = NoQuestions() ? AgentState.Working : AgentState.Attention };
                break;
            case ("event_msg", "task_complete"):
                if (AgentEvents.Str(payload, "turn_id") is not { } done || done != _codexTurns.GetValueOrDefault(key)) return;
                _codexTurns.Remove(key);
                if (questions != null)
                {
                    foreach (var qk in questions.Where(kv => !kv.Value.Asynchronous).Select(kv => kv.Key).ToList()) questions.Remove(qk);
                    if (questions.Count == 0) _codexQuestions.Remove(key);
                }
                s = s with
                {
                    State = NoQuestions() ? AgentState.Done : AgentState.Attention,
                    Message = NoQuestions() ? "" : (_codexQuestions.TryGetValue(key, out var rem) ? rem.Values.First().Message : ""),
                };
                break;
            case ("event_msg", "turn_aborted"):
                if (AgentEvents.Str(payload, "turn_id") is not { } aborted || aborted != _codexTurns.GetValueOrDefault(key)) return;
                _codexTurns.Remove(key);
                _codexQuestions.Remove(key);
                s = s with { State = AgentState.Done };
                break;
            case ("response_item", "function_call") when (AgentEvents.Str(payload, "name") ?? "").EndsWith("update_plan"):
            {
                JsonObject? args;
                try { args = JsonNode.Parse(AgentEvents.Str(payload, "arguments") ?? "") as JsonObject; } catch { return; }
                if (args == null || AgentPlan.Op("update_plan", args) is not { } op) return;
                s = s with { Plan = s.Plan.Apply(op) };
                break;
            }
            case ("response_item", "function_call"):
            {
                var name = (AgentEvents.Str(payload, "name") ?? "").Split('.').Last();
                if (name is not ("request_user_input" or "request_user_input_async")) return;
                if (AgentEvents.Str(payload, "call_id") is not { } call || AgentEvents.Str(payload, "arguments") is not { } arguments) return;
                JsonArray? qs;
                try { qs = (JsonNode.Parse(arguments) as JsonObject)?["questions"] as JsonArray; } catch { return; }
                if (qs == null || qs.Count == 0) return;
                var first = qs[0] as JsonObject;
                var message = AgentEvents.Prefix((first != null ? AgentEvents.Str(first, "title") ?? AgentEvents.Str(first, "question") : null)
                                                 ?? L("有问题等你回答", "Waiting for your answer"), 120);
                var qTexts = qs.Select(item => item is JsonObject qo ? (AgentEvents.Str(qo, "title") ?? AgentEvents.Str(qo, "question") ?? "").Trim() : "").ToList();
                if (!_codexQuestions.TryGetValue(key, out var map)) _codexQuestions[key] = map = [];
                newQuestion = !map.ContainsKey(call);
                map[call] = new Question([.. Enumerable.Range(0, qs.Count)], name.EndsWith("_async"), message, qTexts);
                s = s with { State = AgentState.Attention, Message = message };
                break;
            }
            case ("response_item", "function_call_output"):
            {
                if (AgentEvents.Str(payload, "call_id") is not { } call || questions == null || !questions.TryGetValue(call, out var q) || q.Asynchronous) return;
                questions.Remove(call);
                s = s with
                {
                    State = NoQuestions() ? (_codexTurns.ContainsKey(key) ? AgentState.Working : AgentState.Done) : AgentState.Attention,
                    Message = _codexQuestions.TryGetValue(key, out var rem2) && rem2.Count > 0 ? rem2.Values.First().Message : "",
                };
                break;
            }
            case ("response_item", "message") when AgentEvents.Str(payload, "role") == "user":
            {
                var parts = (payload["content"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(c => AgentEvents.Str(c, "text")).Where(t => t != null).Cast<string>().ToList();
                var body = string.Join("\n", parts);
                const string open = "<send_user_message_question_reply>", close = "</send_user_message_question_reply>";
                var b = body.IndexOf(open, StringComparison.Ordinal);
                var e = body.IndexOf(close, StringComparison.Ordinal);
                if (b >= 0 && e >= b + open.Length)
                {
                    try
                    {
                        if (JsonNode.Parse(body[(b + open.Length)..e].Trim()) is JsonArray replies)
                        {
                            bool matchedAny = false;
                            foreach (var reply in replies.OfType<JsonObject>())
                            {
                                if (AgentEvents.Str(reply, "questionItemId") is { } raw && JsonNode.Parse(raw) is JsonArray id && id.Count >= 3
                                    && id[1] is JsonValue cv && cv.TryGetValue<string>(out var call)
                                    && id[2] is JsonValue iv && iv.TryGetValue<int>(out var index))
                                {
                                    matchedAny = true;
                                    if (questions != null && questions.TryGetValue(call, out var q))
                                    {
                                        q.Unanswered.Remove(index);
                                        if (q.Unanswered.Count == 0) questions.Remove(call);
                                    }
                                }
                                else if (AgentEvents.Str(reply, "call_id") is { } callId)
                                {
                                    matchedAny = true;
                                    if (questions != null && questions.TryGetValue(callId, out var q))
                                    {
                                        if (reply["index"] is JsonValue idxV && idxV.TryGetValue<int>(out var idx)) q.Unanswered.Remove(idx);
                                        else q.Unanswered.Clear();
                                        if (q.Unanswered.Count == 0) questions.Remove(callId);
                                    }
                                }
                            }
                            if (!matchedAny && replies.Count > 0 && questions != null)
                            {
                                var qSet = replies.OfType<JsonObject>()
                                    .Select(r => (AgentEvents.Str(r, "question") ?? "").Trim())
                                    .Where(t => t.Length > 0).ToHashSet();
                                if (qSet.Count > 0)
                                {
                                    foreach (var (cid, q) in questions.ToList())
                                    {
                                        foreach (var idx in q.Unanswered.ToList())
                                            if (idx < q.Questions.Count && qSet.Contains(q.Questions[idx])) q.Unanswered.Remove(idx);
                                        if (q.Unanswered.Count == 0) questions.Remove(cid);
                                    }
                                }
                            }
                        }
                    }
                    catch { }
                }
                else
                {
                    var userParts = parts.Select(p => p.Trim()).Where(p => p.Length > 0 && !IsXmlTagBlock(p)).ToList();
                    if (userParts.Count > 0)
                    {
                        _codexQuestions.Remove(key);
                        s = s with { Title = FirstLine(string.Join("\n", userParts)) };
                    }
                }
                s = s with
                {
                    State = NoQuestions() ? (_codexTurns.ContainsKey(key) ? AgentState.Working : AgentState.Done) : AgentState.Attention,
                    Message = _codexQuestions.TryGetValue(key, out var left) && left.Count > 0 ? left.Values.First().Message : "",
                };
                break;
            }
            default:
                return;
        }
        if (s.State != old || !known || newQuestion) s = s with { ChangedAt = at };
        _sessions[key] = s;
        _activity[key] = _activity.GetValueOrDefault(key) > at ? _activity[key] : at;
        if (alert && newQuestion && Math.Abs((DateTime.Now - at).TotalSeconds) < 30) OnAlert?.Invoke(s);
        // 中断不报“回答完了”，也不补报几小时前的历史完成事件。
        if (alert && ptype == "task_complete" && s.State == AgentState.Done && old == AgentState.Working && (DateTime.Now - at).TotalSeconds < 30)
            OnAlert?.Invoke(s);
    }

    static string FirstLine(string m) => AgentEvents.Prefix(m.Split('\n', '\r').FirstOrDefault(x => x.Length > 0) ?? "", 60);

    void Prune()
    {
        var now = DateTime.Now;
        foreach (var (k, s) in _sessions.ToList())
        {
            var ttl = s.State == AgentState.Working ? StaleWorking : DoneTTL;
            var since = s.State == AgentState.Working ? _activity.GetValueOrDefault(k, s.ChangedAt) : s.ChangedAt;
            if (s.State == AgentState.Working && _codexTurns.ContainsKey(k)) ttl = TimeSpan.FromHours(6);
            if (now - since >= ttl) _sessions.Remove(k);
        }
    }
}

/// 一键安装 / 卸载钩子。只追加、只删除我们自己的那几条（命令里带 `--agent-event`），不动用户原有的配置；
/// 改之前先备份。
public static class AgentHooks
{
    public static string ClaudeSettings => Path.Combine(AppPaths.Home, ".claude", "settings.json");
    public static string OpenCodePlugin => Path.Combine(AppPaths.Home, ".config", "opencode", "plugins", "serverisland.js");
    public static readonly string[] ClaudeEvents = ["SessionStart", "UserPromptSubmit", "PermissionRequest", "Notification", "PreToolUse", "PostToolUse",
                                                    "PostToolUseFailure", "Elicitation", "ElicitationResult", "Stop", "StopFailure", "SessionEnd"];

    /// 钩子里调用的程序：正在运行的 ServerIsland 本身。
    public static string Executable => Environment.ProcessPath ?? "ServerIsland";

    public static bool ClaudeAvailable => Directory.Exists(Path.Combine(AppPaths.Home, ".claude"));
    public static bool OpenCodeAvailable => Directory.Exists(Path.Combine(AppPaths.Home, ".config", "opencode"));
    public static bool CodexAvailable => Directory.Exists(Path.Combine(AppPaths.Home, ".codex", "sessions"));

    static bool IsOurs(JsonNode? group) =>
        group is JsonObject g && g["hooks"] is JsonArray hooks &&
        hooks.OfType<JsonObject>().Any(h => AgentEvents.Str(h, "command")?.Contains("--agent-event claude") == true);

    static JsonObject? ReadHooks(string path)
    {
        try { return (JsonNode.Parse(File.ReadAllText(path)) as JsonObject)?["hooks"] as JsonObject; } catch { return null; }
    }

    public static bool ClaudeInstalled(string? path = null) =>
        ReadHooks(path ?? ClaudeSettings) is { } hooks && ClaudeEvents.All(ev => hooks[ev] is JsonArray a && a.Any(IsOurs));

    /// 钩子调用的就是现在这个程序（挪动或更新了程序位置后要"更新"一下）。
    public static bool ClaudePointsHere(string? path = null) =>
        ReadHooks(path ?? ClaudeSettings) is { } hooks && ClaudeEvents.All(ev => hooks[ev] is JsonArray a &&
            a.OfType<JsonObject>().Where(IsOurs).SelectMany(g => (g["hooks"] as JsonArray ?? []).OfType<JsonObject>())
             .Any(h => AgentEvents.Str(h, "command") == HookCommand(Executable)));

    public static bool ClaudePresent(string? path = null) =>
        ReadHooks(path ?? ClaudeSettings) is { } hooks && hooks.Any(kv => kv.Value is JsonArray a && a.Any(IsOurs));

    /// 钩子命令：Windows 上用双引号（Claude Code 在 Windows 上可能经 cmd 或 Git Bash 运行，双引号两边都认），其它系统和 Mac 版一样用单引号。
    public static string HookCommand(string exe) =>
        (OperatingSystem.IsWindows() ? $"\"{exe}\"" : $"'{exe}'") + " --agent-event claude";

    /// 安装或卸载 Claude Code 的钩子。返回 null 表示成功，否则是错误说明。
    public static string? SetClaude(bool installed, string? path = null, string? executable = null)
    {
        path ??= ClaudeSettings;
        var obj = new JsonObject();
        if (File.Exists(path))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) throw new JsonException();
                obj = o;
            }
            catch { return L("settings.json 不是合法的 JSON，没有修改", "settings.json isn't valid JSON; left unchanged"); }
            try { File.Copy(path, Path.Combine(Path.GetDirectoryName(path)!, "settings.json.serverisland-backup"), overwrite: true); } catch { }
        }
        var hooks = obj["hooks"] as JsonObject ?? [];
        obj.Remove("hooks");
        hooks = (JsonObject)hooks.DeepClone();
        foreach (var ev in ClaudeEvents)
        {
            var groups = new JsonArray();
            if (hooks[ev] is JsonArray existing)
                foreach (var g in existing)
                {
                    var copy = g?.DeepClone();
                    if (copy is JsonObject group && group["hooks"] is JsonArray entries)
                    {
                        for (var i = entries.Count - 1; i >= 0; i--)
                            if (entries[i] is JsonObject entry && (AgentEvents.Str(entry, "command") ?? "").Contains("--agent-event claude")) entries.RemoveAt(i);
                        if (entries.Count == 0) continue;
                    }
                    groups.Add(copy);
                }
            if (installed)
            {
                var group = new JsonObject
                {
                    ["hooks"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "command", ["command"] = HookCommand(executable ?? Executable), ["async"] = true, ["timeout"] = 10,
                    }),
                };
                if (ev == "PreToolUse") group["matcher"] = "AskUserQuestion|ExitPlanMode";
                groups.Add(group);
            }
            hooks.Remove(ev);
            if (groups.Count > 0) hooks[ev] = groups;
        }
        if (hooks.Count > 0) obj["hooks"] = hooks;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, SortKeys(obj)!.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception e) { return e.Message; }
        return null;
    }

    /// 和 Mac 版一样按键名排序写出（两边装出来的文件一致，diff 也好看）。
    static JsonNode? SortKeys(JsonNode? n) => n switch
    {
        JsonObject o => new JsonObject(o.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                                        .Select(kv => KeyValuePair.Create(kv.Key, SortKeys(kv.Value?.DeepClone())))),
        JsonArray a => new JsonArray(a.Select(x => SortKeys(x?.DeepClone())).ToArray()),
        _ => n?.DeepClone(),
    };

    public static string AntigravitySettings => Path.Combine(AppPaths.Home, ".gemini", "config", "hooks.json");
    const string AntigravityKey = "serverisland-agent-alerts";
    static readonly string[] AntigravityEvents = ["PreInvocation", "Stop"];

    public static bool AntigravityAvailable =>
        new[] { "antigravity", "antigravity-ide", "antigravity-cli" }
            .Any(name => Directory.Exists(Path.Combine(AppPaths.Home, ".gemini", name))) || AntigravityPresent();

    static string AntigravityCommand(string ev, string executable)
    {
        var quoted = OperatingSystem.IsWindows() ? $"\"{executable}\"" : "'" + executable.Replace("'", "'\"'\"'") + "'";
        return $"{quoted} --agent-event antigravity {ev}";
    }

    static JsonObject? AntigravityGroup(string? path)
    {
        try { return (JsonNode.Parse(File.ReadAllText(path ?? AntigravitySettings)) as JsonObject)?[AntigravityKey] as JsonObject; }
        catch { return null; }
    }

    public static bool AntigravityPresent(string? path = null) => AntigravityGroup(path) != null;

    public static bool AntigravityCurrent(string? path = null, string? executable = null) =>
        AntigravityGroup(path) is { } group &&
        !(group["enabled"] is JsonValue b && b.TryGetValue<bool>(out var enabled) && !enabled) &&
        AntigravityEvents.All(ev => group[ev] is JsonArray a && a.OfType<JsonObject>()
            .Any(h => AgentEvents.Str(h, "command") == AntigravityCommand(ev, executable ?? Executable))) &&
        group["PreToolUse"] is JsonArray pre && pre.OfType<JsonObject>().Any(entry =>
            AgentEvents.Str(entry, "matcher") == "ask_question" &&
            entry["hooks"] is JsonArray hs && hs.OfType<JsonObject>()
                .Any(h => AgentEvents.Str(h, "command") == AntigravityCommand("PreToolUse", executable ?? Executable)));

    public static string? SetAntigravity(bool installed, string? path = null, string? executable = null)
    {
        path ??= AntigravitySettings;
        try
        {
            var obj = File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : new JsonObject();
            if (obj == null) return L("hooks.json 不是 JSON 对象，未修改", "hooks.json isn't a JSON object; left unchanged");
            if (installed)
            {
                var group = new JsonObject();
                foreach (var ev in AntigravityEvents)
                    group[ev] = new JsonArray(new JsonObject
                    {
                        ["type"] = "command", ["command"] = AntigravityCommand(ev, executable ?? Executable), ["timeout"] = 5,
                    });
                group["PreToolUse"] = new JsonArray(new JsonObject
                {
                    ["matcher"] = "ask_question",
                    ["hooks"] = new JsonArray(new JsonObject
                    {
                        ["type"] = "command", ["command"] = AntigravityCommand("PreToolUse", executable ?? Executable), ["timeout"] = 5,
                    }),
                });
                obj[AntigravityKey] = group;
            }
            else if (!obj.Remove(AntigravityKey)) return null;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, path, overwrite: true);
            }
            finally { File.Delete(tmp); }
            return null;
        }
        catch (Exception e) { return e.Message; }
    }

    public static string ManualConfig(string tool)
    {
        var exe = Executable;
        var quoted = OperatingSystem.IsWindows() ? $"\"{exe}\"" : "'" + exe.Replace("'", "'\"'\"'") + "'";
        var command = $"{quoted} --agent-event {tool}";
        var events = new[] { "UserPromptSubmit", "Stop" };
        if (tool == "kimi")
        {
            var literal = JsonSerializer.Serialize(command, new JsonSerializerOptions
            {
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            return string.Join("\n", events.Concat(["StopFailure", "Interrupt"]).Select(ev =>
                $"[[hooks]]\nevent = \"{ev}\"\ncommand = {literal}\ntimeout = 5\n"));
        }
        var hooks = events.ToDictionary(ev => ev, _ => new[] { new { hooks = new[] { new { type = "command", command, timeout = 5 } } } });
        return JsonSerializer.Serialize(new { hooks }, new JsonSerializerOptions { WriteIndented = true });
    }

    public static bool OpenCodeInstalled => File.Exists(OpenCodePlugin);
    public static bool IsOpenCodeCurrent(string? path = null, string? exe = null)
    {
        try
        {
            var js = File.ReadAllText(path ?? OpenCodePlugin);
            return js.Contains("ServerIsland hooks v3") && js.Contains(new JsonArray(exe ?? Executable).ToJsonString());
        }
        catch { return false; }
    }
    public static bool OpenCodeCurrent => IsOpenCodeCurrent();

    public static string? SetOpenCode(bool installed, string? exe = null, string? path = null)
    {
        var target = path ?? OpenCodePlugin;
        if (!installed)
        {
            try { File.Delete(target); } catch { }
            return null;
        }
        // 插件把关心的事件原样交给 ServerIsland（参数里的 JSON），出错也不影响 OpenCode。
        // 兼容 OpenCode v1（默认导出函数）与 v2（默认导出 { id, setup }，通过 @opencode/plugin 识别）。
        var exeJson = new JsonArray(exe ?? Executable).ToJsonString();
        var js = $$"""
            // ServerIsland hooks v3：只通知状态，不回答问题、不批准权限（兼容 OpenCode v1 / v2）。
            import { execFile } from "node:child_process"
            const EXE = {{exeJson}}[0]
            const WATCH_V1 = new Set(["session.idle", "session.status", "session.error", "session.deleted", "permission.asked", "permission.replied", "question.asked", "question.replied", "question.rejected"])
            const WATCH_V2 = ["session.execution.started", "session.execution.succeeded", "session.execution.failed", "session.execution.interrupted", "session.deleted", "permission.asked", "permission.replied", "form.created", "form.replied", "form.cancelled"]
            const send = (payload) => {
              try { execFile(EXE, ["--agent-event", "opencode", JSON.stringify(payload)], { windowsHide: true }, () => {}) } catch {}
            }
            async function server({ directory }) {
              return {
                event: async ({ event }) => {
                  if (!WATCH_V1.has(event?.type)) return
                  const p = event.properties ?? {}
                  send({ type: event.type, sessionID: p.sessionID ?? p.info?.id ?? "", directory,
                    status: p.status?.type, message: p.questions?.[0]?.question ?? p.questions?.[0]?.header })
                },
              }
            }
            function setup(ctx) {
              if (!ctx?.event?.subscribe) return
              const controller = new AbortController()
              const map = {
                "session.execution.started": { type: "session.status", status: "busy" },
                "session.execution.succeeded": { type: "session.idle" },
                "session.execution.failed": { type: "session.error" },
                "session.execution.interrupted": { type: "session.execution.interrupted" },
                "session.deleted": { type: "session.deleted" },
                "permission.asked": { type: "permission.asked" },
                "permission.replied": { type: "permission.replied" },
                "form.created": { type: "question.asked" },
                "form.replied": { type: "question.replied" },
                "form.cancelled": { type: "question.rejected" },
              }
              ;(async () => {
                try {
                  for await (const event of ctx.event.subscribe({ types: WATCH_V2, signal: controller.signal })) {
                    try {
                      const base = map[event?.type]
                      if (!base) continue
                      const d = event.data ?? {}
                      const sessionID = d.sessionID ?? d.form?.sessionID ?? d.info?.id ?? ""
                      if (!sessionID) continue
                      let directory = event.location?.directory || ctx.location?.directory || ""
                      let prompt
                      if (event.type !== "session.deleted" && ctx.session?.get) {
                        try {
                          const info = await ctx.session.get({ sessionID })
                          if (info?.parentID) continue
                          if (info?.location?.directory) directory = info.location.directory
                          if (typeof info?.title === "string" && info.title) prompt = info.title
                        } catch {}
                      }
                      if (ctx.location?.directory && directory && directory !== ctx.location.directory) continue
                      send({
                        ...base,
                        sessionID,
                        directory,
                        prompt,
                        tool_name: event.type === "permission.asked" ? d.action : undefined,
                        message: event.type === "form.created" ? (d.form?.title ?? d.form?.fields?.[0]?.title) : d.message,
                      })
                    } catch {}
                  }
                } catch {}
              })()
              return () => controller.abort()
            }
            let plugin = server
            try {
              await import("@opencode/plugin")
              plugin = { id: "serverisland", setup }
            } catch {}
            export default plugin
            """;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllText(target, js.Replace("\r\n", "\n") + "\n");
        }
        catch (Exception e) { return e.Message; }
        return null;
    }
}
