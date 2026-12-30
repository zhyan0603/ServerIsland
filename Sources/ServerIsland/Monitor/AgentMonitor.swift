import Combine
import Foundation

/// AI 编程工具（Claude Code、Codex、OpenCode、Antigravity）的会话状态，给 USB 副屏的 Agents 页面和提醒用。
/// - Claude Code / OpenCode / Antigravity：装了钩子 / 插件后，每个事件会运行 `ServerIsland --agent-event <工具>`，
///   往 `agent-events.jsonl` 追加一行（`AgentEvents.record`）；App 读这个文件。
/// - Codex：它的 notify 只能设一个程序（常被别的工具占用），所以不装东西，直接读 ~/.codex/sessions 里最近的会话记录。
/// 只读这些工具的记录，不改它们的行为；钩子不干预运行，也不替用户批准或拒绝权限请求。
enum AgentEvents {
    static var fileURL: URL {
        FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("ServerIsland/agent-events.jsonl")
    }

    /// 命令行入口：钩子把事件 JSON 从标准输入（OpenCode 插件放在参数里）传进来。整理成一行写进事件文件。
    /// 不往标准输出打印任何东西（对 Claude 的 PermissionRequest 来说，有输出就可能被当成决定）。
    static func record(tool: String, argument: String?, hook: String? = nil, at url: URL = fileURL) {
        let raw: Data = argument.map { Data($0.utf8) } ?? FileHandle.standardInput.readDataToEndOfFile()
        guard var obj = (try? JSONSerialization.jsonObject(with: raw)) as? [String: Any] else { return }
        if tool == "antigravity" {
            guard let sid = obj["conversationId"] as? String, !sid.isEmpty else { return }
            let event: String
            var toolName: String?
            switch hook {
            case "PreInvocation":
                event = "PreInvocation"
            case "PreToolUse":
                let name = (obj["toolCall"] as? [String: Any])?["name"] as? String ?? ""
                guard name == "ask_question" else { return }
                event = "PreToolUse"
                toolName = "AskUserQuestion"
            case "Stop":
                guard obj["fullyIdle"] as? Bool == true else { return }
                switch obj["terminationReason"] as? String {
                case "NO_TOOL_CALL", "INJECTED_RESPONSE", "TERMINAL_STEP_TYPE", "model_stop":
                    event = "Stop"
                case "ERROR", "MAX_INVOCATIONS", "MAX_FORCED_INVOCATIONS", "MAX_TOKEN_BUDGET_EXCEEDED", "error", "max_steps_exceeded":
                    event = "StopFailure"
                default:
                    event = "Stopped"
                }
            default: return
            }
            let cwd = (obj["cwd"] as? String).flatMap { $0.isEmpty ? nil : $0 }
                ?? (obj["workspacePaths"] as? [String])?.first ?? ""
            var mapped: [String: Any] = ["session_id": sid, "cwd": cwd, "hook_event_name": event]
            if let prompt = obj["lastUserInput"] as? String, !prompt.isEmpty { mapped["prompt"] = prompt }
            if let toolName { mapped["tool_name"] = toolName }
            obj = mapped
        }
        if ["dsh", "kimi", "workbuddy"].contains(tool) {
            // 这些工具共用 Claude 风格的 stdin 字段。没有会话 ID 时不能安全匹配开始和结束。
            guard let sid = obj["session_id"] as? String, !sid.isEmpty,
                  let event = obj["hook_event_name"] as? String,
                  ["UserPromptSubmit", "Stop", "StopFailure", "Interrupt"].contains(event) else { return }
            obj = ["session_id": sid, "cwd": obj["cwd"] as? String ?? "",
                   "hook_event_name": event == "Interrupt" ? "Stopped" : event]
        }
        var line: [String: Any] = ["tool": tool, "at": Date().timeIntervalSince1970]
        line["session"] = obj["session_id"] ?? obj["sessionID"] ?? obj["session"] ?? ""
        line["cwd"] = obj["cwd"] ?? obj["directory"] ?? ""
        line["event"] = obj["hook_event_name"] ?? obj["type"] ?? ""
        if let t = obj["notification_type"] as? String { line["kind"] = t }
        if let m = obj["message"] as? String { line["message"] = String(m.prefix(120)) }
        if let tn = obj["tool_name"] as? String { line["toolName"] = tn }
        if let status = obj["status"] as? String { line["status"] = status }
        else if let status = obj["status"] as? [String: Any] { line["status"] = status["type"] }
        let input = obj["tool_input"] as? [String: Any] ?? obj
        // 任务清单（TodoWrite、update_plan 等）：只记下操作，不记别的参数。
        if line["event"] as? String == "PostToolUse", let tn = obj["tool_name"] as? String,
           let op = AgentPlan.op(toolName: tn, input: input) { line["plan"] = op }
        if let q = (input["questions"] as? [[String: Any]])?.first,
           let question = (q["question"] ?? q["header"]) as? String { line["message"] = String(question.prefix(120)) }
        // 只留提问的开头当会话标题（本机文件，不外传）。
        if let p = obj["prompt"] as? String {
            line["prompt"] = String(p.split(whereSeparator: \.isNewline).first.map(String.init)?.prefix(60) ?? "")
        }
        guard var data = try? JSONSerialization.data(withJSONObject: line) else { return }
        data.append(0x0A)
        try? FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        // O_APPEND：多个钩子同时写也不会交错（单次写入很小）。
        let fd = open(url.path, O_WRONLY | O_APPEND | O_CREAT, 0o600)
        guard fd >= 0 else { return }
        _ = data.withUnsafeBytes { write(fd, $0.baseAddress, data.count) }
        close(fd)
        DistributedNotificationCenter.default().postNotificationName(.init("ServerIsland.agentEvent"), object: nil,
                                                                     userInfo: nil, deliverImmediately: true)
    }
}

/// 一个会话的状态。
struct AgentSession: Equatable {
    enum State: String { case working, attention, done, error }
    var tool: String
    var id: String
    var cwd: String
    var title: String
    var state: State
    var message: String
    var changedAt: Date
    var hostName: String = ""
    var hostID: UUID? = nil
    var model: String = ""
    var tokens: Int64 = 0
    var plan = AgentPlan()
    var planAt = Date.distantPast
    var sessionKey: String { (hostName.isEmpty ? "" : hostName + "|") + tool + "|" + id }
}

@MainActor
final class AgentMonitor: ObservableObject {
    private let reader = AgentReader()
    private let queue = DispatchQueue(label: "ServerIsland.agents", qos: .utility)
    private var timer: Timer?
    private var observer: NSObjectProtocol?
    private var generation = 0
    private var reading = false
    private var active = false
    private var initial = true
    private(set) var listVersion = 0
    @Published private(set) var list: [AgentSession] = [] {
        didSet { listVersion &+= 1 }
    }
    var onAlert: ((AgentSession) -> Void)?
    var onChange: (() -> Void)?

    func start() {
        guard !active else { return }
        active = true
        initial = true
        generation += 1
        poll()
        observer = DistributedNotificationCenter.default().addObserver(forName: .init("ServerIsland.agentEvent"), object: nil,
                                                                       queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.poll() }
        }
        timer = Timer.scheduledTimer(withTimeInterval: 5, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.poll() }
        }
    }

    func stop() {
        guard active else { return }
        active = false
        list = []
        generation += 1
        timer?.invalidate()
        timer = nil
        if let observer { DistributedNotificationCenter.default().removeObserver(observer) }
        observer = nil
    }

    func pollNow() {
        guard active else { return }
        poll()
    }

    private func poll() {
        guard active, !reading else { return }
        reading = true
        let token = generation, silent = initial, reader = reader
        queue.async {
            var alerts: [AgentSession] = []
            reader.onAlert = { alerts.append($0) }
            if silent { reader.loadInitial() } else { reader.poll() }
            reader.onAlert = nil
            let result = reader.list
            let notifications = alerts
            DispatchQueue.main.async { [weak self] in
                guard let self else { return }
                self.reading = false
                guard self.active else { return }
                guard token == self.generation else { self.poll(); return }
                self.initial = false
                let changed = self.list != result
                if changed { self.list = result }
                if silent || changed { self.onChange?() }
                for alert in notifications { self.onAlert?(alert) }
            }
        }
    }
}

/// 文件读取和状态解析仅由串行后台队列使用；自检可直接传入临时文件。
final class AgentReader {
    let eventsURL: URL
    let codexRoot: URL
    init(eventsURL: URL = AgentEvents.fileURL, codexRoot: URL = URL(fileURLWithPath: NSHomeDirectory() + "/.codex/sessions")) {
        self.eventsURL = eventsURL
        self.codexRoot = codexRoot
    }
    private(set) var sessions: [String: AgentSession] = [:]
    /// 状态变化（需要你确认 / 回答完了）时回调，用来发提醒。
    var onAlert: ((AgentSession) -> Void)?

    private var offset: UInt64 = 0
    private var loaded = false
    private var activity: [String: Date] = [:]
    private var codexFiles: Set<URL> = []
    private var lastDiscovery = Date.distantPast
    private struct FileStat {
        var size: UInt64
        var mtime: Date
        var dev: UInt64
        var ino: UInt64
        func sameIdentity(as other: FileStat) -> Bool { dev == other.dev && ino == other.ino }
    }
    private var eventsStat: FileStat?
    private var codexStats: [String: FileStat] = [:]
    private var codexOffsets: [String: UInt64] = [:]
    private var codexUserSessions: [String: Bool] = [:]
    private var codexDirectories: [String: String] = [:]
    private var codexModels: [String: String] = [:]
    private var codexTokens: [String: Int64] = [:]
    private var codexTurns: [String: String] = [:]
    private let codexDayFormatter: DateFormatter = {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.calendar = Calendar(identifier: .gregorian)
        f.dateFormat = "yyyy/MM/dd"
        return f
    }()

    private static func statFile(_ path: String) -> FileStat? {
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: path),
              let size = (attrs[.size] as? NSNumber)?.uint64Value,
              let mtime = attrs[.modificationDate] as? Date else { return nil }
        let dev = (attrs[.systemNumber] as? NSNumber)?.uint64Value ?? 0
        let ino = (attrs[.systemFileNumber] as? NSNumber)?.uint64Value ?? 0
        return FileStat(size: size, mtime: mtime, dev: dev, ino: ino)
    }
    private struct Question {
        var unanswered: Set<Int>
        let asynchronous: Bool
        let message: String
        let questions: [String]
    }
    private var codexQuestions: [String: [String: Question]] = [:]

    private static func isXMLTagBlock(_ text: String) -> Bool {
        let s = text.trimmingCharacters(in: .whitespacesAndNewlines)
        guard s.hasPrefix("<"), let second = s.dropFirst().first else { return false }
        return second.isLetter || second == "/" || second == "!"
    }

    /// 会话多久没动静就不再显示（已完成的）/ 不再认为在跑（工作中的，可能被强制退出了）。
    static let doneTTL: TimeInterval = 2 * 3600
    static let staleWorking: TimeInterval = 30 * 60

    /// 发给副屏的列表：需要你的排最前，然后是在跑的，再后是刚完成的。
    var list: [AgentSession] {
        let order: [AgentSession.State: Int] = [.attention: 0, .working: 1, .error: 2, .done: 3]
        return sessions.values.sorted {
            (order[$0.state] ?? 9, -$0.changedAt.timeIntervalSince1970) < (order[$1.state] ?? 9, -$1.changedAt.timeIntervalSince1970)
        }
    }

    func loadInitial() {
        let url = eventsURL
        // 文件太大就截掉前面一半（只是缓冲，不需要保留历史）。
        if let attrs = try? FileManager.default.attributesOfItem(atPath: url.path),
           let size = (attrs[.size] as? NSNumber)?.uint64Value, !loaded, size > 2_000_000, let data = try? Data(contentsOf: url) {
            try? data.suffix(200_000).write(to: url)
        }
        loaded = true
        readEvents(alert: false)
        scanCodex(alert: false)
        prune()
    }

    func poll() {
        readEvents(alert: true)
        scanCodex(alert: true)
        prune()
    }

    private func readEvents(alert: Bool) {
        guard let st = Self.statFile(eventsURL.path) else { return }
        if let prev = eventsStat {
            if !prev.sameIdentity(as: st) || st.size < offset {
                offset = 0
            } else if st.size == offset && st.mtime == prev.mtime {
                return
            }
        }
        guard let h = try? FileHandle(forReadingFrom: eventsURL) else { return }
        defer { try? h.close() }
        let end = (try? h.seekToEnd()) ?? 0
        if end < offset { offset = 0 }
        try? h.seek(toOffset: offset)
        guard let data = try? h.readToEnd() else { return }
        eventsStat = Self.statFile(eventsURL.path) ?? st
        // 只处理完整的行，剩下半行下次再读。
        guard let last = data.lastIndex(of: 0x0A) else { return }
        offset += UInt64(last - data.startIndex + 1)
        for line in data[data.startIndex...last].split(separator: 0x0A) {
            guard let o = try? JSONSerialization.jsonObject(with: Data(line)) as? [String: Any] else { continue }
            apply(o, alert: alert)
        }
    }

    func apply(_ o: [String: Any], alert: Bool) {
        let tool = o["tool"] as? String ?? "?"
        let sid = o["session"] as? String ?? ""
        let key = tool + "|" + sid
        let at = Date(timeIntervalSince1970: o["at"] as? Double ?? Date().timeIntervalSince1970)
        let event = o["event"] as? String ?? ""
        // 第一次见到的会话先当作空闲：只有看到它开始干活，之后的"完成"才提醒。
        var s = sessions[key] ?? AgentSession(tool: tool, id: sid, cwd: "", title: "", state: .done, message: "", changedAt: at)
        // 钩子是异步跑的，写进文件的顺序可能和发生顺序不同：比上一次状态变化还早的事件（比如晚到的
        // permission_prompt 通知，而工具其实已经批准并跑完了）不能再把状态改回去。
        if let op = o["plan"] as? [String: Any], at >= s.planAt {
            s.plan.apply(op)
            s.planAt = at
        }
        if sessions[key] != nil, at < s.changedAt, event != "SessionEnd", event != "session.deleted" {
            sessions[key] = s
            return
        }
        if let c = o["cwd"] as? String, !c.isEmpty { s.cwd = c }
        if let p = o["prompt"] as? String, !p.isEmpty { s.title = p }
        let old = s.state
        switch (tool, event) {
        case ("claude", "SessionEnd"), ("opencode", "session.deleted"):
            sessions[key] = nil
            return
        case ("dsh", "UserPromptSubmit"), ("kimi", "UserPromptSubmit"), ("workbuddy", "UserPromptSubmit"),
             ("claude", "UserPromptSubmit"), ("claude", "PostToolUse"), ("claude", "PostToolUseFailure"), ("claude", "SessionStart"),
             ("antigravity", "PreInvocation"), ("claude", "ElicitationResult"),
             ("opencode", "session.execution.started"), ("opencode", "question.replied"), ("opencode", "question.rejected"),
             ("opencode", "permission.replied"), ("opencode", "form.replied"), ("opencode", "form.cancelled"):
            s.state = event == "SessionStart" ? .done : .working
            s.message = ""
        case ("opencode", "session.status"):
            let status = o["status"] as? String ?? ""
            if status == "idle" { s.state = .done }
            else if status == "busy" || status == "retry" { s.state = .working }
            else { return }
            s.message = ""
        case ("claude", "PreToolUse"), ("antigravity", "PreToolUse"):
            guard ["AskUserQuestion", "ExitPlanMode"].contains(o["toolName"] as? String ?? "") else { return }
            s.state = .attention
            s.message = o["message"] as? String ?? L("有问题等你回答", "Waiting for your answer")
        case ("claude", "Elicitation"), ("opencode", "question.asked"), ("opencode", "form.created"):
            s.state = .attention
            s.message = o["message"] as? String ?? L("有问题等你回答", "Waiting for your answer")
        case ("claude", "PermissionRequest"), ("opencode", "permission.asked"):
            s.state = .attention
            s.message = (o["toolName"] as? String).map { L("要用 \($0)，等你确认", "Wants to use \($0)") } ?? L("等你确认", "Needs your OK")
        case ("claude", "Notification"):
            let kind = o["kind"] as? String ?? ""
            if ["permission_prompt", "elicitation_dialog", "elicitation_url_dialog", "agent_needs_input"].contains(kind) {
                s.state = .attention
                s.message = o["message"] as? String ?? L("等你确认", "Needs your OK")
            } else if ["elicitation_complete", "elicitation_response"].contains(kind) {
                s.state = .working
                s.message = ""
            } else if kind == "idle_prompt" {
                s.state = .done
                s.message = ""
            }
        case ("claude", "Stop"), ("opencode", "session.idle"), ("opencode", "session.execution.succeeded"), ("opencode", "session.execution.interrupted"),
             ("antigravity", "Stop"), ("antigravity", "Stopped"),
             ("dsh", "Stop"), ("kimi", "Stop"), ("workbuddy", "Stop"), ("kimi", "Stopped"), ("workbuddy", "Stopped"):
            s.state = .done
            s.message = ""
        case ("claude", "StopFailure"), ("opencode", "session.error"), ("opencode", "session.execution.failed"), ("antigravity", "StopFailure"),
             ("kimi", "StopFailure"), ("workbuddy", "StopFailure"):
            s.state = .error
            s.message = L("出错了", "Error")
        default:
            return
        }
        if s.state != old || sessions[key] == nil { s.changedAt = at }
        sessions[key] = s
        activity[key] = max(activity[key] ?? .distantPast, at)
        // 提醒：变成"需要你确认"，或者从"工作中"变成"完成 / 出错"（手动中断不报完成）。
        if alert, event != "Stopped", event != "session.execution.interrupted", s.state != old,
           s.state == .attention || (old == .working && (s.state == .done || s.state == .error)) {
            onAlert?(s)
        }
    }

    /// 只接收用户会话；子 agent 和内部辅助任务的完成不代表用户这一轮结束。
    nonisolated static func isCodexUserSession(_ metadata: [String: Any]) -> Bool {
        if let parent = metadata["parent_thread_id"] as? String, !parent.isEmpty { return false }
        guard let source = metadata["source"] as? String, !source.isEmpty else { return false }
        return source != "subagent"
    }

    /// Codex：读最近 6 小时有改动的用户会话，按 turn_id 匹配开始和结束。
    /// 每 10 分钟发现一次旧目录中的活跃会话；平时检查已知文件和最近三天的目录。
    private func scanCodex(alert: Bool) {
        let now = Date()
        let cutoff = now.addingTimeInterval(-6 * 3600)
        let didDiscovery = now.timeIntervalSince(lastDiscovery) >= 600
        if didDiscovery {
            lastDiscovery = now
            if let walker = FileManager.default.enumerator(at: codexRoot, includingPropertiesForKeys: [.contentModificationDateKey]) {
                for case let url as URL in walker where url.pathExtension == "jsonl" {
                    if let m = try? url.resourceValues(forKeys: [.contentModificationDateKey]).contentModificationDate, m > cutoff {
                        codexFiles.insert(url)
                    }
                }
            }
        }
        for back in 0...2 {
            let dir = codexRoot.appendingPathComponent(codexDayFormatter.string(from: now.addingTimeInterval(Double(-back) * 86400)))
            guard let files = try? FileManager.default.contentsOfDirectory(at: dir, includingPropertiesForKeys: [.contentModificationDateKey]) else { continue }
            codexFiles.formUnion(files.filter { $0.pathExtension == "jsonl" })
        }
        var activeStats: [String: FileStat] = [:]
        codexFiles = codexFiles.filter { url in
            guard let st = Self.statFile(url.path), st.mtime > cutoff else { return false }
            activeStats[url.path] = st
            return true
        }
        for url in codexFiles {
            readCodex(url, alert: alert, stat: activeStats[url.path])
        }
        if didDiscovery {
            cleanupStaleState(now: now)
        }
    }

    /// 仅清理已从磁盘消失的 Codex 文件缓存与 24 小时无活动的非在跑会话辅助键，避免续跑丢模型或重复提醒。
    private func cleanupStaleState(now: Date) {
        let fm = FileManager.default
        let trackedPaths = Set(codexOffsets.keys)
            .union(codexUserSessions.keys)
            .union(codexDirectories.keys)
            .union(codexModels.keys)
            .union(codexTokens.keys)
            .union(codexStats.keys)
        for path in trackedPaths where !fm.fileExists(atPath: path) {
            codexOffsets[path] = nil
            codexUserSessions[path] = nil
            codexDirectories[path] = nil
            codexModels[path] = nil
            codexTokens[path] = nil
            codexStats[path] = nil
        }
        let staleCutoff = now.addingTimeInterval(-24 * 3600)
        for (key, at) in activity where sessions[key] == nil && at < staleCutoff {
            activity[key] = nil
            codexTurns[key] = nil
            codexQuestions[key] = nil
        }
        for key in codexTurns.keys where sessions[key] == nil && (activity[key] ?? .distantPast) < staleCutoff {
            codexTurns[key] = nil
        }
        for key in codexQuestions.keys where sessions[key] == nil && (activity[key] ?? .distantPast) < staleCutoff {
            codexQuestions[key] = nil
        }
    }

    func readCodex(_ url: URL, alert: Bool) {
        readCodex(url, alert: alert, stat: nil)
    }

    private func readCodex(_ url: URL, alert: Bool, stat preStat: FileStat?) {
        let path = url.path
        guard let st = preStat ?? Self.statFile(path) else { return }
        if let prev = codexStats[path], codexUserSessions[path] != nil {
            if !prev.sameIdentity(as: st) {
                codexOffsets[path] = nil
                codexUserSessions[path] = nil
                codexDirectories[path] = nil
                codexModels[path] = nil
                codexTokens[path] = nil
            } else if codexUserSessions[path] == false {
                if st.size >= prev.size {
                    if st.size != prev.size || st.mtime != prev.mtime { codexStats[path] = st }
                    return
                }
                codexUserSessions[path] = nil
                codexOffsets[path] = nil
            } else if let cachedOff = codexOffsets[path] {
                if st.size < cachedOff {
                    codexOffsets[path] = 0
                } else if st.size == cachedOff && st.mtime == prev.mtime {
                    return
                }
            }
        }
        guard let h = try? FileHandle(forReadingFrom: url) else { return }
        defer { try? h.close() }
        // 元数据在文件头；增量读取从尾部开始时也必须先检查，不能漏掉子任务标记。
        if codexUserSessions[path] == nil {
            guard let header = try? h.read(upToCount: 256_000), let newline = header.firstIndex(of: 0x0A),
                  let obj = (try? JSONSerialization.jsonObject(with: header.prefix(upTo: newline))) as? [String: Any],
                  obj["type"] as? String == "session_meta", let metadata = obj["payload"] as? [String: Any] else { return }
            codexUserSessions[path] = Self.isCodexUserSession(metadata)
            codexDirectories[path] = metadata["cwd"] as? String
        }
        guard codexUserSessions[path] == true else {
            codexStats[path] = st
            return
        }
        let end = (try? h.seekToEnd()) ?? 0
        var start = codexOffsets[path] ?? (end > 400_000 ? end - 400_000 : 0)
        if end < start { start = 0 }
        try? h.seek(toOffset: start)
        guard let data = try? h.readToEnd() else { return }
        codexStats[path] = Self.statFile(path) ?? st
        guard let last = data.lastIndex(of: 0x0A) else { return }
        codexOffsets[path] = start + UInt64(last - data.startIndex + 1)
        let key = "codex|" + url.deletingPathExtension().lastPathComponent
        for line in data[data.startIndex...last].split(separator: 0x0A) {
            // 先粗筛，避免每行都解析大段 JSON。
            guard line.count < 200_000 else { continue }
            let text = String(decoding: line, as: UTF8.self)
            guard text.contains("\"session_meta\"") || text.contains("\"turn_context\"") || text.contains("\"token_count\"")
                    || text.contains("\"task_started\"") || text.contains("\"task_complete\"")
                    || text.contains("\"turn_aborted\"") || text.contains("\"user_message\"")
                    || text.contains("\"function_call\"") || text.contains("\"function_call_output\"")
                    || (text.contains("\"message\"") && text.contains("\"user\"")),
                  let o = try? JSONSerialization.jsonObject(with: Data(line)) as? [String: Any] else { continue }
            let payload = o["payload"] as? [String: Any] ?? [:]
            let at = (o["timestamp"] as? String).flatMap { ISO8601DateFormatter.fractional.date(from: $0) } ?? Date()
            var s = sessions[key] ?? AgentSession(tool: "codex", id: key, cwd: codexDirectories[path] ?? "", title: "", state: .done, message: "", changedAt: at, model: codexModels[path] ?? "", tokens: codexTokens[path] ?? 0)
            let old = sessions[key]?.state ?? (codexTurns[key] != nil ? .working : s.state)
            var newQuestion = false
            switch (o["type"] as? String, payload["type"] as? String) {
            case ("session_meta", _):
                s.cwd = payload["cwd"] as? String ?? s.cwd
            case ("turn_context", _):
                if let m = payload["model"] as? String, !m.isEmpty { s.model = m; codexModels[path] = m }
            case ("event_msg", "token_count"):
                if let info = payload["info"] as? [String: Any],
                   let tot = info["total_token_usage"] as? [String: Any] {
                    let t = Int64(tot["total_tokens"] as? Int ?? ((tot["input_tokens"] as? Int ?? 0) + (tot["output_tokens"] as? Int ?? 0)))
                    if t > s.tokens { s.tokens = t; codexTokens[path] = t }
                }
            case ("event_msg", "user_message"):
                if let m = payload["message"] as? String {
                    let trimmed = m.trimmingCharacters(in: .whitespacesAndNewlines)
                    if !trimmed.isEmpty, !Self.isXMLTagBlock(trimmed) {
                        codexQuestions[key] = nil
                        s.state = codexTurns[key] == nil ? .done : .working
                        s.message = ""
                        s.title = String(trimmed.split(whereSeparator: \.isNewline).first.map(String.init)?.prefix(60) ?? "")
                    }
                }
            case ("event_msg", "task_started"):
                guard let turn = payload["turn_id"] as? String else { continue }
                codexTurns[key] = turn
                s.state = codexQuestions[key, default: [:]].isEmpty ? .working : .attention
            case ("event_msg", "task_complete"):
                guard let turn = payload["turn_id"] as? String, turn == codexTurns[key] else { continue }
                codexTurns[key] = nil
                if var qs = codexQuestions[key] {
                    qs = qs.filter { $0.value.asynchronous }
                    codexQuestions[key] = qs.isEmpty ? nil : qs
                }
                s.state = codexQuestions[key, default: [:]].isEmpty ? .done : .attention
                if s.state != .attention { s.message = "" }
            case ("event_msg", "turn_aborted"):
                guard let turn = payload["turn_id"] as? String, turn == codexTurns[key] else { continue }
                codexTurns[key] = nil
                codexQuestions[key] = nil
                s.state = .done
            case ("response_item", "function_call") where (payload["name"] as? String ?? "").hasSuffix("update_plan"):
                guard let arguments = payload["arguments"] as? String, let bytes = arguments.data(using: .utf8),
                      let args = (try? JSONSerialization.jsonObject(with: bytes)) as? [String: Any],
                      let op = AgentPlan.op(toolName: "update_plan", input: args) else { continue }
                s.plan.apply(op)
            case ("response_item", "function_call"):
                let name = (payload["name"] as? String ?? "").split(separator: ".").last.map(String.init) ?? ""
                guard name == "request_user_input" || name == "request_user_input_async",
                      let call = payload["call_id"] as? String,
                      let arguments = payload["arguments"] as? String, let bytes = arguments.data(using: .utf8),
                      let args = (try? JSONSerialization.jsonObject(with: bytes)) as? [String: Any],
                      let questions = args["questions"] as? [[String: Any]], !questions.isEmpty else { continue }
                let message = String(((questions.first?["title"] ?? questions.first?["question"]) as? String ?? L("有问题等你回答", "Waiting for your answer")).prefix(120))
                let qTexts = questions.map { (($0["title"] ?? $0["question"]) as? String ?? "").trimmingCharacters(in: .whitespacesAndNewlines) }
                newQuestion = codexQuestions[key]?[call] == nil
                codexQuestions[key, default: [:]][call] = Question(unanswered: Set(questions.indices), asynchronous: name.hasSuffix("_async"), message: message, questions: qTexts)
                s.state = .attention
                s.message = message
            case ("response_item", "function_call_output"):
                guard let call = payload["call_id"] as? String, let question = codexQuestions[key]?[call], !question.asynchronous else { continue }
                codexQuestions[key]?[call] = nil
                s.state = codexQuestions[key, default: [:]].isEmpty ? (codexTurns[key] == nil ? .done : .working) : .attention
                s.message = codexQuestions[key]?.values.first?.message ?? ""
            case ("response_item", "message") where payload["role"] as? String == "user":
                let parts = (payload["content"] as? [[String: Any]] ?? []).compactMap { $0["text"] as? String }
                let body = parts.joined(separator: "\n")
                if let begin = body.range(of: "<send_user_message_question_reply>"),
                   let end = body.range(of: "</send_user_message_question_reply>"), begin.upperBound <= end.lowerBound {
                    let json = String(body[begin.upperBound..<end.lowerBound]).trimmingCharacters(in: .whitespacesAndNewlines)
                    if let data = json.data(using: .utf8), let replies = (try? JSONSerialization.jsonObject(with: data)) as? [[String: Any]] {
                        var matchedAny = false
                        for reply in replies {
                            if let raw = reply["questionItemId"] as? String, let data = raw.data(using: .utf8),
                               let id = (try? JSONSerialization.jsonObject(with: data)) as? [Any], id.count >= 3,
                               let call = id[1] as? String, let index = id[2] as? Int {
                                matchedAny = true
                                if var question = codexQuestions[key]?[call] {
                                    question.unanswered.remove(index)
                                    codexQuestions[key]?[call] = question.unanswered.isEmpty ? nil : question
                                }
                            } else if let call = reply["call_id"] as? String {
                                matchedAny = true
                                if var question = codexQuestions[key]?[call] {
                                    if let idx = reply["index"] as? Int { question.unanswered.remove(idx) }
                                    else { question.unanswered.removeAll() }
                                    codexQuestions[key]?[call] = question.unanswered.isEmpty ? nil : question
                                }
                            }
                        }
                        if !matchedAny, !replies.isEmpty, var map = codexQuestions[key] {
                            let qSet = Set(replies.compactMap { ($0["question"] as? String)?.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty })
                            if !qSet.isEmpty {
                                for (call, var question) in map {
                                    for i in question.unanswered where i < question.questions.count && qSet.contains(question.questions[i]) {
                                        question.unanswered.remove(i)
                                    }
                                    map[call] = question.unanswered.isEmpty ? nil : question
                                }
                                codexQuestions[key] = map.isEmpty ? nil : map
                            }
                        }
                    }
                } else {
                    let userParts = parts.map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }.filter { !$0.isEmpty && !Self.isXMLTagBlock($0) }
                    if !userParts.isEmpty {
                        codexQuestions[key] = nil
                        s.title = String(userParts.joined(separator: "\n").split(whereSeparator: \.isNewline).first.map(String.init)?.prefix(60) ?? "")
                    }
                }
                s.state = codexQuestions[key, default: [:]].isEmpty ? (codexTurns[key] == nil ? .done : .working) : .attention
                s.message = codexQuestions[key]?.values.first?.message ?? ""
            default:
                continue
            }
            if s.state != old || sessions[key] == nil || newQuestion { s.changedAt = at }
            sessions[key] = s
            activity[key] = max(activity[key] ?? .distantPast, at)
            if alert, newQuestion, abs(Date().timeIntervalSince(at)) < 30 { onAlert?(s) }
            // 中断不报“回答完了”，也不补报几小时前的历史完成事件。
            if alert, payload["type"] as? String == "task_complete", s.state == .done, old == .working,
               Date().timeIntervalSince(at) < 30 { onAlert?(s) }
        }
    }

    private func prune() {
        let now = Date()
        sessions = sessions.filter { key, s in
            switch s.state {
            case .working:
                let age = now.timeIntervalSince(activity[key] ?? s.changedAt)
                return age < Self.staleWorking || (codexTurns[key] != nil && age < 6 * 3600)
            case .attention, .done, .error:
                return now.timeIntervalSince(s.changedAt) < Self.doneTTL
            }
        }
    }
}

extension ISO8601DateFormatter {
    static let fractional: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return f
    }()
}

/// 一键安装 / 卸载钩子。只追加、只删除我们自己的那几条（命令里带 `--agent-event`），不动用户原有的配置；
/// 改之前先备份。
enum AgentHooks {
    static var claudeSettings: URL { URL(fileURLWithPath: NSHomeDirectory() + "/.claude/settings.json") }
    static var opencodePlugin: URL { URL(fileURLWithPath: NSHomeDirectory() + "/.config/opencode/plugins/serverisland.js") }
    static let claudeEvents = ["SessionStart", "UserPromptSubmit", "PermissionRequest", "Notification", "PreToolUse", "PostToolUse",
                               "PostToolUseFailure", "Elicitation", "ElicitationResult", "Stop", "StopFailure", "SessionEnd"]

    /// 钩子里调用的程序：已安装的 App 本身。
    static var executable: String { Bundle.main.executablePath ?? "/Applications/ServerIsland.app/Contents/MacOS/ServerIsland" }

    static var claudeAvailable: Bool { FileManager.default.fileExists(atPath: NSHomeDirectory() + "/.claude") }
    static var opencodeAvailable: Bool { FileManager.default.fileExists(atPath: NSHomeDirectory() + "/.config/opencode") }
    static var codexAvailable: Bool { FileManager.default.fileExists(atPath: NSHomeDirectory() + "/.codex/sessions") }

    static func isOurs(_ group: Any) -> Bool {
        guard let g = group as? [String: Any], let hooks = g["hooks"] as? [[String: Any]] else { return false }
        return hooks.contains { ($0["command"] as? String)?.contains("--agent-event claude") == true }
    }

    static func claudeInstalled(at url: URL = claudeSettings) -> Bool {
        guard let data = try? Data(contentsOf: url),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let hooks = obj["hooks"] as? [String: Any] else { return false }
        return claudeEvents.allSatisfy { ev in (hooks[ev] as? [Any])?.contains(where: isOurs) == true }
    }

    static func claudePresent(at url: URL = claudeSettings) -> Bool {
        guard let data = try? Data(contentsOf: url), let obj = (try? JSONSerialization.jsonObject(with: data)) as? [String: Any],
              let hooks = obj["hooks"] as? [String: Any] else { return false }
        return hooks.values.contains { ($0 as? [Any])?.contains(where: isOurs) == true }
    }

    /// 安装或卸载 Claude Code 的钩子。返回 nil 表示成功，否则是错误说明。
    @discardableResult
    static func setClaude(installed: Bool, at url: URL = claudeSettings, executable exe: String = executable) -> String? {
        var obj: [String: Any] = [:]
        if let data = try? Data(contentsOf: url) {
            guard let o = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else {
                return L("settings.json 不是合法的 JSON，没有修改", "settings.json isn't valid JSON; left unchanged")
            }
            obj = o
            let backup = url.deletingLastPathComponent().appendingPathComponent("settings.json.serverisland-backup")
            try? FileManager.default.removeItem(at: backup)
            try? FileManager.default.copyItem(at: url, to: backup)
        }
        var hooks = obj["hooks"] as? [String: Any] ?? [:]
        for ev in claudeEvents {
            var groups = (hooks[ev] as? [Any] ?? []).compactMap { raw -> Any? in
                guard var group = raw as? [String: Any], let entries = group["hooks"] as? [[String: Any]] else { return raw }
                let kept = entries.filter { !($0["command"] as? String ?? "").contains("--agent-event claude") }
                guard !kept.isEmpty else { return nil }
                group["hooks"] = kept
                return group
            }
            if installed {
                let cmd = "'\(exe)' --agent-event claude"
                var group: [String: Any] = ["hooks": [["type": "command", "command": cmd, "async": true, "timeout": 10]]]
                if ev == "PreToolUse" { group["matcher"] = "AskUserQuestion|ExitPlanMode" }
                groups.append(group)
            }
            hooks[ev] = groups.isEmpty ? nil : groups
        }
        obj["hooks"] = hooks.isEmpty ? nil : hooks
        guard let out = try? JSONSerialization.data(withJSONObject: obj, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]) else {
            return L("写入失败", "Couldn't write")
        }
        do { try out.write(to: url, options: .atomic) } catch { return error.localizedDescription }
        return nil
    }

    static var antigravitySettings: URL {
        URL(fileURLWithPath: NSHomeDirectory() + "/.gemini/config/hooks.json")
    }
    private static let antigravityKey = "serverisland-agent-alerts"
    private static let antigravityEvents = ["PreInvocation", "Stop"]

    static var antigravityAvailable: Bool {
        ["antigravity", "antigravity-ide", "antigravity-cli"].contains {
            FileManager.default.fileExists(atPath: NSHomeDirectory() + "/.gemini/" + $0)
        } || antigravityPresent()
    }

    private static func antigravityCommand(_ event: String, executable: String) -> String {
        let quoted = executable.replacingOccurrences(of: "'", with: "'\"'\"'")
        return "'\(quoted)' --agent-event antigravity \(event)"
    }

    private static func antigravityGroup(at url: URL) -> [String: Any]? {
        guard let data = try? Data(contentsOf: url),
              let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return nil }
        return obj[antigravityKey] as? [String: Any]
    }

    static func antigravityPresent(at url: URL = antigravitySettings) -> Bool {
        antigravityGroup(at: url) != nil
    }

    static func antigravityCurrent(at url: URL = antigravitySettings, executable exe: String = executable) -> Bool {
        guard let group = antigravityGroup(at: url), group["enabled"] as? Bool != false else { return false }
        let flatOk = antigravityEvents.allSatisfy { ev in
            (group[ev] as? [[String: Any]])?.contains { $0["command"] as? String == antigravityCommand(ev, executable: exe) } == true
        }
        let preToolOk = (group["PreToolUse"] as? [[String: Any]])?.contains { entry in
            entry["matcher"] as? String == "ask_question" &&
            (entry["hooks"] as? [[String: Any]])?.contains { $0["command"] as? String == antigravityCommand("PreToolUse", executable: exe) } == true
        } == true
        return flatOk && preToolOk
    }

    static func setAntigravity(installed: Bool, at url: URL = antigravitySettings, executable exe: String = executable) -> String? {
        let fm = FileManager.default
        do {
            var obj: [String: Any] = [:]
            if fm.fileExists(atPath: url.path) {
                guard let existing = try JSONSerialization.jsonObject(with: Data(contentsOf: url)) as? [String: Any] else {
                    return L("hooks.json 不是 JSON 对象，未修改", "hooks.json isn't a JSON object; left unchanged")
                }
                obj = existing
            }
            if installed {
                var spec: [String: Any] = Dictionary(uniqueKeysWithValues: antigravityEvents.map { ev in
                    (ev, [["type": "command", "command": antigravityCommand(ev, executable: exe), "timeout": 5] as [String: Any]])
                })
                spec["PreToolUse"] = [[
                    "matcher": "ask_question",
                    "hooks": [["type": "command", "command": antigravityCommand("PreToolUse", executable: exe), "timeout": 5] as [String: Any]],
                ] as [String: Any]]
                obj[antigravityKey] = spec
            } else {
                guard obj.removeValue(forKey: antigravityKey) != nil else { return nil }
            }
            try fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try JSONSerialization.data(withJSONObject: obj, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes])
                .write(to: url, options: .atomic)
            return nil
        } catch { return error.localizedDescription }
    }

    static func manualConfig(_ tool: String) -> String {
        let quoted = executable.replacingOccurrences(of: "'", with: "'\"'\"'")
        let command = "'\(quoted)' --agent-event \(tool)"
        let events = ["UserPromptSubmit", "Stop"]
        if tool == "kimi" {
            let encoded = try! JSONEncoder().encode(command)
            let literal = String(decoding: encoded, as: UTF8.self).replacingOccurrences(of: "\\/", with: "/")
            return (events + ["StopFailure", "Interrupt"]).map {
                "[[hooks]]\nevent = \"\($0)\"\ncommand = \(literal)\ntimeout = 5\n"
            }.joined(separator: "\n")
        }
        let handlers: [[String: Any]] = [["hooks": [["type": "command", "command": command, "timeout": 5]]]]
        let hooks = Dictionary(uniqueKeysWithValues: events.map { ($0, handlers) })
        let data = try! JSONSerialization.data(withJSONObject: ["hooks": hooks], options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes])
        return String(decoding: data, as: UTF8.self)
    }

    static var opencodeInstalled: Bool { FileManager.default.fileExists(atPath: opencodePlugin.path) }
    static func isOpenCodeCurrent(at url: URL = opencodePlugin, exe: String = executable) -> Bool {
        guard let js = try? String(contentsOf: url, encoding: .utf8),
              let data = try? JSONSerialization.data(withJSONObject: [exe], options: [.withoutEscapingSlashes]),
              let exeJson = String(data: data, encoding: .utf8) else { return false }
        return js.contains("ServerIsland hooks v3") && js.contains(exeJson)
    }
    static var opencodeCurrent: Bool { isOpenCodeCurrent() }

    @discardableResult
    static func setOpenCode(installed: Bool, at url: URL = opencodePlugin, exe: String = executable) -> String? {
        if !installed {
            try? FileManager.default.removeItem(at: url)
            return nil
        }
        // 插件把关心的事件原样交给 ServerIsland（参数里的 JSON），出错也不影响 OpenCode。
        // 兼容 OpenCode v1（默认导出函数）与 v2（默认导出 { id, setup }，通过 @opencode/plugin 识别）。
        let exeJson = String(data: (try? JSONSerialization.data(withJSONObject: [exe], options: [.withoutEscapingSlashes])) ?? Data("[\"\"]".utf8), encoding: .utf8)!
        let js = """
        // ServerIsland hooks v3：只通知状态，不回答问题、不批准权限（兼容 OpenCode v1 / v2）。
        import { execFile } from "node:child_process"
        const EXE = \(exeJson)[0]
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
        """ + "\n"
        do {
            try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
            try js.write(to: url, atomically: true, encoding: .utf8)
        } catch { return error.localizedDescription }
        return nil
    }
}
