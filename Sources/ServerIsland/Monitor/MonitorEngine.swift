import AppKit
import Foundation

/// 负责按间隔轮询每台服务器、合并结果、识别"任务完成 / 失败 / 开始"等事件。
@MainActor
final class MonitorEngine: ObservableObject {
    @Published private(set) var snapshots: [UUID: HostSnapshot] = [:]
    @Published var currentEvent: IslandEvent?
    /// 历史记录变化计数（用于触发状态栏完成数刷新）。
    @Published private(set) var historyVersion = 0
    /// 任务完成脉冲（用于触发状态栏完成动画）。
    struct CompletionPulse: Equatable { var nonce: Int; var count: Int }
    @Published private(set) var completionPulse: CompletionPulse?

    let store: ConfigStore
    let demo: Bool

    private var loops: [UUID: Task<Void, Never>] = [:]
    private var pollGeneration: [UUID: Int] = [:]
    private var runningConfig: [UUID: HostConfig] = [:]
    private var cpuSamples: [UUID: Parsers.CPUSample] = [:]
    private var failures: [UUID: Int] = [:]
    private var isAsleep = false { didSet { asleepSince = isAsleep ? Date() : nil } }
    private var asleepSince: Date?
    private var observers: [NSObjectProtocol] = []
    private var eventQueue: [IslandEvent] = []
    private var eventDismissTask: Task<Void, Never>?
    private var diskAlerted: [UUID: Set<String>] = [:]
    /// 上次查磁盘的时间。磁盘占用变化慢，自动轮询时隔 `diskInterval` 才查一次；手动刷新时总是查。
    private var diskCheckedAt: [UUID: Date] = [:]
    static let diskInterval: TimeInterval = 300
    /// 计算软件识别的上次结果（主机 → 目录 → 进度，带文件签名）。文件没变时服务器只回 `same=1`，这里沿用。
    /// 自定义规则改了以后整个清掉。
    private var appCache: [UUID: [String: AppProgress]] = [:]
    private var appCacheRules: [ProgressRule] = []
    /// 远端 AI Agent 日志的增量解析缓存（主机 → 文件路径 → 上次解析结果）。
    private var agentFileCache: [UUID: [String: RemoteAgentFile]] = [:]
    /// 上次看到的远端 Agent 会话状态（`主机UUID|工具|会话ID` → 状态），用于检测跨状态提醒。
    private var prevRemoteAgentStates: [String: AgentSession.State] = [:]
    /// 长时间无新输出的关注 / 监听任务（`主机UUID|作业ID` → 上次已知 `updatedAt`），避免同一个停滞期重复弹窗。
    private var stalledAlerted: [String: Date] = [:]
    let history: HistoryStore
    /// 费用账本（打开计费后，作业结束时记一笔）。
    let costs: CostLedger
    /// 运行中作业分到的资源（主机 → 作业号 → 资源）。Slurm 每个作业只查一次；PBS 每轮从 qstat 全文里取。
    var allocCache: [UUID: [String: JobAlloc]] = [:]
    /// 数组作业的累计进度（key: 主机|主编号）。
    struct ArrayTrack {
        var done = 0, failed = 0, total = 0
        var initialized = false
        var accurate = false
        var alertedFailure = false
    }
    var arrayTracks: [String: ArrayTrack] = [:]
    struct AppRateState { var current: Double; var at: Date; var rate: Double? }
    var appRates: [String: AppRateState] = [:]
    /// 详情页曲线的增量缓存（见 AppCurves）。
    var curveCaches: [String: CurveCache] = [:]
    /// 目录过滤用：每台服务器上各任务的工作目录。
    struct WorkdirCache { var home: String?; var dirs: [String: String] = [:] }
    var workdirCache: [UUID: WorkdirCache] = [:]
    var partitionCache: [UUID: (stats: [PartitionStat], at: Date)] = [:]
    /// 正在弹窗登录的主机。
    @Published var loggingIn: Set<UUID> = []
    /// AgentIsland 刷新联动：触发本机 AI 用量重读并展示更新时间 / 刷新状态。
    @Published var agentRefreshNonce = 0
    @Published var localAgentUsageRefreshing = false
    @Published var agentUsageLastUpdated: Date?
    @Published var cachedTodayAgentTokens: Int64?
    private var agentSummaryLoop: Task<Void, Never>?
    private var cachedLocalAgentSnap: [String: Any]?
    private var cachedLocalHasDashboard = false
    private var cachedLocalUpdatedAt: Date = .distantPast
    private var cachedModelPrices: [String: AIUsage.ModelPrice] = [:]
    private var cachedPricesVersion = 0
    private var localUsageInFlight: (task: Task<(snapshot: [String: Any]?, prices: [String: AIUsage.ModelPrice]), Never>, dashboard: Bool, forced: Bool)?
    private var remoteBucketsVersion: [UUID: Int] = [:]
    private struct RemoteSnapCacheEntry {
        var bucketsVersion: Int
        var pricesVersion: Int
        var hourBucket: Int
        var tzID: String
        var snapshot: [String: Any]
    }
    private var remoteSnapCache: [UUID: RemoteSnapCacheEntry] = [:]
    private var remoteSessionsVersion = 0
    private var cachedAllSessions: (remoteVer: Int, localSig: Int, nextDecay: Date, list: [AgentSession])?
    /// 上次后台自动重新登录的时间（限频）。
    var lastAutoLogin: [UUID: Date] = [:]
    /// 运行中各机器的跳板机链（跳板机的连接设置变了，经它跳转的机器也要重连）。
    private var runningChain: [UUID: [HostConfig]] = [:]
    func arrayKey(_ host: UUID, _ base: String) -> String { host.uuidString + "|" + base }

    /// 不支持 sacct 历史查询的主机（本次运行内不再尝试）。
    var sacctUnsupported: Set<UUID> = []
    var onEvent: ((IslandEvent) -> Void)?
    /// USB 副屏（没插也照样存在，只是不发）。
    var displayLink: DisplayLink?
    /// 手机推送（企业微信）。
    let phonePush: PhonePush

    init(store: ConfigStore, demo: Bool = false) {
        self.store = store
        self.demo = demo
        history = HistoryStore(persist: store.persist && !demo)
        costs = CostLedger(persist: store.persist && !demo)
        phonePush = PhonePush(store: store, demo: demo)
        history.onChange = { [weak self] in self?.historyVersion += 1 }
    }

    // MARK: - 生命周期

    func start() {
        let ws = NSWorkspace.shared.notificationCenter
        observers.append(ws.addObserver(forName: NSWorkspace.willSleepNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.isAsleep = true; DebugLog.log("系统即将睡眠") }
        })
        observers.append(ws.addObserver(forName: NSWorkspace.didWakeNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.handleWake() }
        })
        sync()
        syncAgentSummaryLoop()
    }

    // 页面和后台摘要都在本地日期切换时重新采样。
    static var nextUsageDelay: TimeInterval {
        let now = Date()
        let remaining = Calendar.current.dateInterval(of: .day, for: now)?.end.timeIntervalSince(now) ?? 180
        return min(180, max(1, remaining))
    }

    func syncAgentSummaryLoop() {
        guard store.settings.agentIslandEnabled else {
            agentSummaryLoop?.cancel()
            agentSummaryLoop = nil
            cachedLocalAgentSnap = nil
            cachedLocalHasDashboard = false
            cachedLocalUpdatedAt = .distantPast
            cachedTodayAgentTokens = nil
            remoteSnapCache.removeAll()
            sessionSamples.removeAll()
            return
        }
        guard !demo, store.persist, !IslandPreview.active, agentSummaryLoop == nil else { return }
        agentSummaryLoop = Task { [weak self] in
            while !Task.isCancelled {
                guard let self else { return }
                if !self.isAsleep {
                    _ = await self.refreshLocalAgentUsage(dashboard: false)
                }
                try? await Task.sleep(for: .seconds(Self.nextUsageDelay))
            }
        }
    }

    var currentLocalAgentUsage: (snapshot: [String: Any]?, prices: [String: AIUsage.ModelPrice], hasDashboard: Bool) {
        guard Calendar.current.isDateInToday(cachedLocalUpdatedAt) else { return (nil, cachedModelPrices, false) }
        return (cachedLocalAgentSnap, cachedModelPrices, cachedLocalHasDashboard)
    }

    /// 统一协调本机 AI 用量读取（摘要循环、AgentIsland 页面、副屏共用同一份缓存与进行中任务，避免重复扫盘与查库）。
    func refreshLocalAgentUsage(dashboard: Bool, force: Bool = false) async -> (snapshot: [String: Any]?, prices: [String: AIUsage.ModelPrice]) {
        if demo || IslandPreview.active { return (DemoData.agentUsage, [: ]) }
        let now = Date()
        if !force, let snap = currentLocalAgentUsage.snapshot, (0..<175).contains(now.timeIntervalSince(cachedLocalUpdatedAt)),
           (!dashboard || cachedLocalHasDashboard) {
            return (snap, cachedModelPrices)
        }
        if let inflight = localUsageInFlight, (!dashboard || inflight.dashboard), (!force || inflight.forced) {
            return await inflight.task.value
        }
        let wantDash = dashboard || (displayLink?.isConnected == true)
        let task = Task.detached(priority: .utility) {
            AIUsage.sharedSnapshotWithPrices(dashboard: wantDash, force: force)
        }
        localUsageInFlight = (task, wantDash, force)
        let result = await task.value
        guard localUsageInFlight?.task == task else { return result }
        localUsageInFlight = nil
        let finishedAt = Date()
        cachedLocalAgentSnap = result.snapshot
        cachedLocalHasDashboard = wantDash
        cachedLocalUpdatedAt = now
        if result.prices != cachedModelPrices {
            cachedModelPrices = result.prices
            cachedPricesVersion &+= 1
        }
        if store.settings.agentIslandEnabled {
            updateCachedTodayAgentTokens(local: result.snapshot, prices: result.prices, updatedAt: finishedAt)
        }
        return result
    }

    /// 按主机缓存远端 AI 用量聚合结果（仅在该主机 buckets、价格、小时或时区变化时重算）。
    func cachedRemoteSnapshot(for hostID: UUID, buckets: [RemoteAgentBucket], prices: [String: AIUsage.ModelPrice]? = nil) -> [String: Any] {
        let usePrices = prices ?? cachedModelPrices
        let canUsePriceVer = prices == nil || prices == cachedModelPrices
        let bVer = remoteBucketsVersion[hostID] ?? 0
        let now = Date()
        let hour = Int(now.timeIntervalSince1970 + Double(TimeZone.current.secondsFromGMT(for: now))) / 3600
        let tz = TimeZone.current.identifier
        if canUsePriceVer, let c = remoteSnapCache[hostID],
           c.bucketsVersion == bVer, c.pricesVersion == cachedPricesVersion,
           c.hourBucket == hour, c.tzID == tz {
            return c.snapshot
        }
        let snap = AIUsage.remoteSnapshot(from: buckets, now: now, prices: usePrices)
        if canUsePriceVer {
            remoteSnapCache[hostID] = RemoteSnapCacheEntry(
                bucketsVersion: bVer, pricesVersion: cachedPricesVersion,
                hourBucket: hour, tzID: tz, snapshot: snap)
        }
        return snap
    }

    func updateCachedTodayAgentTokens(local: [String: Any]? = nil,
                                      prices: [String: AIUsage.ModelPrice]? = nil,
                                      updatedAt: Date? = nil,
                                      useStoredLocal: Bool = false) {
        let resolvedLocal = useStoredLocal ? currentLocalAgentUsage.snapshot : local
        if !useStoredLocal { cachedLocalAgentSnap = local }
        if let prices, prices != cachedModelPrices {
            cachedModelPrices = prices
            cachedPricesVersion &+= 1
        }
        if let updatedAt, (agentUsageLastUpdated == nil || updatedAt > agentUsageLastUpdated!) {
            agentUsageLastUpdated = updatedAt
        }
        let remSnaps = remoteAgentHosts.map { cachedRemoteSnapshot(for: $0.id, buckets: $0.data.buckets) }
        let merged = AIUsage.mergedSnapshot(local: resolvedLocal, remotes: remSnaps)
        let today = merged?["today"] as? [String: Any]
        cachedTodayAgentTokens = today?["tokens"] as? Int64 ?? 0
        if !demo && !IslandPreview.active {
            checkUsageAlerts(days: merged?["days"] as? [Int64] ?? [], cost: today?["cost"] as? Double ?? 0)
        }
    }

    private var usageDay = Date.distantPast
    private var usageNotices = Set<String>()
    private var sessionSamples: [String: (Date, Int64)] = [:]

    private func checkUsageAlerts(days: [Int64], cost: Double, now: Date = Date()) {
        let settings = store.settings
        guard settings.agentIslandEnabled else { sessionSamples.removeAll(); return }
        if !Calendar.current.isDate(usageDay, inSameDayAs: now) {
            usageNotices.removeAll()
            usageDay = now
        }
        func notify(_ key: String, _ title: String, _ detail: String) {
            guard usageNotices.insert(key).inserted else { return }
            var event = IslandEvent(kind: .warning, title: title, subtitle: detail, hostName: "AgentIsland")
            event.isAgent = true
            emit(event)
        }
        if settings.agentUsageAlerts, days.count == 7, days.dropLast().filter({ $0 > 0 }).count >= 3,
           Double(days[6]) >= days.reduce(0.0, { $0 + Double($1) }) * 2 / 7 {
            notify("tokens", L("今日用量达到近 7 天日均的两倍", "Twice the 7-day average"), Format.tokens(days[6]) + " Token")
        }
        if settings.agentDailyBudget > 0 && cost >= Double(settings.agentDailyBudget) {
            notify("cost", L("今日已知费用达到预算", "Daily cost budget reached"), String(format: "$%.2f", cost))
        }
        guard settings.agentSessionAlerts else { sessionSamples.removeAll(); return }
        var next: [String: (Date, Int64)] = [:]
        for session in allAgentSessions where session.state == .working {
            let id = session.sessionKey
            let detail = DisplayLink.toolName(session.tool) + " · " + DisplayLink.project(session.cwd)
            if let (at, tokens) = sessionSamples[id], tokens > 0, now.timeIntervalSince(at) <= 300,
               session.tokens - tokens >= 1_000_000 {
                notify("burst" + id, L("会话 Token 快速增长", "Rapid session token growth"), detail)
            }
            if now.timeIntervalSince(session.changedAt) >= 1200 {
                notify("quiet" + id, L("会话 20 分钟无可见更新", "No session updates for 20 min"), detail)
            }
            if let sample = sessionSamples[id], now.timeIntervalSince(sample.0) < 150 { next[id] = sample }
            else { next[id] = (now, session.tokens) }
        }
        sessionSamples = next
    }

    private var syncWork: DispatchWorkItem?

    private func handleWake() {
        isAsleep = false
        DebugLog.log("系统已唤醒")
        // 网络恢复需要一点时间。
        Task { [weak self] in
            try? await Task.sleep(for: .seconds(4))
            guard let self else { return }
            for host in self.store.settings.hosts where host.enabled && self.autoPolls(host) { self.restart(host, pollNow: true) }
        }
    }

    /// 配置变化后调用（带防抖，避免在设置里打字时反复连接）：只重启有改动的主机。
    func sync() {
        syncWork?.cancel()
        let work = DispatchWorkItem { [weak self] in self?.syncNow() }
        syncWork = work
        DispatchQueue.main.asyncAfter(deadline: .now() + (loops.isEmpty ? 0 : 1.2), execute: work)
    }

    private var lastAutoRefresh: Bool?
    private var lastDefaultInterval: Int?

    /// 这台机器是否自动轮询（全局"仅手动刷新"或单台"暂停"时为 false）。
    func autoPolls(_ host: HostConfig) -> Bool {
        store.settings.autoRefresh && !host.paused
    }

    private func syncNow() {
        let hosts = store.settings.hosts.filter(\.enabled)
        let ids = Set(hosts.map(\.id))
        let allHostsByID = Dictionary(store.settings.hosts.map { ($0.id, $0) }, uniquingKeysWith: { x, _ in x })
        for id in runningConfig.keys where !ids.contains(id) {
            loops[id]?.cancel()
            pollGeneration[id] = nil
            runningChain[id] = nil
            appCache[id] = nil
            loops[id] = nil
            runningConfig[id] = nil
            snapshots[id] = nil
            agentFileCache[id] = nil
            remoteBucketsVersion[id] = nil
            remoteSnapCache[id] = nil
            remoteSessionsVersion &+= 1
            diskAlerted[id] = nil
        }
        // 全局开关 / 默认间隔变化：重新安排所有机器（打开自动刷新时立刻刷一次）。
        let globalChanged = lastAutoRefresh != nil
            && (lastAutoRefresh != store.settings.autoRefresh || lastDefaultInterval != store.settings.defaultInterval)
        let turnedOn = lastAutoRefresh == false && store.settings.autoRefresh
        lastAutoRefresh = store.settings.autoRefresh
        lastDefaultInterval = store.settings.defaultInterval

        for host in hosts {
            // 首次启动：暂停的机器完全不连接，直到用户手动刷新。
            guard let old = runningConfig[host.id] else { restart(host, pollNow: !host.paused); continue }
            // 只改了名称 / 静音 / 取消权限时不需要重新连接。
            var a = old, b = host
            a.displayName = ""; b.displayName = ""
            a.muted = false; b.muted = false; a.allowCancel = false; b.allowCancel = false
            a.paused = false; b.paused = false
            a.rememberPassword = false; b.rememberPassword = false
            let chain = SSHHosts.chain(host, in: allHostsByID)
            let chainChanged = runningChain[host.id].map { connectionKey($0) != connectionKey(chain) } ?? false
            runningChain[host.id] = chain
            if a != b || chainChanged {
                restart(host, pollNow: !host.paused)
            } else if old.paused != host.paused {
                // 暂停：停止循环；恢复：立刻刷新一次并继续。
                restart(host, pollNow: !host.paused)
            } else if globalChanged {
                restart(host, pollNow: turnedOn && !host.paused)
            } else {
                runningConfig[host.id] = host
            }
        }
    }

    /// 跳板机链里影响连接的字段。
    private func connectionKey(_ chain: [HostConfig]) -> [String] {
        chain.map { [$0.id.uuidString, $0.alias, $0.hostName, $0.user, "\($0.port ?? 0)", $0.identityFile,
                     $0.jumpHostID?.uuidString ?? "", $0.auth.rawValue].joined(separator: "|") }
    }

    /// 刷新全部（不包括已暂停的机器；暂停的机器只能在它自己的卡片上手动刷新）。
    func refreshAll() {
        for host in store.settings.hosts where host.enabled && !host.paused { restart(host, pollNow: true) }
    }

    /// AgentIsland 手动刷新：立刻重读本机 AI 用量与会话，并刷新开启了远端 AI Agent 的未暂停主机。
    func refreshAgentIsland() {
        guard store.settings.agentIslandEnabled else { return }
        agentRefreshNonce += 1
        displayLink?.agents.pollNow()
        for host in store.settings.hosts where host.enabled && !host.paused && host.readRemoteAgents {
            restart(host, pollNow: true)
        }
    }

    /// 手动刷新（暂停或"仅手动刷新"时也可以用）。
    func refresh(_ id: UUID) {
        if let host = store.host(id), host.enabled { restart(host, pollNow: true) }
    }

    func setPaused(_ id: UUID, _ paused: Bool) {
        guard let i = store.settings.hosts.firstIndex(where: { $0.id == id }) else { return }
        store.settings.hosts[i].paused = paused
        DebugLog.log("[\(store.settings.hosts[i].displayName)] \(paused ? "暂停" : "恢复")自动刷新")
        syncNow()
    }

    func setHostInterval(_ id: UUID, _ seconds: Int?) {
        guard let i = store.settings.hosts.firstIndex(where: { $0.id == id }) else { return }
        store.settings.hosts[i].interval = seconds
        syncNow()
    }

    func setGlobalInterval(_ seconds: Int) {
        store.settings.defaultInterval = seconds
        store.settings.autoRefresh = true
        syncNow()
    }

    func setAutoRefresh(_ on: Bool) {
        store.settings.autoRefresh = on
        DebugLog.log(on ? "开启自动刷新" : "切换为仅手动刷新")
        syncNow()
    }

    private func restart(_ host: HostConfig, pollNow: Bool) {
        loops[host.id]?.cancel()
        loops[host.id] = nil
        pollGeneration[host.id, default: 0] &+= 1
        runningConfig[host.id] = host
        failures[host.id] = 0
        diskCheckedAt[host.id] = nil
        if snapshots[host.id] == nil { snapshots[host.id] = HostSnapshot() }
        let id = host.id
        let auto = autoPolls(host)
        // 暂停或延后下一轮时，旧轮询已失去清除刷新状态的权限。
        if !pollNow, snapshots[id]?.isRefreshing == true { snapshots[id]?.isRefreshing = false }
        guard pollNow || auto else {
            DebugLog.log("[\(host.displayName)] " + (host.paused ? "已暂停自动刷新" : "全局为仅手动刷新"))
            return
        }
        DebugLog.log("[\(host.displayName)] " + (auto ? "启动轮询（间隔 \(store.interval(for: host))s）" : "手动刷新一次"))
        loops[id] = Task { [weak self] in
            var first = true
            while !Task.isCancelled {
                guard let self else { return }
                if !first || pollNow {
                    // 保险：如果错过了唤醒通知，睡眠标记最多保持 2 分钟。
                    if self.isAsleep, let t = self.asleepSince, Date().timeIntervalSince(t) > 120 {
                        DebugLog.log("睡眠标记超时，自动恢复轮询")
                        self.isAsleep = false
                    }
                    if !self.isAsleep {
                        await self.pollOnce(id)
                    } else {
                        DebugLog.log("[\(self.runningConfig[id]?.displayName ?? "?")] 系统睡眠中，跳过本次轮询")
                    }
                }
                first = false
                // 暂停 / 仅手动刷新：刷完这一次就停。
                guard let h = self.runningConfig[id], self.autoPolls(h) else { return }
                let delay = self.nextDelay(for: id)
                try? await Task.sleep(for: .seconds(delay))
            }
        }
    }

    /// 连续失败时指数退避（60s → 2m → 4m … 最多 15m），避免触发服务器的 fail2ban。
    private func nextDelay(for id: UUID) -> Double {
        guard let host = runningConfig[id] else { return 60 }
        if demo && DemoData.isDemoHost(host) { return 2 }
        let base = Double(store.interval(for: host))
        let n = failures[id] ?? 0
        guard n > 0 else { return base }
        return min(base * pow(2, Double(n - 1)), max(base, 900))
    }

    // MARK: - 轮询

    private func pollOnce(_ id: UUID) async {
        guard let host = runningConfig[id] else { return }
        if demo && DemoData.isDemoHost(host) {
            applyDemo(host)
            return
        }
        // 渲染预览图时不连接任何真实服务器（虚构的主机用 setPreviewSnapshot 给定状态）。
        if IslandPreview.active { return }
        let gen = (pollGeneration[id] ?? 0) &+ 1
        pollGeneration[id] = gen
        snapshots[id]?.isRefreshing = true
        if appCacheRules != ProgressRule.active {
            appCache = [:]
            appCacheRules = ProgressRule.active
        }
        let withDisk = Date().timeIntervalSince(diskCheckedAt[id] ?? .distantPast) >= Self.diskInterval
        let collectAgents = host.readRemoteAgents && store.settings.wantsRemoteAgents
        var scriptHost = host
        if !collectAgents { scriptHost.readRemoteAgents = false }
        let agentSigs = collectAgents ? (agentFileCache[id] ?? [:]).mapValues(\.sig) : [:]
        let result = await SSHRunner.run(host: host, remoteCommand: host.commands.shell,
                                         script: RemoteScript.build(for: scriptHost, appSignatures: (appCache[id] ?? [:]).compactMapValues(\.signature),
                                                                    agentSignatures: agentSigs,
                                                                    includeDisk: withDisk, alloc: allocQuery(host)))
        guard !Task.isCancelled else {
            if pollGeneration[id] == gen { snapshots[id]?.isRefreshing = false }
            return
        }

        var snap = snapshots[id] ?? HostSnapshot()
        snap.isRefreshing = false

        if let problem = SSHRunner.classify(result, host: host) {
            failures[id, default: 0] += 1
            snap.health = problem
            snapshots[id] = snap
            if case .needsLogin = problem {
                // 先登录远端的跳板机，再登录自己（都只在记住了密码时才会自动进行）
                for h in SSHHosts.jumpChain(host).reversed() + [host] { autoRelogin(h) }
            }
            DebugLog.log("[\(host.displayName)] 连接失败（第 \(failures[id] ?? 0) 次）：\(problem)  stderr=\(result.stderr.prefix(200))")
            return
        }

        let parsed = RemoteScript.parse(result.stdout)
        guard parsed.sawBegin else {
            failures[id, default: 0] += 1
            let err = (result.stderr + result.stdout).trimmingCharacters(in: .whitespacesAndNewlines)
            snap.health = .error(err.isEmpty ? L("远端 shell 没有输出（检查“远端 shell”设置）", "No output from the remote shell (check Remote Shell)") : String(err.prefix(120)))
            snapshots[id] = snap
            return
        }

        failures[id] = 0
        await ingest(host: host, parsed: parsed, latency: result.duration)
    }

    /// 处理一次成功的采样：更新状态、识别事件、记下运行中的任务。自检直接用样例输出调用它。
    func ingest(host: HostConfig, parsed: RemoteScript.Parsed, latency: TimeInterval) async {
        let id = host.id
        var snap = snapshots[id] ?? HostSnapshot()
        snap.isRefreshing = false
        let previous = snap
        snap = build(host: host, parsed: parsed, previous: previous)
        let listed = Self.jobsListed(host: host, parsed: parsed)
        snap.jobs = Self.jobsAfterPoll(built: snap.jobs, previous: previous.jobs, listed: listed)
        if listed {
            let prior = Dictionary(previous.jobs.map { ($0.id, $0) }, uniquingKeysWith: { first, _ in first })
            for index in snap.jobs.indices {
                let jobID = snap.jobs[index].id
                snap.jobs[index].trackRisk(previous: prior[jobID])
            }
        }
        snap.latency = latency
        snap.lastUpdate = Date()
        snap.health = .ok
        // 发布快照前同步更新版本，避免等待作业结算期间命中上一轮缓存。
        let bucketsChanged = snap.remoteAgents?.buckets != previous.remoteAgents?.buckets
        let sessionsChanged = snap.remoteAgents?.sessions != previous.remoteAgents?.sessions
        if bucketsChanged { remoteBucketsVersion[id, default: 0] &+= 1 }
        if sessionsChanged { remoteSessionsVersion &+= 1 }
        snapshots[id] = snap
        DebugLog.log("[\(host.displayName)] 轮询成功 \(String(format: "%.2fs", latency))：运行 \(snap.runningCount) 排队 \(snap.pendingCount)"
                     + (snap.jobs.isEmpty ? "" : " · " + snap.jobs.prefix(8).map { "\($0.id)(\($0.name.prefix(24)),\(Int($0.elapsed ?? -1))s)" }.joined(separator: " ")))
        await detectEvents(host: host, old: previous, new: snap)
        if host.readRemoteAgents && store.settings.wantsRemoteAgents {
            checkRemoteAgents(host: host, old: previous, new: snap)
            if store.settings.agentIslandEnabled && (bucketsChanged || cachedTodayAgentTokens == nil) {
                updateCachedTodayAgentTokens(useStoredLocal: true)
            }
            if sessionsChanged {
                displayLink?.sendAgents()
            }
        }
        // 关注的任务结束后自动取消关注（在提醒发出之后；列表没读全时不动）
        if listed { pruneStarred(host.id, keep: Set(snap.jobs.map(\.id))) }
        // 任务列表读全了才更新"上次看到的任务"（squeue 出错时列表是空的，不能当成全部结束）
        if host.watchJobs, !demo, listed {
            if previous.lastUpdate == nil { await recordEndedWhileAway(host: host, now: snap) }
            history.setActive(id, snap.jobs)
        }
        if listed, allocCache[id] != nil {
            let ids = Set(snap.jobs.flatMap { [$0.id] + ($0.array?.running.map(\.id) ?? []) })
            allocCache[id] = allocCache[id]?.filter { ids.contains($0.key) }
        }
        await initializeArrays(host: host)
    }

    /// 这次采样后的任务列表：没读全时（squeue / qstat / 进程列表出错）沿用上一份，
    /// 否则会把所有任务当成已经结束、弹出结束提醒。出错的原因照常显示在警告里。
    nonisolated static func jobsAfterPoll(built: [RemoteJob], previous: [RemoteJob], listed: Bool) -> [RemoteJob] {
        listed ? built : previous
    }

    /// 这次采样的任务列表是否完整：远端脚本里列任务的段（作业队列 / 进程列表 / 手动监听的进程）都有输出且成功了。
    /// 段的条件和 RemoteScript.build 一致；关闭了"监控任务"时没有这些段，进度文件照常更新。
    nonisolated static func jobsListed(host: HostConfig, parsed: RemoteScript.Parsed) -> Bool {
        var names: [String] = []
        if host.watchJobs {
            switch host.kind {
            case .slurm: names = ["squeue"]
            case .pbs: names = ["qstat"]
            case .direct: names = ["procs"]
            }
            if host.kind.isScheduler && host.slurmAlsoProcesses { names.append("procs") }
        }
        if host.kind == .direct, host.watched.contains(where: { Int($0.pid) != nil }) { names.append("watch") }
        return names.allSatisfy { parsed.sections[$0]?.exitCode == 0 }
    }

    /// 当前处于活跃状态且开启了远端 Agent 采集的服务器及其数据（按设置页顺序）。
    var remoteAgentHosts: [(id: UUID, name: String, data: RemoteAgentData)] {
        guard store.settings.wantsRemoteAgents else { return [] }
        return store.settings.hosts.compactMap { host in
            guard host.enabled, host.readRemoteAgents, let data = snapshots[host.id]?.remoteAgents,
                  !data.buckets.isEmpty || !data.sessions.isEmpty else { return nil }
            return (host.id, host.displayName, data)
        }
    }

    /// 远端服务器采集到的只读 AI Agent 会话（带主机名与主机 ID）。读取时按当前墙钟衰减过期状态。
    var remoteAgentSessions: [AgentSession] {
        let now = Date()
        return remoteAgentHosts.flatMap { id, name, data in
            data.sessions.compactMap { raw -> AgentSession? in
                guard let s = Self.decayRemoteAgentSession(raw, now: now) else { return nil }
                return AgentSession(
                    tool: s.tool, id: s.id, cwd: s.cwd, title: s.title,
                    state: AgentSession.State(rawValue: s.state) ?? .done,
                    message: "", changedAt: s.changedAt, hostName: name, hostID: id,
                    model: s.model, tokens: s.tokens
                )
            }
        }
    }

    /// 本地 + 远端全部 AI Agent 会话，按需要确认 > 运行中 > 出错 > 已完成排序。
    var allAgentSessions: [AgentSession] {
        let now = Date()
        let local = demo ? DemoData.agentSessions : (displayLink?.agents.list ?? [])
        var hasher = Hasher()
        hasher.combine(displayLink?.agents.listVersion)
        for h in store.settings.hosts where h.enabled && h.readRemoteAgents {
            hasher.combine(h.id)
            hasher.combine(h.displayName)
        }
        hasher.combine(store.settings.wantsRemoteAgents)
        let localSig = hasher.finalize()
        if let c = cachedAllSessions, c.remoteVer == remoteSessionsVersion, c.localSig == localSig, now < c.nextDecay {
            return c.list
        }
        let order: [AgentSession.State: Int] = [.attention: 0, .working: 1, .error: 2, .done: 3]
        var nextDecay = now.addingTimeInterval(60)
        let remotes: [AgentSession] = remoteAgentHosts.flatMap { id, name, data in
            data.sessions.compactMap { raw -> AgentSession? in
                let age = now.timeIntervalSince(raw.changedAt)
                if raw.state == "working", age < 300 { nextDecay = min(nextDecay, raw.changedAt.addingTimeInterval(300)) }
                else if raw.state == "attention", age < 1800 { nextDecay = min(nextDecay, raw.changedAt.addingTimeInterval(1800)) }
                if age < 7200 { nextDecay = min(nextDecay, raw.changedAt.addingTimeInterval(7200)) }
                guard let s = Self.decayRemoteAgentSession(raw, now: now) else { return nil }
                return AgentSession(
                    tool: s.tool, id: s.id, cwd: s.cwd, title: s.title,
                    state: AgentSession.State(rawValue: s.state) ?? .done,
                    message: "", changedAt: s.changedAt, hostName: name, hostID: id,
                    model: s.model, tokens: s.tokens
                )
            }
        }
        let sorted = (local + remotes).sorted {
            (order[$0.state] ?? 9, -$0.changedAt.timeIntervalSince1970) < (order[$1.state] ?? 9, -$1.changedAt.timeIntervalSince1970)
        }
        cachedAllSessions = (remoteSessionsVersion, localSig, max(now.addingTimeInterval(0.25), nextDecay), sorted)
        return sorted
    }

    /// 启动后第一次连上服务器：上次退出时还在运行 / 排队、现在不在了的任务，补记到历史里（不弹提醒）。
    /// Slurm 作业用 sacct 查结果；查不到时记成"已结束"（不知道成功与否），结束时间按上次看到它的时间。
    private func recordEndedWhileAway(host: HostConfig, now: HostSnapshot) async {
        let current = Set(now.jobs.map(\.id))
        let gone = history.activeJobs(for: host.id).filter { !current.contains($0.id) }
        guard !gone.isEmpty else { return }
        var finals: [String: (state: JobState, raw: String, elapsed: TimeInterval?, exit: String)] = [:]
        var allocs: [String: JobAlloc] = [:]
        let slurmIDs = gone.filter(\.slurm).map(\.id).filter { !$0.contains("[") }
        if !slurmIDs.isEmpty, !sacctUnsupported.contains(host.id) {
            let r = await SSHRunner.run(host: host, remoteCommand: host.commands.shell,
                                        script: RemoteScript.sacctScript(for: host, jobIDs: slurmIDs), timeout: 20)
            if let sec = RemoteScript.parse(r.stdout).sections["sacct"] {
                finals = Parsers.sacct(sec.lines)
                allocs = Parsers.sacctAllocs(sec.lines)
            }
        }
        recordEndedWhileAway(host: host, gone: gone, finals: finals, allocs: allocs)
    }

    /// 查询结果与历史写入分开，便于用本地样例验证重启后的补记，不连接服务器。
    func recordEndedWhileAway(host: HostConfig, gone: [HistoryStore.ActiveJob],
                              finals: [String: (state: JobState, raw: String, elapsed: TimeInterval?, exit: String)],
                              allocs: [String: JobAlloc] = [:]) {
        history.performBatch {
            costs.performBatch {
                for j in gone.reversed() {
                    let f = finals[j.id]
                    // 数组的主编号在 sacct 里没有单独一行，按元素统计
                    let elems = finals.filter { $0.key.hasPrefix(j.id + "_") && !$0.key.contains("[") }
                    var state = f.map { $0.state.isActive ? HistoryEntry.endedUnknown : $0.raw } ?? HistoryEntry.endedUnknown
                    var note = L("ServerIsland 未运行时结束", "ended while ServerIsland wasn't running")
                    if f == nil, j.arrayTotal != nil || !elems.isEmpty {
                        let c = Self.arrayCounts(elems.values.map(\.state), expectedTotal: j.arrayTotal ?? 0)
                        // 旧记录没有总数时无法确认 sacct 是否漏了元素，不能仅凭返回的几条记录判成功。
                        let accurate = (j.arrayTotal ?? 0) > 0 && c.unknown == 0
                        state = Self.arrayOutcome(failed: c.failed, accurate: accurate).state
                        note = L("数组 ", "array ") + "\(c.done)✓ \(c.failed)✗ · "
                            + (accurate ? "" : L("结果未确认 · ", "results unconfirmed · ")) + note
                    }
                    history.record(host.id, HistoryEntry(id: j.id, name: j.name, state: state, elapsed: f?.elapsed ?? j.elapsed,
                                                         endedAt: j.seenAt, exitCode: f?.exit, note: note, dir: j.dir))
                    // 数组只在运行时按元素记费用，这里不补
                    if j.slurm, j.arrayTotal == nil, elems.isEmpty {
                        recordCost(host: host, id: j.id, name: j.name, partition: j.partition, alloc: JobAlloc.best(final: allocs[j.id], seen: j.alloc),
                                   nodes: j.nodes, seconds: f?.elapsed ?? j.elapsed, endedAt: j.seenAt)
                    }
                }
            }
        }
        DebugLog.log("[\(host.displayName)] 补记 ServerIsland 未运行时结束的任务：\(gone.map(\.id).joined(separator: " "))")
    }

    private func build(host: HostConfig, parsed: RemoteScript.Parsed, previous: HostSnapshot) -> HostSnapshot {
        var snap = HostSnapshot()
        var warnings: [String] = []

        func check(_ name: String, label: String) -> RemoteScript.Section? {
            guard let sec = parsed.sections[name] else { return nil }
            if let rc = sec.exitCode, rc != 0 {
                let msg = sec.lines.last { !$0.isEmpty } ?? L("退出码 \(rc)", "exit code \(rc)")
                warnings.append("\(label)：\(msg.prefix(90))")
            }
            return sec
        }

        if let sec = check("cpu", label: "CPU") {
            let r = Parsers.cpu(sec.lines)
            snap.metrics.cores = r.cores
            snap.metrics.load1 = r.load1
            if let s = r.sample {
                if let prev = cpuSamples[host.id], s.total > prev.total {
                    snap.metrics.cpuPercent = (s.busy - prev.busy) / (s.total - prev.total) * 100
                } else if let l = r.load1, let c = r.cores, c > 0 {
                    snap.metrics.cpuPercent = min(l / Double(c) * 100, 100)
                }
                cpuSamples[host.id] = s
            }
        }
        if let sec = check("mem", label: L("内存", "Memory")), let m = Parsers.memory(sec.lines) {
            snap.metrics.memoryUsed = m.used
            snap.metrics.memoryTotal = m.total
        }
        if host.showGPU, let sec = check("gpu", label: "GPU"), !sec.notAvailable {
            snap.gpus = Parsers.gpus(sec.lines)
        }

        let apps = resolveApps(host.id, parsed.sections["apps"].map { AppDetectors.parse($0.lines) })
        var jobs: [RemoteJob] = []
        switch host.kind {
        case .slurm, .pbs:
            // PBS 的 qstat 输出在远端已经转换成 squeue 的格式（见 RemoteScript.pbsFunction）。
            let queue = host.kind == .pbs ? "qstat" : "squeue"
            if let sec = check(queue, label: queue) {
                jobs = Parsers.squeue(sec.exitCode == 0 ? sec.lines : [])
            }
            // 单机 Slurm：同时列出不经过 Slurm 直接运行的进程（属于作业的进程已由作业行显示）。
            if host.slurmAlsoProcesses, let sec = check("procs", label: L("进程", "Processes")) {
                var gpuMem: [String: Double] = [:]
                if let g = parsed.sections["gpuapps"], !g.notAvailable { gpuMem = Parsers.gpuApps(g.lines) }
                let inJobs = Set((parsed.sections["slurmpids"]?.lines ?? []).map { $0.trimmingCharacters(in: .whitespaces) })
                let jobIDs = Set(jobs.map(\.id))
                let procs = Parsers.processes(sec.lines, filter: host.processFilter, exclude: host.processExclude, gpuMem: gpuMem,
                                              alwaysInclude: Set(apps.keys).subtracting(jobIDs))
                jobs += procs.filter { !inJobs.contains($0.id) }
            }
        case .direct:
            if let sec = check("procs", label: L("进程", "Processes")) {
                var gpuMem: [String: Double] = [:]
                if let apps = parsed.sections["gpuapps"], !apps.notAvailable { gpuMem = Parsers.gpuApps(apps.lines) }
                jobs = Parsers.processes(sec.lines, filter: host.processFilter, exclude: host.processExclude, gpuMem: gpuMem,
                                         alwaysInclude: Set(apps.keys))
            }
        }

        // 手动监听的进程：不受过滤规则影响。
        if host.kind == .direct, !host.watched.isEmpty, let sec = parsed.sections["watch"] {
            let all = Parsers.processes(sec.lines, filter: "", gpuMem: [:])
            for w in host.watched {
                guard var p = all.first(where: { $0.id == w.pid }) else { continue }
                // PID 被复用（启动时间对不上）就当作原进程已经结束。
                if let started = w.startedAt, let e = p.elapsed,
                   abs(Date().addingTimeInterval(-e).timeIntervalSince(started)) > 30 { continue }
                if let i = jobs.firstIndex(where: { $0.id == w.pid }) {
                    jobs[i].watched = true
                } else {
                    p.watched = true
                    p.name = w.name.isEmpty ? p.name : w.name
                    jobs.append(p)
                }
            }
        }
        // 工作目录：记到每个任务上（写进历史记录）；设了"只看这些目录"时再按目录过滤（手动监听的进程不受影响）。
        if host.watchJobs {
            jobs = applyWorkdirs(host: host, jobs: jobs, section: parsed.sections["workdirs"])
        }
        if host.showDisk {
            if let sec = parsed.sections["disk"] {
                if sec.exitCode == 0 { snap.disks = Parsers.disks(sec.lines) }
                diskCheckedAt[host.id] = Date()
            } else {
                snap.disks = previous.disks   // 这一轮没查磁盘
            }
        }

        if let sec = parsed.sections["progress"] {
            let staleCutoff = Date().addingTimeInterval(-36 * 3600)
            for entry in Parsers.progress(sec.lines) {
                if let u = entry.updated, u < staleCutoff { continue }
                if let jid = entry.jobID, let i = jobs.firstIndex(where: { $0.id == jid }) {
                    jobs[i].progress = entry.progress
                    jobs[i].message = entry.message
                    if jobs[i].source == .slurm, entry.name != entry.id { jobs[i].name = entry.name }
                } else {
                    var job = RemoteJob(id: "file:" + entry.id, name: entry.name,
                                        state: entry.failed ? .failed : (entry.done ? .completed : .running),
                                        source: .progressFile)
                    job.progress = entry.done ? 1 : entry.progress
                    job.message = entry.message
                    if let u = entry.updated { job.detail = L("更新于 ", "updated ") + Format.relative(u) }
                    jobs.append(job)
                }
            }
        }
        if host.readRemoteAgents && store.settings.wantsRemoteAgents {
            if let sec = parsed.sections["agents"], sec.exitCode == 0 {
                snap.remoteAgents = resolveRemoteAgents(host.id, Parsers.remoteAgents(sec.lines))
            } else {
                snap.remoteAgents = previous.remoteAgents.map { Self.decayRemoteAgents($0) }
            }
        } else {
            agentFileCache[host.id] = nil
        }

        // 计算软件进度（NEP / GPUMD）：合并到对应任务，用两次采样估算速度和剩余时间。
        if !apps.isEmpty {
            for i in jobs.indices {
                guard var app = apps[jobs[i].id] else { continue }
                applyAppRate(host: host, jobID: jobs[i].id, &app)
                jobs[i].app = app
                if let f = app.fraction { jobs[i].progress = f }
                jobs[i].eta = app.eta
                var msg = app.title + " · " + app.summary
                if let u = app.updatedAt, !app.finished {
                    let quiet = Date().timeIntervalSince(u)
                    if quiet > max(600, Double(store.interval(for: host)) * 5) {
                        msg = L("⚠︎ \(Format.shortDuration(quiet)) 没有新输出 · ", "⚠︎ no output for \(Format.shortDuration(quiet)) · ") + msg
                    }
                }
                jobs[i].message = msg
            }
        }
        if host.kind.isScheduler {
            if let sec = parsed.sections["alloc"] {
                allocCache[host.id, default: [:]].merge(Parsers.allocs(sec.lines)) { _, new in new }
            }
            if let cache = allocCache[host.id] {
                for i in jobs.indices where jobs[i].source == .slurm { jobs[i].alloc = cache[jobs[i].id] }
            }
            jobs = Parsers.groupArrays(jobs)
            for i in jobs.indices { if jobs[i].array != nil { applyTrack(host: host.id, &jobs[i]) } }
        }
        snap.jobs = jobs.sorted { order($0) < order($1) }
        snap.warnings = Array(warnings.prefix(2))
        return snap
    }

    /// 合并本轮远端新增/修改（`F`）与未变化（`K`）的 Agent 文件缓存，并按本机时间衰减过期会话。
    private func resolveRemoteAgents(_ id: UUID, _ parsed: RemoteAgentData) -> RemoteAgentData {
        let res = Self.resolveRemoteAgents(cache: agentFileCache[id], parsed: parsed)
        agentFileCache[id] = res.cache
        return res.data
    }

    nonisolated static func resolveRemoteAgents(cache: [String: RemoteAgentFile]?, parsed: RemoteAgentData,
                                                now: Date = Date()) -> (data: RemoteAgentData, cache: [String: RemoteAgentFile]) {
        if parsed.files.isEmpty && parsed.keptPaths.isEmpty {
            return (decayRemoteAgents(parsed, now: now), cache ?? [:])
        }
        var nextCache: [String: RemoteAgentFile] = [:]
        for path in parsed.keptPaths {
            if let old = cache?[path] { nextCache[path] = old }
        }
        for file in parsed.files {
            nextCache[file.path] = file
        }
        struct BKey: Hashable { var tool: String; var hourUTC: String; var model: String }
        var bucketMap: [BKey: RemoteAgentBucket] = [:]
        var sessMap: [String: RemoteAgentSession] = [:]
        for file in nextCache.values {
            for b in file.buckets {
                let k = BKey(tool: b.tool, hourUTC: b.hourUTC, model: b.model)
                if var cur = bucketMap[k] {
                    cur.calls += b.calls
                    cur.inputTokens += b.inputTokens
                    cur.outputTokens += b.outputTokens
                    cur.cacheReadTokens += b.cacheReadTokens
                    cur.cacheWriteTokens += b.cacheWriteTokens
                    bucketMap[k] = cur
                } else {
                    bucketMap[k] = b
                }
            }
            for rawSess in file.sessions {
                guard let decayed = decayRemoteAgentSession(rawSess, now: now) else { continue }
                let sk = decayed.tool + "|" + decayed.id
                if let existing = sessMap[sk], existing.changedAt >= decayed.changedAt { continue }
                sessMap[sk] = decayed
            }
        }
        let buckets = bucketMap.values.sorted {
            ($0.tool, $0.hourUTC, $0.model) < ($1.tool, $1.hourUTC, $1.model)
        }
        let sessions = Array(sessMap.values.sorted { $0.changedAt > $1.changedAt }.prefix(24))
        return (RemoteAgentData(buckets: buckets, sessions: sessions), nextCache)
    }

    nonisolated static func decayRemoteAgents(_ data: RemoteAgentData, now: Date = Date()) -> RemoteAgentData {
        var copy = data
        copy.sessions = data.sessions.compactMap { decayRemoteAgentSession($0, now: now) }
            .sorted { $0.changedAt > $1.changedAt }
        return copy
    }

    nonisolated static func decayRemoteAgentSession(_ s: RemoteAgentSession, now: Date = Date()) -> RemoteAgentSession? {
        let age = now.timeIntervalSince(s.changedAt)
        guard age < 7200 else { return nil }
        var copy = s
        if s.state == "working", age >= 300 {
            copy.state = "done"
        } else if s.state == "attention", age >= 1800 {
            copy.state = "done"
        }
        return copy
    }

    /// 服务器说文件没变（`same=1`）的目录换成上次的结果，再记下这一轮带签名的结果。
    private func resolveApps(_ id: UUID, _ parsed: [String: AppProgress]?) -> [String: AppProgress] {
        guard let parsed else { appCache[id] = nil; return [:] }
        let old = appCache[id] ?? [:]
        var out: [String: AppProgress] = [:], cache: [String: AppProgress] = [:]
        for (jobID, p) in parsed {
            let app = p.unchanged ? old[p.dir] : p
            guard let app else { continue }
            out[jobID] = app
            if app.signature != nil { cache[app.dir] = app }
        }
        appCache[id] = cache
        return out
    }

    /// 工作目录和目录过滤。工作目录按任务号缓存：某一次没查到（网络抖动、刚提交的作业）时沿用上次的结果，
    /// 不会让任务忽隐忽现、误发"已结束"的提醒。设了目录过滤时，查不到目录的任务不显示。
    private func applyWorkdirs(host: HostConfig, jobs: [RemoteJob], section: RemoteScript.Section?) -> [RemoteJob] {
        var cache = workdirCache[host.id] ?? WorkdirCache()
        if let section {
            let r = Parsers.workdirs(section.lines)
            if let h = r.home { cache.home = h }
            for (k, v) in r.dirs { cache.dirs[k] = v }
        }
        // 只保留当前还在列表里的，缓存不会越积越大。
        let ids = Set(jobs.map(\.id))
        cache.dirs = cache.dirs.filter { ids.contains($0.key) }
        workdirCache[host.id] = cache
        var jobs = jobs
        for i in jobs.indices where jobs[i].workdir == nil { jobs[i].workdir = cache.dirs[jobs[i].id] }
        guard !host.pathPrefixes.isEmpty else { return jobs }
        return jobs.filter { job in
            if job.source == .progressFile || job.watched { return true }
            guard let dir = cache.dirs[job.id] else { return false }
            return Parsers.pathMatches(dir, prefixes: host.pathPrefixes, home: cache.home)
        }
    }

    /// 每秒推进量：与上次采样比较，指数平滑；数字倒退（续训 / 重跑）时重置。
    private func applyAppRate(host: HostConfig, jobID: String, _ app: inout AppProgress) {
        let key = host.id.uuidString + "|" + jobID + "|" + app.dir
        guard let cur = app.current else { return }
        let now = Date()
        if var st = appRates[key] {
            if cur < st.current {
                st = AppRateState(current: cur, at: now, rate: nil)
            } else if cur > st.current, now.timeIntervalSince(st.at) >= 2 {
                let r = (cur - st.current) / now.timeIntervalSince(st.at)
                st.rate = st.rate.map { $0 * 0.5 + r * 0.5 } ?? r
                st.current = cur
                st.at = now
            }
            appRates[key] = st
            app.rate = st.rate
        } else {
            appRates[key] = AppRateState(current: cur, at: now, rate: nil)
        }
    }

    func applyTrack(host: UUID, _ job: inout RemoteJob) {
        guard var a = job.array else { return }
        let key = arrayKey(host, a.baseID)
        var t = arrayTracks[key] ?? ArrayTrack()
        t.total = max(t.total, t.done + t.failed + a.running.count + a.pending)
        arrayTracks[key] = t
        a.done = t.done; a.failed = t.failed; a.total = t.total; a.accurate = t.accurate
        job.array = a
        job.detail = L("运行 \(a.running.count) · 排队 \(a.pending)", "\(a.running.count) running · \(a.pending) pending") + (a.failed > 0 ? L(" · 失败 \(a.failed)", " · \(a.failed) failed") : "")
    }

    /// 第一次看到某个数组时，用 sacct 补上 ServerIsland 启动前就结束了的元素。
    private func initializeArrays(host: HostConfig) async {
        guard let snap = snapshots[host.id] else { return }
        let bases = snap.jobs.compactMap(\.array).map(\.baseID)
            .filter { !(arrayTracks[arrayKey(host.id, $0)]?.initialized ?? false) }
        guard !bases.isEmpty else { return }
        for base in bases { arrayTracks[arrayKey(host.id, base), default: ArrayTrack()].initialized = true }
        guard !sacctUnsupported.contains(host.id) else { return }
        let r = await SSHRunner.run(host: host, remoteCommand: host.commands.shell,
                                    script: RemoteScript.sacctScript(for: host, jobIDs: bases), timeout: 25)
        guard let sec = RemoteScript.parse(r.stdout).sections["sacct"], sec.exitCode == 0 else { return }
        let finals = Parsers.sacct(sec.lines)
        for base in bases {
            let key = arrayKey(host.id, base)
            var t = arrayTracks[key] ?? ArrayTrack()
            let mine = finals.filter { $0.key.hasPrefix(base + "_") && !$0.key.contains("[") }
            t.done = mine.values.filter { $0.state == .completed }.count
            t.failed = mine.values.filter { [.failed, .timeout, .cancelled].contains($0.state) }.count
            t.accurate = true
            arrayTracks[key] = t
        }
        refreshTracks(host.id)
    }

    /// 计数变化后，把最新的累计值写回当前快照。
    private func refreshTracks(_ id: UUID) {
        guard var snap = snapshots[id] else { return }
        for i in snap.jobs.indices where snap.jobs[i].array != nil { applyTrack(host: id, &snap.jobs[i]) }
        snapshots[id] = snap
    }

    private func order(_ j: RemoteJob) -> Int {
        if j.watched && j.state == .running { return -1 }
        switch j.state {
        case .running, .completing: return 0
        case .pending: return 1
        default: return 2
        }
    }

    // MARK: - 事件识别

    private func detectEvents(host: HostConfig, old: HostSnapshot, new: HostSnapshot) async {
        // 第一次成功采样时不产生事件。
        guard old.lastUpdate != nil else { return }
        var batch: [IslandEvent] = []
        defer {
            showCompleted(host.id, old: old.jobs, events: batch)
            flush(batch, host: host)
        }
        checkDisks(host: host, new: new, batch: &batch)
        for job in new.jobs where job.overrunSamples == 3 {
            guard let extra = job.overrun, let eta = job.eta,
                  old.jobs.first(where: { $0.id == job.id })?.overrunSamples == 2 else { continue }
            let detail = L("预计还需 ", "ETA ") + Format.shortDuration(eta)
                + L(" · 时限剩余 ", " · time left ") + Format.shortDuration(eta - extra)
                + L(" · 预计超出 ", " · over by ") + Format.shortDuration(extra)
            var info = PushInfo(job: job)
            info.appNote = detail
            batch.append(.init(kind: .warning, title: job.name + L(" 可能超时", " may time out"),
                               subtitle: detail, hostName: host.displayName, hostID: host.id, jobID: job.id, push: info))
        }
        checkStalledJobs(host: host, new: new, batch: &batch)
        let newByID = Dictionary(new.jobs.map { ($0.id, $0) }, uniquingKeysWith: { a, _ in a })

        var vanished: [RemoteJob] = []
        var arrayElementsDone: [(base: String, job: RemoteJob)] = []
        var arraysFinished: [RemoteJob] = []
        for job in old.jobs where job.state.isActive {
            if let a = job.array {
                // 数组：按元素比较；排队范围的编号变化（123_[7-99] -> 123_[8-99]）不算"消失"。
                if let now = newByID[job.id], let na = now.array {
                    let still = Set(na.running.map(\.id))
                    for e in a.running where !still.contains(e.id) { arrayElementsDone.append((a.baseID, e)) }
                } else {
                    for e in a.running { arrayElementsDone.append((a.baseID, e)) }
                    arraysFinished.append(job)
                }
                continue
            }
            if let now = newByID[job.id] {
                if job.state == .pending && now.state == .running {
                    var p = PushInfo(job: now)
                    p.elapsed = nil
                    if let first = now.detail.components(separatedBy: " · ").first, !first.isEmpty, !first.hasPrefix("("), first != now.partition {
                        p.nodeList = first
                    }
                    batch.append(.init(kind: .started, title: L("\(now.name) 开始运行", "\(now.name) started"), subtitle: now.detail, hostName: host.displayName, hostID: host.id, jobID: now.id, push: p))
                } else if job.source == .progressFile, now.state == .completed {
                    var p = PushInfo(job: now)
                    p.note = now.message
                    batch.append(.init(kind: .finished, title: L("\(now.name) 已完成", "\(now.name) finished"), subtitle: now.message ?? "", hostName: host.displayName, hostID: host.id, jobID: now.id, push: p))
                } else if job.source == .progressFile, now.state == .failed {
                    var p = PushInfo(job: now)
                    p.note = now.message
                    batch.append(.init(kind: .failed, title: L("\(now.name) 失败", "\(now.name) failed"), subtitle: now.message ?? "", hostName: host.displayName, hostID: host.id, jobID: now.id, push: p))
                }
            } else if job.source == .slurm || job.watched || (job.elapsed ?? 0) >= 30 {
                // 很短的进程（运行不到 30 秒）来去很正常，不打扰。
                vanished.append(job)
                DebugLog.log("[\(host.displayName)] 任务结束：\(job.id) \(job.name)")
            } else {
                DebugLog.log("[\(host.displayName)] 忽略短进程结束：\(job.id) \(job.name)（\(Int(job.elapsed ?? 0))s）")
            }
        }
        if !arrayElementsDone.isEmpty || !arraysFinished.isEmpty {
            await handleArrays(host: host, elements: arrayElementsDone, finished: arraysFinished, batch: &batch)
        }
        guard !vanished.isEmpty else { return }

        let slurmJobs = vanished.filter { $0.source == .slurm }
        var finals: [String: (state: JobState, raw: String, elapsed: TimeInterval?, exit: String)] = [:]
        var finalAllocs: [String: JobAlloc] = [:]
        if !slurmJobs.isEmpty {
            // 只在作业从队列中消失时调用一次 sacct（sacct 查数据库，比 squeue 更重）。
            let r = await SSHRunner.run(host: host, remoteCommand: host.commands.shell,
                                        script: RemoteScript.sacctScript(for: host, jobIDs: slurmJobs.map(\.id)), timeout: 20)
            if let sec = RemoteScript.parse(r.stdout).sections["sacct"] {
                finals = Parsers.sacct(sec.lines)
                finalAllocs = Parsers.sacctAllocs(sec.lines)
            }
            // 作业刚离开队列时 sacct 可能还没写入最终状态（仍是 RUNNING / COMPLETING），稍等再查一次。
            let unsettled = slurmJobs.filter { finals[$0.id]?.state.isActive ?? false }
            if !unsettled.isEmpty {
                try? await Task.sleep(for: .seconds(20))
                let r2 = await SSHRunner.run(host: host, remoteCommand: host.commands.shell,
                                             script: RemoteScript.sacctScript(for: host, jobIDs: unsettled.map(\.id)), timeout: 20)
                if let sec = RemoteScript.parse(r2.stdout).sections["sacct"] {
                    for (k, v) in Parsers.sacct(sec.lines) { finals[k] = v }
                    finalAllocs.merge(Parsers.sacctAllocs(sec.lines)) { _, new in new }
                }
            }
        }

        var pendingHistory: [HistoryEntry] = []
        var pendingFailures: [(jobID: String, dir: String?)] = []
        var slurmCosts: [String: Double?] = [:]
        costs.performBatch {
            for job in vanished where job.source == .slurm {
                let f = finals[job.id]
                let alloc = JobAlloc.best(final: finalAllocs[job.id], seen: job.alloc)
                slurmCosts[job.id] = recordCost(host: host, id: job.id, name: job.name, partition: job.partition,
                                                alloc: alloc, nodes: job.nodes, seconds: f?.elapsed ?? job.elapsed)
            }
        }

        for job in vanished {
            switch job.source {
            case .slurm:
                let f = finals[job.id]
                let alloc = JobAlloc.best(final: finalAllocs[job.id], seen: job.alloc)
                let cost = slurmCosts[job.id] ?? nil
                var p = PushInfo(job: job)
                p.setAlloc(alloc)
                p.cost = cost.map { Billing.money($0, currency: store.settings.currency) }
                if let f {
                    p.state = f.raw
                    p.exitCode = f.exit.isEmpty ? nil : f.exit
                    if let e = f.elapsed { p.elapsed = e }
                }
                // 已确认完成但末次采样未到终点时补读一次，目录已被其他任务复用时跳过。
                var last = job.app
                var verified = job.app?.finished == true
                if let app = job.app, f == nil || (f?.state == .completed && !app.finished),
                   !new.jobs.contains(where: { $0.app?.dir == app.dir || $0.workdir == app.dir }) {
                    let r = await SSHRunner.run(host: host, remoteCommand: host.commands.shell,
                                                script: AppDetectors.finalStateScript(id: job.id, dir: app.dir), timeout: 15)
                    if let fresh = AppDetectors.parse(r.stdout.components(separatedBy: "\n"))[job.id],
                       fresh.kind == app.kind, (fresh.current ?? 0) >= (app.current ?? 0) { last = fresh; verified = true }
                }
                if f == nil, let app = job.app, let final = last {
                    let canJudge = verified && final.canJudge
                    let done = final.finished
                    let pos = final.current.map(AppProgress.compact) ?? "?"
                    let tot = final.total.map(AppProgress.compact) ?? "?"
                    let posText = final.total == nil ? "\(pos) \(final.unit)" : "\(pos)/\(tot) \(final.unit)"
                    pendingHistory.append(HistoryEntry(id: job.id, name: job.name, state: done ? "COMPLETED" : (canJudge ? "FAILED" : HistoryEntry.endedUnknown),
                                                       elapsed: job.elapsed, endedAt: Date(), exitCode: nil,
                                                       note: L("按 \(final.title) 输出判断：\(posText)", "from \(final.title) output: \(posText)"),
                                                       dir: job.workdir ?? app.dir, result: final.resultSummary, speed: job.app?.speedLabel, gpus: alloc?.gpus))
                    if !done && canJudge { pendingFailures.append((job.id, job.workdir ?? app.dir)) }
                    p.app = final.resultSummary
                    if !done { p.appNote = Self.appStopNote(final) }
                    p.note = L("集群没有作业记录，按 \(final.title) 的输出判断", "no job accounting; judged from \(final.title) output")
                    batch.append(.init(kind: done ? .finished : (canJudge ? .failed : .info),
                                       title: "\(job.name) " + (done ? L("已完成", "finished") : (canJudge ? L("提前结束", "ended early") : L("已离开队列", "left the queue"))),
                                       subtitle: "\(final.title) \(posText) · #\(job.id)",
                                       hostName: host.displayName, hostID: host.id, jobID: job.id, push: p))
                    continue
                }
                let outcome = Self.slurmOutcome(f)
                var note: String?
                if let f, f.state.isActive {
                    note = L("sacct 仍显示 \(f.raw)，结果未确认", "sacct still shows \(f.raw); result unconfirmed")
                } else if f == nil {
                    note = L("sacct 不可用，按离开队列记录", "no sacct; recorded when it left the queue")
                }
                pendingHistory.append(HistoryEntry(id: job.id, name: job.name, state: outcome.state,
                                                   elapsed: f?.elapsed ?? job.elapsed, endedAt: Date(),
                                                   exitCode: f?.exit, note: note, dir: job.workdir ?? job.app?.dir, result: last?.resultSummary, speed: job.app?.speedLabel, gpus: alloc?.gpus))
                if let app = last { p.app = app.resultSummary }
                let elapsed = f?.elapsed ?? job.elapsed
                let time = elapsed.map { L("用时 ", "took ") + Format.duration($0) } ?? ""
                if outcome.kind == .failed, let app = job.app { p.appNote = Self.appStopNote(app) }
                if outcome.kind == .failed { pendingFailures.append((job.id, job.workdir ?? job.app?.dir)) }
                if outcome.kind != .failed { p.state = nil; p.exitCode = nil }
                switch outcome.kind {
                case .failed:
                    batch.append(.init(kind: .failed, title: "\(job.name) \(f?.state.label ?? "")",
                               subtitle: [f?.raw.capitalized ?? "", time].filter { !$0.isEmpty }.joined(separator: " · "),
                               hostName: host.displayName, hostID: host.id, jobID: job.id, push: p))
                case .finished:
                    batch.append(.init(kind: .finished, title: L("\(job.name) 已完成", "\(job.name) finished"),
                                       subtitle: time, hostName: host.displayName, hostID: host.id, jobID: job.id, push: p))
                default:
                    // 只知道离开了队列，不能断定成功。
                    let why = f == nil ? L("集群未开启作业记录，无法确认成功或失败", "no job accounting; result unknown")
                                       : L("作业记录显示 \(f!.raw)，无法确认成功或失败", "accounting shows \(f!.raw); result unknown")
                    p.note = why
                    batch.append(.init(kind: .info, title: L("\(job.name) 已离开队列", "\(job.name) left the queue"),
                                       subtitle: [why, time].filter { !$0.isEmpty }.joined(separator: " · "),
                                       hostName: host.displayName, hostID: host.id, jobID: job.id, push: p))
                }
            case .process:
                if job.watched { unwatch(hostID: host.id, pid: job.id) }
                var finalApp = job.app
                var verified = job.app?.finished == true
                if let app = job.app, !new.jobs.contains(where: { $0.app?.dir == app.dir || $0.workdir == app.dir }) {
                    // 最后一次采样可能还没到目标：再读一次输出文件的最终状态。
                    let r = await SSHRunner.run(host: host, remoteCommand: host.commands.shell,
                                                script: AppDetectors.finalStateScript(id: job.id, dir: app.dir), timeout: 15)
                    if let fresh = AppDetectors.parse(r.stdout.components(separatedBy: "\n"))[job.id],
                       fresh.kind == app.kind, (fresh.current ?? 0) >= (app.current ?? 0) {
                        finalApp = fresh
                        verified = true
                    }
                    DebugLog.log("[\(host.displayName)] \(app.title)结束时的最终状态：\(finalApp?.current.map { AppProgress.compact($0) } ?? "?")/\(finalApp?.total.map { AppProgress.compact($0) } ?? "?")")
                }
                var p = PushInfo(job: job)
                let known = verified && finalApp?.canJudge == true && finalApp?.current != nil
                let resultState = known ? (finalApp?.finished == true ? "COMPLETED" : "FAILED") : HistoryEntry.endedUnknown
                pendingHistory.append(HistoryEntry(id: job.id, name: job.name, state: resultState,
                                                   elapsed: job.elapsed, endedAt: Date(), exitCode: nil,
                                                   note: job.watched ? L("监听的进程", "watched process") : nil,
                                                   dir: job.workdir ?? job.app?.dir, result: finalApp?.resultSummary, speed: job.app?.speedLabel))
                if let app = finalApp { p.app = app.resultSummary }
                if known, let app = finalApp, let c = app.current {
                    // 计算软件：没到目标 / 没有正常结束标记就退出，基本是出错或被杀。
                    let done = app.finished
                    let folder = (app.dir as NSString).lastPathComponent
                    let pos = AppProgress.compact(c) + (app.total.map { "/" + AppProgress.compact($0) } ?? "") + " " + app.unit
                    if !done {
                        p.appNote = Self.appStopNote(app)
                        pendingFailures.append((job.id, job.workdir ?? app.dir))
                    }
                    batch.append(.init(kind: done ? .finished : .failed,
                                       title: app.title + (done ? L("完成", " finished") : L("提前结束", " ended early")),
                                       subtitle: (done ? pos : L("停在 ", "stopped at ") + pos) + " · " + folder,
                                       hostName: host.displayName, hostID: host.id, jobID: job.id, push: p))
                } else {
                    p.note = L("进程已退出（看不到退出码，无法判断成功与否）", "process exited (no exit code, so success is unknown)")
                    batch.append(.init(kind: .finished, title: L("\(job.name) 已结束", "\(job.name) ended"),
                               subtitle: job.elapsed.map { L("运行了至少 ", "ran for at least ") + Format.duration($0) } ?? "", hostName: host.displayName, hostID: host.id, jobID: job.id, push: p))
                }
            case .progressFile:
                break
            }
        }
        if !pendingHistory.isEmpty {
            history.performBatch {
                for entry in pendingHistory { history.record(host.id, entry) }
            }
        }
        for fail in pendingFailures {
            attachFailureTail(host: host, jobID: fail.jobID, dir: fail.dir)
        }
    }

    private func handleArrays(host: HostConfig, elements: [(base: String, job: RemoteJob)], finished: [RemoteJob],
                              batch: inout [IslandEvent]) async {
        // 一次 sacct 查完：离开运行的元素 + 已经整体结束的数组（取全部元素的最终状态）。
        var ids = elements.map(\.job.id)
        ids += finished.compactMap(\.array?.baseID)
        var finals: [String: (state: JobState, raw: String, elapsed: TimeInterval?, exit: String)] = [:]
        var finalAllocs: [String: JobAlloc] = [:]
        if !ids.isEmpty, !sacctUnsupported.contains(host.id) {
            let r = await SSHRunner.run(host: host, remoteCommand: host.commands.shell,
                                        script: RemoteScript.sacctScript(for: host, jobIDs: Array(Set(ids))), timeout: 25)
            if let sec = RemoteScript.parse(r.stdout).sections["sacct"] {
                finals = Parsers.sacct(sec.lines)
                finalAllocs = Parsers.sacctAllocs(sec.lines)
            }
        }
        costs.performBatch {
            for (base, e) in elements {
                recordCost(host: host, id: e.id, arrayBase: base, name: e.name, partition: e.partition,
                           alloc: JobAlloc.best(final: finalAllocs[e.id], seen: e.alloc), nodes: e.nodes, seconds: finals[e.id]?.elapsed ?? e.elapsed)
            }
        }
        let finishedBases = Set(finished.compactMap(\.array?.baseID))
        for (base, e) in elements where !finishedBases.contains(base) {
            let key = arrayKey(host.id, base)
            var t = arrayTracks[key] ?? ArrayTrack()
            let st = finals[e.id]?.state ?? .completed
            if [.failed, .timeout, .cancelled].contains(st) {
                t.failed += 1
                if !t.alertedFailure && store.settings.arrayFirstFailureAlert {
                    t.alertedFailure = true
                    var p = PushInfo(job: e)
                    p.id = base
                    p.setAlloc(finalAllocs[e.id])
                    p.state = finals[e.id]?.raw ?? st.label
                    p.exitCode = finals[e.id].flatMap { $0.exit.isEmpty ? nil : $0.exit }
                    if let el = finals[e.id]?.elapsed { p.elapsed = el }
                    p.failedElements = [Self.elementLabel(e.id, base: base)]
                    p.note = L("其余元素还在继续；之后的失败不再单独提醒", "other elements keep running; later failures won't alert separately")
                    batch.append(.init(kind: .failed, title: L("\(e.name) 数组中有元素失败", "\(e.name): an array element failed"),
                                       subtitle: "#\(e.id) \(finals[e.id]?.raw ?? st.label)" + L(" · 之后的失败不再单独提醒", " · later failures won't alert separately"),
                                       hostName: host.displayName, hostID: host.id, jobID: base, push: p))
                }
            } else {
                t.done += 1
            }
            arrayTracks[key] = t
        }
        refreshTracks(host.id)

        history.performBatch {
            for job in finished {
                guard let a = job.array else { continue }
                let key = arrayKey(host.id, a.baseID)
                var t = arrayTracks[key] ?? ArrayTrack()
                t.total = max(t.total, a.total)
                let mine = finals.filter { $0.key.hasPrefix(a.baseID + "_") && !$0.key.contains("[") }
                if !mine.isEmpty {
                    let c = Self.arrayCounts(mine.values.map(\.state), expectedTotal: t.total)
                    t.done = c.done
                    t.failed = c.failed
                    t.accurate = c.unknown == 0
                } else {
                    // 这次没查到 sacct：之前的计数可能来自 sacct，但最后这批元素的结果没确认
                    t.done += a.running.count
                    t.accurate = false
                }
                let total = max(t.total, t.done + t.failed)
                let outcome = Self.arrayOutcome(failed: t.failed, accurate: t.accurate)
                history.record(host.id, HistoryEntry(id: a.baseID, name: job.name,
                                                     state: outcome.state, elapsed: job.elapsed,
                                                     endedAt: Date(), exitCode: nil,
                                                     note: L("数组 ", "array ") + "\(t.done)✓ \(t.failed)✗", dir: job.workdir))
                let unconfirmed = mine.isEmpty ? L("（sacct 不可用，结果未确认）", " (no sacct; unconfirmed)")
                                               : L("（部分元素的结果还未确认）", " (some results unconfirmed)")
                let result = L("\(t.done) 个成功", "\(t.done) done") + (t.failed > 0 ? L(" · \(t.failed) 个失败", " · \(t.failed) failed") : "") + L(" / 共 \(total) 个", " / \(total) total")
                var p = PushInfo(job: job)
                p.elapsed = nil
                p.cpus = nil; p.gpus = nil; p.nodes = nil
                p.array = result + (t.accurate ? "" : unconfirmed)
                p.failedElements = mine.filter { [.failed, .timeout, .cancelled].contains($0.value.state) }
                    .map { Self.elementLabel($0.key, base: a.baseID) }
                    .sorted { (Int($0.dropFirst()) ?? 0) < (Int($1.dropFirst()) ?? 0) }
                p.cost = costs.cost(host: host.id, id: a.baseID).map { Billing.money($0, currency: store.settings.currency) }
                batch.append(.init(kind: outcome.kind,
                                   title: L("\(job.name) 数组已全部结束", "\(job.name): array finished"),
                                   subtitle: result + (t.accurate ? "" : unconfirmed),
                                   hostName: host.displayName, hostID: host.id, jobID: a.baseID, push: p))
                arrayTracks[key] = nil
            }
        }
    }

    /// 确认任务异常结束 / 超时后在后台抓取末尾错误输出，绝不堵塞主轮询循环或开启常驻轮询。
    private func attachFailureTail(host: HostConfig, jobID: String, dir: String?) {
        guard host.enabled, !host.alias.isEmpty, !demo,
              let script = RemoteScript.failureLogScript(host: host, jobID: jobID, dir: dir) else { return }
        Task { [weak self] in
            let r = await SSHRunner.run(host: host, remoteCommand: host.commands.shell, script: script, timeout: 12)
            guard let self,
                  let sec = RemoteScript.parse(r.stdout).sections["errlog"],
                  let tail = Parsers.failureTail(sec.lines) else { return }
            self.history.updateErrorTail(host: host.id, id: jobID, tail: tail)
        }
    }

    /// 同一次轮询里事件太多时合并成一条，避免连续弹窗。先按提醒设置（种类、关注范围）过滤，再合并。
    private func flush(_ batch: [IslandEvent], host: HostConfig) {
        // 手机推送有自己的范围设置（默认只推送关注的任务），先拿到完整的一批再各自过滤。
        phonePush.consider(batch, host: store.host(host.id) ?? host, watchedPIDs: Set(host.watched.map(\.pid)))
        let batch = Self.alertable(batch, settings: store.settings, watchedPIDs: Set(host.watched.map(\.pid)))
        guard !batch.isEmpty else { return }
        if batch.count <= 2 {
            batch.forEach(emit)
            return
        }
        emit(Self.merged(batch, hostName: host.displayName, hostID: host.id))
    }

    /// 按提醒设置过滤这一批事件，被过滤掉的写进日志（排查"为什么没提醒"）。
    /// 手动监听的进程是用户点名要看的，"只提醒关注的任务"时也照常提醒。
    nonisolated static func alertable(_ batch: [IslandEvent], settings: AppSettings, watchedPIDs: Set<String> = []) -> [IslandEvent] {
        var everyJob = settings
        everyJob.alertScope = .all
        return batch.filter { e in
            if settings.allowsAlert(e) { return true }
            if let j = e.jobID, watchedPIDs.contains(j), everyJob.allowsAlert(e) { return true }
            DebugLog.log("提醒按设置跳过：\(e.title)（范围 \(settings.alertScope.rawValue)）")
            return false
        }
    }

    /// 数组元素的显示编号：12400_17 → #17。
    nonisolated static func elementLabel(_ id: String, base: String) -> String {
        "#" + (id.hasPrefix(base + "_") ? String(id.dropFirst(base.count + 1)) : id)
    }

    /// 计算软件没跑完时补一句：输出文件多久之前停止更新。
    nonisolated static func appStopNote(_ app: AppProgress, now: Date = Date()) -> String? {
        guard let u = app.updatedAt else { return nil }
        return L("输出文件最后更新于 ", "output last updated ") + Format.relative(u, now: now)
    }

    /// 同一次轮询里的多条事件合并成一条：按种类分别计数，种类取最要紧的（失败 > 警告 > 完成 > 结果未知 > 开始运行）。
    nonisolated static func merged(_ batch: [IslandEvent], hostName: String, hostID: UUID?) -> IslandEvent {
        func count(_ k: IslandEvent.Kind) -> Int { batch.filter { $0.kind == k }.count }
        let order: [(IslandEvent.Kind, String)] = [
            (.finished, L("\(count(.finished)) 个完成", "\(count(.finished)) finished")),
            (.failed, L("\(count(.failed)) 个失败", "\(count(.failed)) failed")),
            (.info, L("\(count(.info)) 个结果未知", "\(count(.info)) result unknown")),
            (.started, L("\(count(.started)) 个开始运行", "\(count(.started)) started")),
            (.warning, L("\(count(.warning)) 条警告", "\(count(.warning)) warnings")),
        ]
        let parts = order.filter { count($0.0) > 0 }.map(\.1)
        let kind = [IslandEvent.Kind.failed, .warning, .finished, .info, .started].first { count($0) > 0 } ?? .info
        return .init(kind: kind, title: parts.joined(separator: L("，", ", ")),
                     subtitle: batch.prefix(3).map(\.title).joined(separator: " · "), hostName: hostName, hostID: hostID)
    }

    /// 数组元素在 sacct 里的最终状态计数：运行中、状态不认识、以及已知总数里缺失的元素都算"未确认"。
    nonisolated static func arrayCounts(_ states: [JobState], expectedTotal: Int = 0) -> (done: Int, failed: Int, unknown: Int) {
        let done = states.filter { $0 == .completed }.count
        let failed = states.filter { [.failed, .timeout, .cancelled].contains($0) }.count
        return (done, failed, max(states.count, expectedTotal) - done - failed)
    }

    /// 整个数组结束时历史里记的状态和提醒种类：有失败就算失败；全部元素都确认完成才算成功，否则"结果未知"。
    nonisolated static func arrayOutcome(failed: Int, accurate: Bool) -> (state: String, kind: IslandEvent.Kind) {
        if failed > 0 { return ("FAILED", .failed) }
        return accurate ? ("COMPLETED", .finished) : (HistoryEntry.endedUnknown, .info)
    }

    /// 离开队列的 Slurm 作业（没有按计算软件输出判断时）：按 sacct 结果定历史里记的状态和提醒的种类。
    /// 只有 sacct 明确是 COMPLETED 才算成功；查不到、仍显示运行中或状态不认识，都算"结果未知"（.info）。
    nonisolated static func slurmOutcome(_ f: (state: JobState, raw: String, elapsed: TimeInterval?, exit: String)?) -> (state: String, kind: IslandEvent.Kind) {
        guard let f, !f.state.isActive else { return (HistoryEntry.endedUnknown, .info) }
        switch f.state {
        case .completed: return (f.raw, .finished)
        case .failed, .timeout, .cancelled: return (f.raw, .failed)
        default: return (f.raw, .info)
        }
    }

    func emit(_ event: IslandEvent) {
        // 静音的服务器：不弹提示、不发通知、不响铃。
        if let id = event.hostID, store.host(id)?.muted == true {
            DebugLog.log("提醒已静音：\(event.title)")
            return
        }
        // 勿扰时段：系统通知照发（不出声，见 AppDelegate），不响铃、不弹窗，也不转发给副屏。
        let quiet = store.settings.isQuiet()
        if !quiet, displayLink?.send(event: event) == true {
            DebugLog.log("提醒已由副屏处理：\(event.title) · \(event.subtitle)")
            return
        }
        DebugLog.log("提醒：\(event.title) · \(event.subtitle)（弹窗 \(store.settings.islandAlerts) 声音 \(store.settings.soundEnabled)"
                     + (quiet ? " · 勿扰时段" : "") + "）")
        onEvent?(event)
        if event.kind == .finished && !event.isAgent {
            triggerCompletionPulse(count: 1)
        }
        if quiet { return }
        if store.settings.soundEnabled, event.kind != .started {
            SoundPlayer.shared.play(event.kind == .failed ? .failure : (event.kind == .warning ? .warning : .success),
                                    volume: store.settings.soundVolume)
        }
        guard store.settings.islandAlerts else { return }
        eventQueue.append(event)
        if currentEvent == nil { showNextEvent() }
    }

    func emitAgentDesktopAlert(_ s: AgentSession) {
        let cfg = store.settings
        guard cfg.agentIslandEnabled && cfg.agentDesktopAlerts else { return }
        switch s.state {
        case .attention: guard cfg.agentAlertAttention else { return }
        case .error: guard cfg.agentAlertError else { return }
        default: guard cfg.agentAlertDone else { return }
        }
        let name = DisplayLink.toolName(s.tool)
        let proj = DisplayLink.project(s.cwd)
        let title: String, detail: String, desktopKind: IslandEvent.Kind
        switch s.state {
        case .attention:
            desktopKind = .warning
            title = L("\(name) 需要你确认", "\(name) needs you")
            detail = s.message
        case .error:
            desktopKind = .failed
            title = L("\(name) 出错了", "\(name) hit an error")
            detail = s.title
        default:
            desktopKind = .finished
            title = L("\(name) 回答完了", "\(name) is done")
            detail = s.title
        }
        let sub = [proj, detail].filter { !$0.isEmpty }.joined(separator: " · ")
        var event = IslandEvent(kind: desktopKind, title: title, subtitle: sub,
                                hostName: s.hostName.isEmpty ? "Agent" : s.hostName, hostID: s.hostID)
        event.isAgent = true
        emit(event)
    }

    func dispatchAgentAlert(_ session: AgentSession) {
        if let id = session.hostID, store.host(id)?.muted == true { return }
        if displayLink?.sendAgentHardwareAlert(session) != true {
            emitAgentDesktopAlert(session)
        }
        phonePush.agent(session)
    }

    /// 检测远端 Agent 会话的状态流转，触发与本地一致的桌面弹窗 / 副屏 / 企业微信提醒。
    private func checkRemoteAgents(host: HostConfig, old: HostSnapshot, new: HostSnapshot) {
        let prefix = host.id.uuidString + "|"
        var activeKeys: Set<String> = []
        let initial = old.lastUpdate == nil
        for rs in new.remoteAgents?.sessions ?? [] {
            let state = AgentSession.State(rawValue: rs.state) ?? .done
            let k = prefix + rs.tool + "|" + rs.id
            activeKeys.insert(k)
            let oldState = prevRemoteAgentStates[k]
            prevRemoteAgentStates[k] = state
            guard !initial, !host.muted, oldState != state else { continue }
            let transitionedToDone = oldState == .working && (state == .done || state == .error)
            guard state == .attention || transitionedToDone else { continue }
            let session = AgentSession(
                tool: rs.tool, id: rs.id, cwd: rs.cwd, title: rs.title,
                state: state, message: state == .attention ? L("等待你确认", "Needs your OK") : "",
                changedAt: rs.changedAt, hostName: host.displayName, hostID: host.id,
                model: rs.model, tokens: rs.tokens
            )
            dispatchAgentAlert(session)
        }
        for k in prevRemoteAgentStates.keys where k.hasPrefix(prefix) && !activeKeys.contains(k) {
            prevRemoteAgentStates[k] = nil
        }
    }

    private func checkStalledJobs(host: HostConfig, new: HostSnapshot, batch: inout [IslandEvent], now: Date = Date()) {
        let prefix = host.id.uuidString + "|"
        let activeIDs = Set(new.jobs.filter { $0.state == .running }.map(\.id))
        for k in stalledAlerted.keys where k.hasPrefix(prefix) {
            let jid = String(k.dropFirst(prefix.count))
            if !activeIDs.contains(jid) { stalledAlerted[k] = nil }
        }
        guard store.settings.alertStalled else { return }
        let threshold = max(Double(max(10, store.settings.stalledMinutes)) * 60, Double(store.interval(for: host)) * 10)
        for job in new.jobs where job.state == .running {
            guard job.watched || isStarred(host.id, job.id),
                  let app = job.app, !app.finished, let updatedAt = app.updatedAt else { continue }
            let k = prefix + job.id
            let quiet = now.timeIntervalSince(updatedAt)
            if quiet >= threshold {
                guard stalledAlerted[k] != updatedAt else { continue }
                stalledAlerted[k] = updatedAt
                var p = PushInfo(job: job)
                p.appNote = Self.appStopNote(app, now: now)
                batch.append(.init(
                    kind: .warning,
                    title: L("\(job.name) 疑似卡住", "\(job.name) may be stalled"),
                    subtitle: L("已超过 \(Format.shortDuration(quiet)) 没有新输出 · \(app.title)",
                                "no output for \(Format.shortDuration(quiet)) · \(app.title)"),
                    hostName: host.displayName, hostID: host.id, jobID: job.id, push: p
                ))
            } else {
                stalledAlerted[k] = nil
            }
        }
    }

    private func showNextEvent() {
        guard !eventQueue.isEmpty else { currentEvent = nil; return }
        currentEvent = eventQueue.removeFirst()
        eventDismissTask?.cancel()
        eventDismissTask = Task { [weak self] in
            try? await Task.sleep(for: .seconds(5))
            guard !Task.isCancelled else { return }
            self?.currentEvent = nil
            try? await Task.sleep(for: .seconds(0.6))
            guard !Task.isCancelled else { return }
            self?.showNextEvent()
        }
    }

    func dismissEvent() {
        eventDismissTask?.cancel()
        eventQueue.removeAll()
        currentEvent = nil
    }

    private func checkDisks(host: HostConfig, new: HostSnapshot, batch: inout [IslandEvent]) {
        let threshold = store.settings.diskWarnThreshold
        var alerted = diskAlerted[host.id] ?? []
        for d in new.disks {
            if d.fraction >= threshold, !alerted.contains(d.mount) {
                alerted.insert(d.mount)
                batch.append(.init(kind: .warning, title: L("磁盘快满了：\(d.mount)", "Disk almost full: \(d.mount)"),
                                   subtitle: L("已用 \(Format.percent(d.fraction)) · 剩余 \(Format.bytes((d.totalKB - d.usedKB) * 1024))", "\(Format.percent(d.fraction)) used · \(Format.bytes((d.totalKB - d.usedKB) * 1024)) free"),
                                   hostName: host.displayName, hostID: host.id))
            } else if d.fraction < threshold - 0.03 {
                alerted.remove(d.mount)   // 回落后再次超过时会重新提醒
            }
        }
        diskAlerted[host.id] = alerted
    }

    func pollForDiagnosis(_ host: HostConfig) async {
        runningConfig[host.id] = host
        await pollOnce(host.id)
    }

    func setSnapshot(_ snap: HostSnapshot, for id: UUID) {
        snapshots[id] = snap
    }

    // MARK: - 关注

    func isStarred(_ hostID: UUID, _ jobID: String) -> Bool {
        store.settings.isStarred(hostID, jobID)
    }

    /// 关注 / 取消关注。数组作业用主编号（分组行的 id），关注的是整个数组。
    func toggleStar(hostID: UUID, job: RemoteJob) {
        // 关注存在设置里；只订阅了引擎的页面（详情页）也要刷新
        objectWillChange.send()
        let id = job.array?.baseID ?? job.id
        if let i = store.settings.starredJobs.firstIndex(where: { $0.hostID == hostID && $0.jobID == id }) {
            store.settings.starredJobs.remove(at: i)
            DebugLog.log("取消关注：\(id) \(job.name)")
        } else {
            store.settings.starredJobs.append(StarredJob(hostID: hostID, jobID: id, name: job.name))
            DebugLog.log("关注：\(id) \(job.name)")
        }
    }

    /// 去掉已经不在列表里的关注（任务结束了）。只在这台服务器的任务列表读全时调用。
    func pruneStarred(_ hostID: UUID, keep: Set<String>) {
        let gone = store.settings.starredJobs.filter { $0.hostID == hostID && !keep.contains($0.jobID) }
        guard !gone.isEmpty else { return }
        store.settings.starredJobs.removeAll { $0.hostID == hostID && !keep.contains($0.jobID) }
        DebugLog.log("关注的任务已结束，取消关注：\(gone.map(\.jobID).joined(separator: " "))")
    }

    /// 显示顺序：关注的任务排在前面，其余保持原来的顺序。
    func displayJobs(_ hostID: UUID, _ jobs: [RemoteJob]) -> [RemoteJob] {
        Self.starredFirst(jobs) { isStarred(hostID, $0.id) }
    }

    nonisolated static func starredFirst(_ jobs: [RemoteJob], _ starred: (RemoteJob) -> Bool) -> [RemoteJob] {
        let s = jobs.filter(starred)
        guard !s.isEmpty else { return jobs }
        return s + jobs.filter { !starred($0) }
    }

    // MARK: - 汇总

    var orderedHosts: [(HostConfig, HostSnapshot)] {
        store.settings.hosts.filter(\.enabled).map { ($0, snapshots[$0.id] ?? HostSnapshot()) }
    }

    // 只给卡片保留一小段收尾动画，不写回采集快照或任务统计。
    @Published private var completions: [UUID: [RemoteJob]] = [:]
    private func showCompleted(_ id: UUID, old: [RemoteJob], events: [IslandEvent]) {
        let done = Set(events.filter { $0.kind == .finished }.compactMap(\.jobID))
        let jobs = old.filter { done.contains($0.id) && $0.array == nil && $0.progress != nil && ($0.source != .process || $0.app?.canJudge == true) }
        guard !jobs.isEmpty else { return }
        completions[id] = jobs
        Task { [weak self] in
            try? await Task.sleep(for: .milliseconds(950))
            if self?.completions[id] == jobs { self?.completions[id] = nil }
        }
    }

    var cardHosts: [(HostConfig, HostSnapshot)] {
        guard !completions.isEmpty else { return orderedHosts }
        return orderedHosts.map { host, snap in
            guard let done = completions[host.id], !done.isEmpty else { return (host, snap) }
            var card = snap
            var existing = Set(card.jobs.map(\.id))
            var prepended: [RemoteJob] = []
            for var j in done where existing.insert(j.id).inserted {
                j.state = .completed
                j.eta = nil
                j.message = L("已完成", "Completed")
                prepended.insert(j, at: 0)
            }
            if !prepended.isEmpty { card.jobs.insert(contentsOf: prepended, at: 0) }
            return (host, card)
        }
    }

    struct FocusItem: Identifiable {
        let host: HostConfig
        let job: RemoteJob?
        let text: String
        let finish: Date?
        var id: String { host.id.uuidString + "|" + (job?.id ?? text) }
    }

    func focusItems(timeline: Bool = false) -> [FocusItem] {
        var items: [FocusItem] = []
        for (host, snap) in orderedHosts where !host.paused && !snap.health.isProblem {
            guard let sample = snap.lastUpdate else { continue }
            if !timeline {
                for disk in snap.disks where disk.fraction >= store.settings.diskWarnThreshold {
                    items.append(.init(host: host, job: nil, text: disk.mount + L(" 已用 ", " used ") + Format.percent(disk.fraction), finish: nil))
                }
            }
            for j in snap.jobs where j.state == .running {
                let quiet = j.app?.updatedAt.map { sample.timeIntervalSince($0) } ?? 0
                let stalled = j.app?.finished == false && quiet >= Double(max(store.settings.stalledMinutes * 60, store.interval(for: host) * 10))
                if timeline {
                    guard !stalled, let eta = j.eta, eta.isFinite, eta > 0, j.app?.hasTarget == true,
                          sample.addingTimeInterval(eta) > Date() else { continue }
                    items.append(.init(host: host, job: j, text: "", finish: sample.addingTimeInterval(eta)))
                } else if stalled {
                    items.append(.init(host: host, job: j, text: Format.shortDuration(quiet) + L(" 无新输出", " without output"), finish: nil))
                } else if j.overrunSamples >= 3, let extra = j.overrun {
                    items.append(.init(host: host, job: j, text: L("预计超出 ", "Over by ") + Format.shortDuration(extra), finish: nil))
                }
            }
        }
        return timeline ? items.sorted { ($0.finish ?? .distantFuture) < ($1.finish ?? .distantFuture) } : items
    }

    var totalRunning: Int { snapshots.values.reduce(0) { $0 + $1.runningCount } }
    var totalPending: Int { snapshots.values.reduce(0) { $0 + $1.pendingCount } }
    func completedCount(in window: StatusBarWindow, now: Date = Date(), calendar: Calendar = .current) -> Int {
        let cutoff = window.cutoff(from: now, calendar: calendar)
        let ids = store.settings.hosts.filter(\.enabled).map(\.id)
        return history.completedCount(for: ids, since: cutoff)
    }
    func triggerCompletionPulse(count: Int = 1) {
        let next = (completionPulse?.nonce ?? 0) + 1
        completionPulse = CompletionPulse(nonce: next, count: max(1, count))
    }
    var hasProblem: Bool { snapshots.values.contains { $0.health.isProblem } }
    var isRefreshing: Bool { snapshots.values.contains { $0.isRefreshing } }
    var isRefreshingAgents: Bool {
        localAgentUsageRefreshing || store.settings.hosts.contains {
            $0.enabled && $0.readRemoteAgents && snapshots[$0.id]?.isRefreshing == true
        }
    }

    /// 收起状态右侧显示的"主任务"：有真实进度的优先，否则取最接近完成的运行中作业。
    var leadJob: RemoteJob? {
        var best: RemoteJob?
        for snap in snapshots.values {
            for job in snap.jobs where job.state == .running && job.fraction != nil {
                if let cur = best {
                    let better = cur.hasRealProgress != job.hasRealProgress
                        ? !cur.hasRealProgress
                        : (cur.fraction ?? 0) < (job.fraction ?? 0)
                    if better { best = job }
                } else {
                    best = job
                }
            }
        }
        return best
    }

    // MARK: - 诊断

    /// 设置页的"测试连接"：返回原始输出，方便核对命令是否符合预期。
    func diagnose(_ host: HostConfig) async -> String {
        let script = RemoteScript.build(for: host)
        let r = await SSHRunner.run(host: host, remoteCommand: host.commands.shell, script: script)
        var out = "$ ssh \(host.alias) \(host.commands.shell)   (\(String(format: "%.2fs", r.duration)), exit \(r.status))\n"
        if let problem = SSHRunner.classify(r, host: host) {
            switch problem {
            case .needsLogin(let m), .error(let m): out += "✗ \(m)\n"
            default: break
            }
        }
        if !r.stderr.isEmpty { out += "\n[stderr]\n" + r.stderr + "\n" }
        out += "\n[stdout]\n" + r.stdout
        return out
    }

    /// 检测远端有没有 squeue / nvidia-smi，用于自动判断类型。
    func detect(_ host: HostConfig) async -> (slurm: Bool, pbs: Bool, gpu: Bool, localSlurmd: Bool, info: String)? {
        var h = host
        h.commands.shell = host.commands.shell
        let r = await SSHRunner.run(host: h, remoteCommand: host.commands.shell, script: (host.commands.preamble.isEmpty ? "" : host.commands.preamble + "\n") + RemoteScript.detectScript, timeout: 20)
        guard r.status == 0 else { return nil }
        let out = r.stdout
        let slurm = out.contains("squeue=yes")
        return (slurm, !slurm && out.contains("qstat=yes") && out.contains("qselect=yes"), out.contains("nvidia-smi=yes"), out.contains("slurmd=yes"),
                out.components(separatedBy: "\n").last { !$0.isEmpty && !$0.contains("=") } ?? "")
    }

    // MARK: - 演示模式

    private var demoTick = 0

    private func applyDemo(_ host: HostConfig) {
        demoTick += 1
        let old = snapshots[host.id] ?? HostSnapshot()
        let new = DemoData.snapshot(for: host, tick: demoTick, previous: old)
        snapshots[host.id] = new
        if host.kind.isScheduler, costs.entries.isEmpty { costs.replaceAll(DemoData.costEntries(host: host.id)) }
        if host.kind.isScheduler, history.entries(for: host.id).isEmpty {
            let now = Date()
            history.record(host.id, HistoryEntry(id: "8811912", name: "relax_Li3PS4_pbe", state: "COMPLETED", elapsed: 7560, endedAt: now.addingTimeInterval(-1800)))
            history.record(host.id, HistoryEntry(id: "8811913", name: "phonon_LiCoO2_222", state: "COMPLETED", elapsed: 2520, endedAt: now.addingTimeInterval(-600)))
        }
        if demoTick % 30 == 0, host.kind.isScheduler {
            let e = IslandEvent(kind: demoTick % 60 == 0 ? .failed : .finished,
                                title: demoTick % 60 == 0 ? "eval_mmlu 失败" : "pretrain_7b 已完成",
                                subtitle: demoTick % 60 == 0 ? "OUT_OF_MEMORY · 用时 0:42:18" : "用时 11:42:05",
                                hostName: host.displayName, hostID: host.id)
            // 演示模式默认不推送；SERVERISLAND_PUSH_DEMO=1 时用来试推送（见 PhonePush.consider）。
            phonePush.consider([e], host: host)
            emit(e)
        }
    }
}
