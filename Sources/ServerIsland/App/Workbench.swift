import AppKit
import Combine
import SwiftUI

extension IslandViewModel {
    /// 工作台顶部是否显示返回按钮：进入单台服务器或任意二级详情页时显示，侧栏一级页面不显示。
    var canWorkbenchGoBack: Bool {
        guard !isAgentMode else { return false }
        switch page {
        case .job, .history, .partitions, .picker: return true
        case .list: return workbenchHost != nil
        case .jobs, .costs: return returnPage != nil
        }
    }

    @discardableResult
    func workbenchGoBack() -> Bool {
        guard canWorkbenchGoBack else { return false }
        if let ret = returnPage {
            page = ret
            returnPage = nil
            return true
        }
        if page != .list {
            page = .list
            return true
        }
        if workbenchHost != nil {
            workbenchHost = nil
            return true
        }
        return false
    }
}

/// 工作台有自己的导航状态，和刘海共用引擎。外观默认跟随系统，可在侧栏底部自由切换浅色 / 深色。
@MainActor
final class WorkbenchWindow: NSWindow {
    let vm = IslandViewModel()
    private let engine: MonitorEngine
    private let store: ConfigStore
    private var themeCancellable: AnyCancellable?
    private var windowObservers: [NSObjectProtocol] = []

    init(engine: MonitorEngine, store: ConfigStore) {
        self.engine = engine
        self.store = store
        super.init(contentRect: NSRect(x: 0, y: 0, width: 1160, height: 790),
                   styleMask: [.titled, .closable, .miniaturizable, .resizable, .fullSizeContentView],
                   backing: .buffered, defer: false)
        isReleasedWhenClosed = false
        title = L("工作台", "Workbench") + " — ServerIsland"
        titleVisibility = .hidden
        titlebarAppearsTransparent = true
        appearance = store.settings.workbenchTheme.nsAppearance
        minSize = NSSize(width: 900, height: 590)
        vm.isAgentMode = IslandLayout.prefersAgentMode(engine: engine, settings: store.settings)
        let view = NSHostingView(rootView: WorkbenchView(engine: engine, store: store, vm: vm))
        view.sizingOptions = []
        contentView = view
        center()
        if !engine.demo { setFrameAutosaveName("ServerIsland.Workbench") }
        themeCancellable = store.$settings.map(\.workbenchTheme).removeDuplicates()
            .receive(on: DispatchQueue.main)
            .sink { [weak self] theme in
                self?.appearance = theme.nsAppearance
            }
        let nc = NotificationCenter.default
        windowObservers.append(nc.addObserver(forName: NSWindow.didChangeOcclusionStateNotification, object: self, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self else { return }
                let paused = !self.occlusionState.contains(.visible)
                if self.vm.timelinePaused != paused { self.vm.timelinePaused = paused }
            }
        })
    }

    deinit {
        for obs in windowObservers { NotificationCenter.default.removeObserver(obs) }
    }

    func disableAgentMode() {
        guard vm.isAgentMode else { return }
        vm.isAgentMode = false
        vm.workbenchHost = nil
        vm.page = .list
        vm.returnPage = nil
    }

    func show(agent: Bool?) {
        let enabled = store.settings.agentIslandEnabled
        if let agent {
            vm.isAgentMode = enabled && agent
            vm.page = .list
            vm.workbenchHost = nil
            vm.returnPage = nil
        } else if !enabled && vm.isAgentMode {
            disableAgentMode()
        }
        title = L("工作台", "Workbench") + " — ServerIsland"
        NSApp.mainMenu = AppDelegate.makeMainMenu()
        NSApp.setActivationPolicy(.regular)
        NSApp.activate(ignoringOtherApps: true)
        if isMiniaturized { deminiaturize(nil) }
        makeKeyAndOrderFront(nil)
    }

    override func cancelOperation(_ sender: Any?) {
        if firstResponder is NSTextView {
            makeFirstResponder(nil)
            return
        }
        if vm.workbenchGoBack() { return }
        super.cancelOperation(sender)
    }

    override func performKeyEquivalent(with event: NSEvent) -> Bool {
        let mods = event.modifierFlags.intersection(.deviceIndependentFlagsMask)
        if mods == .command, let key = event.charactersIgnoringModifiers?.lowercased() {
            switch key {
            case "[":
                if vm.workbenchGoBack() { return true }
            case "f":
                vm.focusSearchTrigger &+= 1
                return true
            case "r":
                if vm.isAgentMode { engine.refreshAgentIsland() }
                else if let id = vm.workbenchHost { engine.refresh(id) }
                else { engine.refreshAll() }
                return true
            case "1":
                vm.isAgentMode = false; vm.workbenchHost = nil; vm.page = .list; vm.returnPage = nil
                return true
            case "2":
                vm.isAgentMode = false; vm.workbenchHost = nil; vm.jobsFilter = JobsFilter(); vm.page = .jobs; vm.returnPage = nil
                return true
            case "3":
                vm.isAgentMode = false; vm.workbenchHost = nil; vm.jobsFilter = JobsFilter(timeline: true); vm.page = .jobs; vm.returnPage = nil
                return true
            case "4":
                vm.isAgentMode = false; vm.workbenchHost = nil; vm.jobsFilter = JobsFilter(focus: true); vm.page = .jobs; vm.returnPage = nil
                return true
            case "5" where store.settings.agentIslandEnabled:
                vm.isAgentMode = true; vm.workbenchHost = nil; vm.page = .list; vm.returnPage = nil
                return true
            case "6" where store.settings.billingEnabled:
                vm.isAgentMode = false; vm.workbenchHost = nil; vm.page = .costs; vm.returnPage = nil
                return true
            default: break
            }
        }
        return super.performKeyEquivalent(with: event)
    }
}

/// 工作台主界面：常驻侧栏（含外观切换）、顶部面包屑导航、服务器卡片/单机大屏、预计完成排期看板与 AgentIsland。
struct WorkbenchView: View {
    static let scrollGutter: CGFloat = 20
    @ObservedObject var engine: MonitorEngine
    @ObservedObject var store: ConfigStore
    @ObservedObject var vm: IslandViewModel
    @State private var query = ""
    @State private var status = JobsFilter.Status.all
    @State private var starredOnly = false
    @FocusState private var searchFocused: Bool

    private var showCards: Bool { store.settings.workbenchOverviewCards }

    private var hosts: [(HostConfig, HostSnapshot)] {
        engine.orderedHosts.filter { vm.workbenchHost == nil || $0.0.id == vm.workbenchHost }
    }

    private var isSchedulePage: Bool {
        !vm.isAgentMode && vm.page == .jobs && vm.jobsFilter.timeline
    }

    private func select(agent: Bool = false, host: UUID? = nil, page: IslandPage = .list) {
        query = ""
        status = .all
        starredOnly = false
        vm.isAgentMode = agent
        vm.workbenchHost = host
        vm.jobsInitialHistory = false
        vm.page = page
        vm.returnPage = nil
    }

    var body: some View {
        HStack(spacing: 0) {
            sidebar
            Rectangle().fill(Theme.hairline).frame(width: 1)
            VStack(alignment: .leading, spacing: 16) {
                toolbar
                if store.settings.agentIslandEnabled && vm.isAgentMode {
                    AgentIslandPage(engine: engine, workbench: true, sessionQuery: query)
                } else if isSchedulePage {
                    WorkbenchSchedulePage(engine: engine, store: store, query: query, mode: $vm.workbenchScheduleMode) { host, job in
                        vm.pinnedJob = job
                        vm.returnPage = .jobs
                        vm.page = .job(host: host.id, job: job.id)
                    }
                } else if let hostPair = selectedHostPair, vm.page == .list {
                    WorkbenchHostView(host: hostPair.0, snap: hostPair.1, engine: engine, store: store, vm: vm, query: query)
                        .id(hostPair.0.id)
                } else {
                    if vm.page == .list && vm.workbenchHost == nil { summary }
                    if showCards && vm.workbenchHost == nil && vm.page == .list && !hosts.isEmpty {
                        overview
                    } else {
                        serverContent
                    }
                }
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
            .padding(.horizontal, 26).padding(.top, 34).padding(.bottom, 20)
        }
        .background(Theme.canvas)
        .foregroundStyle(Theme.text)
        .environment(\.inWorkbench, true)
        .environment(\.timelinePaused, vm.timelinePaused)
        .ignoresSafeArea()
        .onChange(of: engine.orderedHosts.map(\.0.id)) { _, ids in
            if let id = vm.workbenchHost, !ids.contains(id) { select() }
            switch vm.page {
            case .job(let id, _), .history(let id), .picker(let id), .partitions(let id):
                if !ids.contains(id) { select() }
            default: break
            }
        }
        .onChange(of: vm.isAgentMode) { _, _ in query = "" }
        .onChange(of: vm.workbenchHost) { _, _ in query = "" }
        .onChange(of: vm.focusSearchTrigger) { _, _ in
            if vm.page != .list && !isSchedulePage {
                vm.isAgentMode = false
                vm.workbenchHost = nil
                vm.page = .list
                vm.returnPage = nil
            }
            DispatchQueue.main.async { searchFocused = true }
        }
    }

    private var selectedHostPair: (HostConfig, HostSnapshot)? {
        guard let id = vm.workbenchHost else { return nil }
        return engine.orderedHosts.first { $0.0.id == id }
    }

    // MARK: - 左侧常驻侧栏

    private var sidebar: some View {
        let all = engine.orderedHosts
        let running = all.reduce(0) { $0 + $1.1.runningCount }
        let pending = all.reduce(0) { $0 + $1.1.pendingCount }
        return VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 10) {
                PetView(mood: vm.isAgentMode ? engine.agentPetMood : engine.petMood,
                        role: vm.isAgentMode ? .agent : .server, size: 26)
                Text(L("工作台", "Workbench")).font(Theme.rounded(16, .semibold))
            }
            .padding(.leading, 10).padding(.top, 42).padding(.bottom, 18)

            MaybeScroll(showsIndicators: false, workbenchGutter: false) {
                VStack(alignment: .leading, spacing: 4) {
                    nav("ServerIsland", "server.rack", !vm.isAgentMode && vm.page == .list && vm.workbenchHost == nil,
                        jobs: (running, pending)) { select() }
                    if store.settings.agentIslandEnabled {
                        nav("AgentIsland", "sparkles", vm.isAgentMode,
                            count: engine.allAgentSessions.filter { $0.state == .attention }.count, tint: Theme.amber) {
                            select(agent: true)
                        }
                    }
                    section(L("任务", "Jobs"))
                    nav(L("全部任务", "All Jobs"), "list.bullet.rectangle",
                        !vm.isAgentMode && vm.page == .jobs && !vm.jobsFilter.timeline && !vm.jobsFilter.focus) {
                        select(page: .jobs)
                        vm.jobsFilter = JobsFilter()
                    }
                    nav(L("预计完成", "Finish Schedule"), "calendar", isSchedulePage) {
                        select(page: .jobs)
                        vm.jobsFilter = JobsFilter(timeline: true)
                    }
                    nav(L("需要关注", "Needs Attention"), "exclamationmark.triangle",
                        !vm.isAgentMode && vm.page == .jobs && vm.jobsFilter.focus,
                        count: engine.focusItems().count, tint: Theme.amber) {
                        select(page: .jobs)
                        vm.jobsFilter = JobsFilter(focus: true)
                    }
                    if store.settings.billingEnabled {
                        nav(L("费用", "Costs"), Billing.symbol(store.settings.currency),
                            !vm.isAgentMode && vm.page == .costs) {
                            select(page: .costs)
                        }
                    }
                    section(L("服务器", "Servers"))
                    ForEach(all, id: \.0.id) { host, snap in
                        nav(host.displayName, host.paused ? "pause.fill" : "circle.fill",
                            !vm.isAgentMode && vm.workbenchHost == host.id,
                            tint: host.paused ? Theme.tertiary : Theme.color(for: snap.health),
                            host: true, jobs: host.watchJobs && snap.lastUpdate != nil ? (snap.runningCount, snap.pendingCount) : nil,
                            stale: host.paused || snap.health.isProblem) { select(host: host.id) }
                    }
                }
            }
            .frame(maxHeight: .infinity, alignment: .top)

            Rectangle().fill(Theme.hairline).frame(height: 1).padding(.vertical, 10)
            themeSwitcher
                .padding(.bottom, 6)
            nav(L("设置", "Settings"), "gearshape", false, action: vm.openSettings)
        }
        .padding(.horizontal, 12).padding(.bottom, 16)
        .frame(width: 216)
        .background(Theme.sidebar)
    }

    private var themeSwitcher: some View {
        HStack(spacing: 3) {
            ForEach(WorkbenchTheme.allCases) { item in
                let selected = store.settings.workbenchTheme == item
                Button {
                    store.settings.workbenchTheme = item
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: item.icon).font(.system(size: 10.5, weight: .semibold))
                        Text(item.label).font(Theme.rounded(11, selected ? .semibold : .medium)).lineLimit(1)
                    }
                    .foregroundStyle(selected ? Theme.text : Theme.secondary)
                    .frame(maxWidth: .infinity).frame(height: 27)
                    .background(selected ? Theme.card : Color.clear, in: RoundedRectangle(cornerRadius: 7, style: .continuous))
                    .overlay(RoundedRectangle(cornerRadius: 7, style: .continuous)
                        .strokeBorder(selected ? Theme.cardBorder : Color.clear, lineWidth: 0.75))
                    .contentShape(RoundedRectangle(cornerRadius: 7, style: .continuous))
                }
                .buttonStyle(.plain)
                .help(L("工作台外观：", "Workbench appearance: ") + item.label)
            }
        }
        .padding(3)
        .background(Theme.surface, in: RoundedRectangle(cornerRadius: 9, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 9, style: .continuous).strokeBorder(Theme.hairline, lineWidth: 0.75))
    }

    private func section(_ title: String) -> some View {
        Text(title).font(Theme.rounded(11, .semibold)).foregroundStyle(Theme.tertiary)
            .padding(.top, 20).padding(.bottom, 5).padding(.leading, 12)
    }

    private func nav(_ title: String, _ icon: String, _ selected: Bool, count: Int = 0,
                     tint: Color = Theme.mint, host: Bool = false,
                     jobs: (running: Int, pending: Int)? = nil, stale: Bool = false,
                     action: @escaping () -> Void) -> some View {
        let hint = jobs.map { counts in
            (stale ? L("上次刷新 · ", "Last refresh · ") : "") +
            L("\(counts.running) 运行中 · \(counts.pending) 排队中", "\(counts.running) running · \(counts.pending) pending")
        }
        return Button(action: action) {
            HStack(spacing: jobs == nil ? 9 : 6) {
                Image(systemName: icon).font(.system(size: host ? 8 : 14, weight: .medium))
                    .foregroundStyle(host ? tint : selected ? Theme.text : Theme.secondary).frame(width: host ? 10 : 18)
                Text(title).lineLimit(1).truncationMode(.middle).font(Theme.rounded(13, selected ? .semibold : .medium))
                    .minimumScaleFactor(host ? 1 : 0.86)
                    .frame(maxWidth: .infinity, alignment: .leading)
                if let jobs, jobs.running > 0 || jobs.pending > 0 {
                    HStack(spacing: 3) {
                        if jobs.running > 0 { sidebarCount("bolt.fill", jobs.running, Theme.mint) }
                        if jobs.pending > 0 { sidebarCount("hourglass", jobs.pending, Theme.amber) }
                    }
                    .fixedSize().opacity(stale ? 0.55 : 1)
                    .accessibilityElement(children: .ignore).accessibilityLabel(hint ?? "")
                } else if count > 0 {
                    Text("\(count)").font(Theme.rounded(11, .semibold).monospacedDigit())
                        .foregroundStyle(tint).padding(.horizontal, 6).padding(.vertical, 2)
                        .background(tint.opacity(0.12), in: Capsule())
                }
            }
            .foregroundStyle(selected ? Theme.text : Theme.secondary)
            .padding(.horizontal, 10).frame(height: 34)
            .background(selected ? Theme.surfaceStrong : Color.clear, in: RoundedRectangle(cornerRadius: 8))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain).help(title + (hint.map { "\n" + $0 } ?? ""))
    }

    private func sidebarCount(_ icon: String, _ count: Int, _ color: Color) -> some View {
        HStack(spacing: 2) {
            Image(systemName: icon).font(.system(size: 8, weight: .bold))
            Text("\(count)").font(Theme.rounded(11, .semibold).monospacedDigit())
        }
        .foregroundStyle(color).padding(.horizontal, 3).padding(.vertical, 2)
        .background(color.opacity(0.12), in: Capsule())
    }

    // MARK: - 顶部统一工具栏与面包屑返回

    private var backParentLabel: String {
        if let ret = vm.returnPage {
            switch ret {
            case .jobs:
                if vm.jobsFilter.timeline { return L("预计完成", "Finish Schedule") }
                if vm.jobsFilter.focus { return L("需要关注", "Needs Attention") }
                return L("全部任务", "All Jobs")
            case .costs: return L("费用", "Costs")
            default: break
            }
        }
        if vm.page != .list, let id = vm.workbenchHost,
           let host = engine.orderedHosts.first(where: { $0.0.id == id })?.0 {
            return host.displayName
        }
        return L("概览", "Overview")
    }

    private var pageTitle: String {
        if vm.isAgentMode { return "AgentIsland" }
        switch vm.page {
        case .list:
            if let id = vm.workbenchHost, let host = engine.orderedHosts.first(where: { $0.0.id == id })?.0 {
                return host.displayName
            }
            return L("服务器概览", "Server Overview")
        case .jobs:
            if vm.jobsFilter.timeline { return L("预计完成", "Finish Schedule") }
            if vm.jobsFilter.focus { return L("需要关注", "Needs Attention") }
            return L("全部任务", "All Jobs")
        case .costs:
            return L("费用", "Costs")
        case .job(let hid, let jid):
            let live = engine.snapshots[hid]?.jobs.first(where: { $0.id == jid })
            return (live ?? vm.pinnedJob)?.name ?? L("任务详情", "Job Details")
        case .history:
            return L("历史记录", "History")
        case .partitions:
            return L("分区空闲资源", "Free Partitions")
        case .picker:
            return L("监听进程", "Watch a Process")
        }
    }

    private var toolbar: some View {
        let agent = vm.isAgentMode
        let showSearch = vm.page == .list || isSchedulePage
        return HStack(spacing: 10) {
            if vm.canWorkbenchGoBack {
                Button {
                    vm.workbenchGoBack()
                } label: {
                    HStack(spacing: 5) {
                        Image(systemName: "chevron.left").font(.system(size: 11.5, weight: .semibold))
                        Text(backParentLabel).font(Theme.rounded(12.5, .medium)).lineLimit(1)
                    }
                    .foregroundStyle(Theme.secondary)
                    .padding(.horizontal, 10).frame(height: 29)
                    .background(Theme.surface, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                    .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(Theme.hairline, lineWidth: 0.75))
                    .contentShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
                }
                .buttonStyle(.plain)
                .help(L("返回上一页（Esc 或 ⌘[）", "Go back (Esc or ⌘[)"))

                Text("/").font(Theme.rounded(16, .regular)).foregroundStyle(Theme.tertiary)
            }

            Text(pageTitle)
                .font(Theme.rounded(21, .bold)).lineLimit(1).truncationMode(.middle)

            Spacer(minLength: 4)

            if !agent && vm.page == .list && vm.workbenchHost == nil {
                Picker(L("视图", "View"), selection: $store.settings.workbenchOverviewCards) {
                    Image(systemName: "square.grid.2x2").tag(true).accessibilityLabel(L("卡片", "Cards"))
                    Image(systemName: "list.bullet").tag(false).accessibilityLabel(L("列表", "List"))
                }
                .labelsHidden().pickerStyle(.segmented).frame(width: 76)
                .help(L("切换服务器卡片或列表", "Switch between server cards and list"))
            }

            if showSearch {
                HStack(spacing: 7) {
                    Image(systemName: "magnifyingglass").foregroundStyle(Theme.tertiary)
                    TextField(agent ? L("搜索会话", "Search sessions") : L("搜索任务", "Search jobs"), text: $query)
                        .textFieldStyle(.plain)
                        .focused($searchFocused)
                    if !query.isEmpty {
                        Button { query = "" } label: { Image(systemName: "xmark.circle.fill") }
                            .buttonStyle(.plain).foregroundStyle(Theme.tertiary)
                            .help(L("清除搜索", "Clear search"))
                    }
                }
                .font(Theme.rounded(12)).padding(.horizontal, 10).frame(width: 196, height: 30)
                .background(Theme.card, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous).strokeBorder(Theme.cardBorder, lineWidth: 0.75))
            }

            if agent {
                IslandIconButton(systemName: "gearshape.fill", help: L("Agent 设置", "Agent Settings")) {
                    SettingsView.open(.agents, show: vm.openSettings)
                }
            } else if vm.workbenchHost == nil {
                GlobalPollMenu(store: store, engine: engine)
            }

            IslandIconButton(systemName: "arrow.clockwise", help: L("立即刷新", "Refresh Now"),
                             spinning: agent ? engine.isRefreshingAgents : engine.isRefreshing) {
                if agent { engine.refreshAgentIsland() }
                else if let id = vm.workbenchHost { engine.refresh(id) }
                else { engine.refreshAll() }
            }
        }
        .frame(height: 32)
    }

    // MARK: - 顶部可点击统计卡

    private var summary: some View {
        let list = hosts
        return TimelineView(.everyMinute) { time in
            HStack(spacing: 12) {
                metricCard("bolt.fill", L("运行中", "Running"),
                           list.reduce(0) { $0 + $1.1.runningCount }, Theme.mint,
                           active: showCards && status == .running && !starredOnly) {
                    store.settings.workbenchOverviewCards = true
                    starredOnly = false
                    status = status == .running ? .all : .running
                }
                metricCard("hourglass", L("排队中", "Pending"),
                           list.reduce(0) { $0 + $1.1.pendingCount }, Theme.amber,
                           active: showCards && status == .pending && !starredOnly) {
                    store.settings.workbenchOverviewCards = true
                    starredOnly = false
                    status = status == .pending ? .all : .pending
                }
                metricCard("checkmark.circle.fill", L("今日完成", "Done Today"),
                           engine.history.completedCount(for: list.map(\.0.id), since: Calendar.current.startOfDay(for: time.date)),
                           Theme.blue, active: false) {
                    vm.jobsFilter = JobsFilter()
                    vm.jobsInitialHistory = true
                    vm.returnPage = .list
                    vm.page = .jobs
                }
                .help(L("按本机历史记录统计正常完成的任务", "Successful jobs recorded locally today"))

                metricCard("star.fill", L("已关注", "Starred"),
                           list.reduce(0) { sum, item in
                               sum + item.1.jobs.filter { engine.isStarred(item.0.id, $0.id) }.count
                           }, Theme.violet, active: showCards && starredOnly) {
                    store.settings.workbenchOverviewCards = true
                    starredOnly.toggle()
                    if starredOnly { status = .all }
                }
            }
        }
    }

    // MARK: - 列表 / 子页面容器

    @ViewBuilder private var serverContent: some View {
        let search = JobsFilter(query: query)
        let visible = query.isEmpty || vm.page != .list ? hosts : hosts.compactMap { host, snap -> (HostConfig, HostSnapshot)? in
            var result = snap
            result.jobs = snap.jobs.filter { search.matches($0, starred: false, hostName: host.displayName) }
            return result.jobs.isEmpty ? nil : (host, result)
        }
        if visible.isEmpty && !hosts.isEmpty {
            VStack(spacing: 12) {
                PetView(mood: .idle, size: 36)
                Text(L("没有匹配的任务", "No matching jobs")).foregroundStyle(Theme.secondary)
                Button(L("清除搜索", "Clear Search")) { query = "" }
            }.frame(maxWidth: .infinity, maxHeight: .infinity)
        } else {
            ServerPanel(engine: engine, vm: vm, store: store, hosts: visible, scrolls: true, workbench: true)
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        }
    }

    // MARK: - 概览页（服务器卡片阵列 + 跨机任务队列）

    private var overview: some View {
        let filter = JobsFilter(query: query, status: status, starredOnly: starredOnly)
        let rows = hosts.flatMap { host, snapshot in
            snapshot.jobs.filter { filter.matches($0, starred: engine.isStarred(host.id, $0.id), hostName: host.displayName) }
                .map { WorkbenchTask(host: host, snapshot: snapshot, job: $0, starred: engine.isStarred(host.id, $0.id)) }
        }.sorted { $0.starred && !$1.starred }

        return GeometryReader { bounds in
            MaybeScroll {
                VStack(spacing: 18) {
                    let count = min(hosts.count, max(1, Int((bounds.size.width + 14) / 314)))
                    LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 14), count: count), spacing: 14) {
                        ForEach(hosts, id: \.0.id) { host, snapshot in
                            ServerTile(host: host, snapshot: snapshot, engine: engine,
                                       starred: Set(store.settings.starredJobs.filter { $0.hostID == host.id }.map(\.jobID)),
                                       onOpen: { select(host: host.id) },
                                       onOpenJob: { job in
                                           vm.pinnedJob = job
                                           vm.returnPage = nil
                                           vm.page = .job(host: host.id, job: job.id)
                                       })
                        }
                    }

                    VStack(spacing: 0) {
                        HStack(spacing: 10) {
                            Text(L("任务队列", "Job Queue")).font(Theme.rounded(15.5, .semibold))
                            Text("\(rows.count)").font(Theme.rounded(12.5, .medium).monospacedDigit()).foregroundStyle(Theme.secondary)
                            if starredOnly {
                                Button {
                                    starredOnly = false
                                } label: {
                                    HStack(spacing: 4) {
                                        Image(systemName: "star.fill").font(.system(size: 9.5))
                                        Text(L("仅关注", "Starred")).font(Theme.rounded(11, .semibold))
                                        Image(systemName: "xmark").font(.system(size: 8.5, weight: .bold))
                                    }
                                    .foregroundStyle(Theme.amber)
                                    .padding(.horizontal, 8).padding(.vertical, 3)
                                    .background(Theme.amber.opacity(0.15), in: Capsule())
                                }
                                .buttonStyle(.plain)
                            }
                            Spacer()
                            Picker(L("状态", "Status"), selection: $status) {
                                ForEach(JobsFilter.Status.allCases, id: \.self) { Text($0.label).tag($0) }
                            }
                            .labelsHidden().pickerStyle(.segmented).frame(width: 280)
                        }
                        .padding(.bottom, 10)

                        let wide = bounds.size.width >= 800
                        HStack(spacing: 12) {
                            if wide { Text(L("服务器", "Server")).frame(width: 104, alignment: .leading) }
                            WorkbenchJobs.header
                        }
                        .font(Theme.rounded(11, .medium)).foregroundStyle(Theme.secondary)

                        if rows.isEmpty {
                            Text(query.isEmpty && status == .all && !starredOnly
                                 ? L("暂无任务", "No jobs")
                                 : L("没有匹配的任务", "No matching jobs"))
                                .foregroundStyle(Theme.secondary).padding(.vertical, 28)
                        } else {
                            LazyVStack(spacing: 0) {
                                ForEach(rows) { row in
                                    Rectangle().fill(Theme.hairline).frame(height: 1)
                                    taskRow(row, wide: wide)
                                }
                            }
                        }
                    }
                    .padding(18)
                    .background(Theme.card, in: RoundedRectangle(cornerRadius: 16, style: .continuous))
                    .overlay(RoundedRectangle(cornerRadius: 16, style: .continuous).strokeBorder(Theme.cardBorder, lineWidth: 1))
                    .shadow(color: Theme.cardShadow, radius: 8, y: 2)
                }
                .padding(.bottom, 10)
            }
        }
    }

    private func taskRow(_ row: WorkbenchTask, wide: Bool) -> some View {
        let host = row.host, job = row.job
        let stale = host.paused || row.snapshot.health.isProblem
        let layout = wide ? AnyLayout(HStackLayout(spacing: 12)) : AnyLayout(VStackLayout(alignment: .leading, spacing: 0))
        return layout {
            Button(host.displayName) { select(host: host.id) }
                .buttonStyle(.plain).font(Theme.rounded(12, .medium)).foregroundStyle(Theme.secondary)
                .lineLimit(1).truncationMode(.middle).help(host.displayName)
                .frame(width: wide ? 104 : nil, alignment: .leading).padding(.top, wide ? 0 : 8)
            JobRowButton(job: job, kind: host.kind, sampledAt: stale ? nil : row.snapshot.lastUpdate,
                         starred: row.starred, onStar: { engine.toggleStar(hostID: host.id, job: job) }, workbench: true) {
                vm.pinnedJob = job
                vm.returnPage = nil
                vm.page = .job(host: host.id, job: job.id)
            }
            .frame(height: 50)
        }
        .opacity(stale ? 0.55 : 1)
    }
}

private func metricCard(_ icon: String, _ label: String, _ count: Int, _ color: Color,
                        active: Bool, action: @escaping () -> Void) -> some View {
    Button(action: action) {
        workbenchMetric(icon, label, String(count), color, active: active)
    }
    .buttonStyle(.plain)
}

func workbenchMetric(_ icon: String, _ label: String, _ value: String, _ color: Color,
                     active: Bool = false) -> some View {
    HStack(spacing: 9) {
        Image(systemName: icon).font(.system(size: 14, weight: .semibold)).foregroundStyle(color)
            .frame(width: 34, height: 34)
            .background(color.opacity(0.12), in: Circle())
        VStack(alignment: .leading, spacing: 1) {
            Text(label).font(Theme.rounded(11.5, .medium)).lineLimit(1).minimumScaleFactor(0.85).foregroundStyle(Theme.secondary)
            Text(value).font(Theme.rounded(22, .semibold).monospacedDigit()).lineLimit(1).minimumScaleFactor(0.60).foregroundStyle(Theme.text)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }
    .padding(.horizontal, 12).frame(height: 62)
    .frame(maxWidth: .infinity, alignment: .leading)
    .background(Theme.card, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
    .overlay(RoundedRectangle(cornerRadius: 14, style: .continuous)
        .strokeBorder(active ? color : Theme.cardBorder, lineWidth: active ? 1.5 : 1))
    .shadow(color: Theme.cardShadow, radius: 6, y: 2)
    .contentShape(RoundedRectangle(cornerRadius: 14, style: .continuous))
}

extension View {
    func workbenchPanel() -> some View {
        padding(16)
            .background(Theme.card, in: RoundedRectangle(cornerRadius: 16, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 16, style: .continuous).strokeBorder(Theme.cardBorder, lineWidth: 1))
            .shadow(color: Theme.cardShadow, radius: 6, y: 2)
    }
}

/// 按服务器和搜索范围统计。状态之间可以直接切换，关注筛选可以与状态叠加。
struct WorkbenchJobFilters: View {
    let hosts: [(HostConfig, HostSnapshot)]
    let engine: MonitorEngine
    let query: String
    @Binding var status: JobsFilter.Status
    @Binding var starredOnly: Bool

    private var counts: (running: Int, pending: Int, arrays: Int, starred: Int) {
        let search = JobsFilter(query: query)
        let selected = JobsFilter(status: status)
        var result = (running: 0, pending: 0, arrays: 0, starred: 0)
        for (host, snap) in hosts {
            for job in snap.jobs where search.matches(job, starred: false, hostName: host.displayName) {
                let starred = engine.isStarred(host.id, job.id)
                if starred && selected.matches(job, starred: true, hostName: host.displayName) { result.starred += 1 }
                if starredOnly && !starred { continue }
                result.running += job.runningUnits
                result.pending += job.pendingUnits
                if job.array != nil { result.arrays += 1 }
            }
        }
        return result
    }

    var body: some View {
        let totals = counts
        let units = L("数组作业按元素计数，列表中每个数组只占一行", "Array elements count separately, with one row per array in the list")
        HStack(spacing: 12) {
            metricCard("bolt.fill", L("运行中", "Running"), totals.running, Theme.mint, active: status == .running) {
                status = status == .running ? .all : .running
            }.help(units)
            metricCard("hourglass", L("排队中", "Pending"), totals.pending, Theme.amber, active: status == .pending) {
                status = status == .pending ? .all : .pending
            }.help(units)
            metricCard("square.stack.3d.up.fill", L("数组作业", "Job Arrays"), totals.arrays, Theme.blue, active: status == .array) {
                status = status == .array ? .all : .array
            }.help(L("每个数组计为一个作业", "Each array counts as one job"))
            metricCard("star.fill", L("已关注", "Starred"), totals.starred, Theme.violet, active: starredOnly) {
                starredOnly.toggle()
            }
        }
    }
}

private struct WorkbenchTask: Identifiable {
    let host: HostConfig
    let snapshot: HostSnapshot
    let job: RemoteJob
    let starred: Bool
    var id: String { host.id.uuidString + "/" + job.id }
}

// MARK: - 升级版服务器卡片（彩色渐变顶条、柔光氛围、图标徽章、装饰水印、嵌入式仪表托盘与状态胶囊）

private struct ServerTile: View {
    let host: HostConfig
    let snapshot: HostSnapshot
    @ObservedObject var engine: MonitorEngine
    let starred: Set<String>
    let onOpen: () -> Void
    let onOpenJob: (RemoteJob) -> Void
    @State private var hovered = false

    private var accent: Color {
        if host.paused { return Theme.tertiary }
        if snapshot.health.isProblem { return Theme.color(for: snapshot.health) }
        switch host.kind {
        case .slurm:  return Theme.mint
        case .pbs:    return Theme.violet
        case .direct: return Theme.cyan
        }
    }

    private var accentSecondary: Color {
        if host.paused { return Theme.tertiary.opacity(0.6) }
        if case .error = snapshot.health { return Color(red: 1.0, green: 0.22, blue: 0.42) }
        if case .needsLogin = snapshot.health { return Color(red: 1.0, green: 0.46, blue: 0.14) }
        switch host.kind {
        case .slurm:  return Theme.cyan
        case .pbs:    return Theme.blue
        case .direct: return Theme.mint
        }
    }

    private var hostSymbol: String {
        switch host.kind {
        case .slurm:  return "server.rack"
        case .pbs:    return "square.stack.3d.up.fill"
        case .direct: return "desktopcomputer"
        }
    }

    private var healthDot: Color {
        host.paused ? Theme.tertiary : Theme.color(for: snapshot.health)
    }

    private var stale: Bool { host.paused || snapshot.health.isProblem }

    /// 优先展示已关注、其次有真实进度的运行中任务，最多 2 条。
    private var focusJobs: [RemoteJob] {
        snapshot.jobs.sorted { a, b in
            let sa = starred.contains(a.id), sb = starred.contains(b.id)
            if sa != sb { return sa }
            if (a.state == .running) != (b.state == .running) { return a.state == .running }
            if a.hasRealProgress != b.hasRealProgress { return a.hasRealProgress }
            return (a.fraction ?? 0) > (b.fraction ?? 0)
        }.prefix(2).map { $0 }
    }

    var body: some View {
        ZStack(alignment: .topTrailing) {
            // 顶部柔光氛围底色（随服务器类型与健康状态变化）
            LinearGradient(
                colors: [accent.opacity(hovered ? 0.14 : 0.085), accentSecondary.opacity(0.03), .clear],
                startPoint: .topLeading, endPoint: .bottomTrailing
            )
            .allowsHitTesting(false)

            // 右上角装饰性淡水印图标（层次丰富不抢文字）
            Image(systemName: hostSymbol)
                .font(.system(size: 56, weight: .light))
                .foregroundStyle(accent.opacity(hovered ? 0.085 : 0.05))
                .rotationEffect(.degrees(-10))
                .offset(x: 12, y: -4)
                .allowsHitTesting(false)

            VStack(alignment: .leading, spacing: 0) {
                // 顶部渐变状态色条
                LinearGradient(colors: [accent, accentSecondary], startPoint: .leading, endPoint: .trailing)
                    .opacity(hovered ? 1.0 : 0.82)
                    .frame(height: 3.5)

                VStack(alignment: .leading, spacing: 12) {
                    // 标题栏：彩色服务器徽章 + 名称 + 悬停快捷操作
                    HStack(spacing: 9) {
                        ZStack(alignment: .bottomTrailing) {
                            RoundedRectangle(cornerRadius: 8.5, style: .continuous)
                                .fill(LinearGradient(colors: [accent.opacity(0.20), accentSecondary.opacity(0.10)],
                                                     startPoint: .topLeading, endPoint: .bottomTrailing))
                                .overlay(RoundedRectangle(cornerRadius: 8.5, style: .continuous)
                                    .strokeBorder(accent.opacity(0.30), lineWidth: 0.75))
                                .frame(width: 28, height: 28)
                                .overlay(
                                    Image(systemName: hostSymbol)
                                        .font(.system(size: 12.5, weight: .semibold))
                                        .foregroundStyle(accent)
                                )
                            Circle()
                                .fill(healthDot)
                                .frame(width: 8, height: 8)
                                .overlay(Circle().strokeBorder(Theme.card, lineWidth: 1.6))
                                .offset(x: 2, y: 2)
                        }
                        VStack(alignment: .leading, spacing: 2) {
                            HStack(spacing: 6) {
                                Text(host.displayName)
                                    .font(Theme.rounded(15.5, .semibold)).foregroundStyle(Theme.text)
                                    .lineLimit(1).truncationMode(.middle)
                                KindBadge(kind: host.kind)
                            }
                        }
                        Spacer(minLength: 4)
                        if snapshot.isRefreshing {
                            ProgressView().controlSize(.mini).scaleEffect(0.7)
                        }
                        if hovered {
                            HStack(spacing: 2) {
                                SmallIconButton(systemName: "terminal", help: L("在终端中打开", "Open in Terminal")) {
                                    SSHRunner.openShellInTerminal(host: host)
                                }
                                SmallIconButton(systemName: "arrow.clockwise", help: L("刷新这台服务器", "Refresh this server")) {
                                    engine.refresh(host.id)
                                }
                            }
                        }
                        Image(systemName: "chevron.right")
                            .font(.system(size: 11, weight: .semibold))
                            .foregroundStyle(hovered ? accent : Theme.tertiary)
                    }
                    .frame(height: 28)

                    // 中段：嵌入式资源仪表托盘（多卡 GPU 阵列 + CPU / 内存 / 磁盘）
                    telemetryArea
                        .frame(height: 54)
                        .padding(.horizontal, 11).padding(.vertical, 9)
                        .background(Theme.surface, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
                        .overlay(RoundedRectangle(cornerRadius: 11, style: .continuous)
                            .strokeBorder(Theme.hairline, lineWidth: 0.75))

                    // 下段：焦点任务预览或状态提示
                    focusArea
                        .frame(height: 46, alignment: .topLeading)

                    // 底栏：彩色运行/排队胶囊 + 磁盘告警 + 延迟/刷新时间
                    HStack(spacing: 6) {
                        if snapshot.lastUpdate != nil && host.watchJobs {
                            if stale { Text(L("上次", "Last")).foregroundStyle(Theme.secondary) }
                            HStack(spacing: 3.5) {
                                Image(systemName: "bolt.fill").font(.system(size: 8.5, weight: .bold))
                                Text(L("\(snapshot.runningCount) 运行", "\(snapshot.runningCount) run"))
                            }
                            .foregroundStyle(!stale && snapshot.runningCount > 0 ? Theme.mint : Theme.secondary)
                            .padding(.horizontal, 7).padding(.vertical, 2.5)
                            .background((!stale && snapshot.runningCount > 0 ? Theme.mint.opacity(0.13) : Theme.surface), in: Capsule())

                            HStack(spacing: 3.5) {
                                Image(systemName: "hourglass").font(.system(size: 8.5, weight: .bold))
                                Text(L("\(snapshot.pendingCount) 排队", "\(snapshot.pendingCount) pend"))
                            }
                            .foregroundStyle(!stale && snapshot.pendingCount > 0 ? Theme.amber : Theme.secondary)
                            .padding(.horizontal, 7).padding(.vertical, 2.5)
                            .background((!stale && snapshot.pendingCount > 0 ? Theme.amber.opacity(0.13) : Theme.surface), in: Capsule())
                        }
                        Spacer(minLength: 2)
                        if host.showDisk, let topDisk = snapshot.disks.max(by: { $0.fraction < $1.fraction }), topDisk.fraction >= 0.8 {
                            DiskChip(disk: topDisk, all: snapshot.disks)
                        }
                        if !snapshot.warnings.isEmpty {
                            Image(systemName: "exclamationmark.triangle.fill").font(.system(size: 10.5)).foregroundStyle(Theme.amber)
                                .help(snapshot.warnings.joined(separator: "\n"))
                        }
                        if let latency = snapshot.latency {
                            Text("\(Int(latency * 1000))ms").foregroundStyle(Theme.tertiary)
                                .help(L("本次查询耗时（含 SSH 往返）", "Query time including the SSH round trip"))
                        }
                        if let updated = snapshot.lastUpdate {
                            LiveClock(interval: 10) { now in
                                Text(Format.relative(updated, now: now)).foregroundStyle(Theme.tertiary)
                                    .help(L("上次刷新 ", "Last refresh ") + updated.formatted(date: .abbreviated, time: .standard))
                            }
                        }
                    }
                    .font(Theme.rounded(10.5, .semibold).monospacedDigit()).lineLimit(1)
                    .frame(height: 20)
                }
                .padding(.horizontal, 16).padding(.top, 14).padding(.bottom, 14)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Theme.card, in: RoundedRectangle(cornerRadius: 16, style: .continuous))
        .clipShape(RoundedRectangle(cornerRadius: 16, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 16, style: .continuous)
            .strokeBorder(
                hovered
                    ? AnyShapeStyle(LinearGradient(colors: [accent.opacity(0.65), accentSecondary.opacity(0.45)], startPoint: .topLeading, endPoint: .bottomTrailing))
                    : AnyShapeStyle(Theme.cardBorder),
                lineWidth: hovered ? 1.35 : 1
            ))
        .shadow(color: hovered ? accent.opacity(0.18) : Theme.cardShadow, radius: hovered ? 14 : 7, y: hovered ? 5 : 2)
        .contentShape(RoundedRectangle(cornerRadius: 16, style: .continuous))
        .onTapGesture(perform: onOpen)
        .onHover { hovering in withAnimation(.easeOut(duration: 0.16)) { hovered = hovering } }
    }

    @ViewBuilder
    private var telemetryArea: some View {
        let m = snapshot.metrics
        let showGPUs = host.showGPU && !snapshot.gpus.isEmpty
        if host.paused {
            HStack(spacing: 8) {
                Label(L("自动刷新已暂停", "Auto refresh paused"), systemImage: "pause.circle.fill")
                    .font(Theme.rounded(12.5, .medium)).foregroundStyle(Theme.secondary)
                Spacer()
                tileAction(L("恢复", "Resume"), tint: Theme.mint) { engine.setPaused(host.id, false) }
            }
        } else if snapshot.health.isProblem {
            if case .needsLogin(let msg) = snapshot.health {
                HStack(spacing: 8) {
                    Label(msg.isEmpty ? L("需要登录", "Login required") : msg, systemImage: "key.fill")
                        .font(Theme.rounded(12, .medium)).foregroundStyle(Theme.amber).lineLimit(2)
                    Spacer()
                    if engine.loggingIn.contains(host.id) {
                        ProgressView().controlSize(.small)
                    } else {
                        tileAction(L("登录…", "Log In…"), tint: Theme.amber) { Task { _ = await engine.login(host) } }
                    }
                }
            } else if case .error(let msg) = snapshot.health {
                HStack(spacing: 8) {
                    Label(msg.isEmpty ? L("连接异常", "Connection failed") : msg, systemImage: "wifi.exclamationmark")
                        .font(Theme.rounded(12, .medium)).foregroundStyle(Theme.coral).lineLimit(2)
                    Spacer()
                    tileAction(L("重试", "Retry"), tint: Theme.coral) { engine.refresh(host.id) }
                }
            }
        } else if snapshot.lastUpdate == nil {
            HStack(spacing: 8) {
                ProgressView().controlSize(.small)
                Text(L("正在连接…", "Connecting…")).font(Theme.rounded(12.5)).foregroundStyle(Theme.secondary)
            }
        } else {
            HStack(alignment: .top, spacing: 14) {
                if host.showCPU, let cpu = m.cpuPercent {
                    compactGauge("CPU", value: "\(Int(cpu.rounded()))%",
                                 sub: m.cores.map { L("\($0)核", "\($0)c") } ?? "",
                                 fraction: cpu / 100, tint: Theme.load(cpu / 100))
                }
                if host.showMemory, let mem = m.memoryFraction {
                    let sub = m.memoryTotal.map { "\(Format.bytes(m.memoryUsed ?? 0).dropLast())/\(Format.bytes($0))" } ?? ""
                    compactGauge(L("内存", "MEM"), value: Format.percent(mem),
                                 sub: sub, fraction: mem, tint: Theme.load(mem))
                }
                if showGPUs {
                    if snapshot.gpus.count == 1, let gpu = snapshot.gpus.first {
                        let sub = String(format: "%.0f/%.0fG", gpu.memoryUsedMB / 1024, gpu.memoryTotalMB / 1024)
                        compactGauge("GPU", value: "\(Int(gpu.utilization.rounded()))%",
                                     sub: sub, fraction: gpu.utilization / 100, tint: Theme.mint)
                    } else {
                        gpuArrayGauge(snapshot.gpus)
                    }
                } else if host.showDisk, let disk = snapshot.disks.max(by: { $0.fraction < $1.fraction }) {
                    compactGauge(L("磁盘", "Disk"), value: Format.percent(disk.fraction),
                                 sub: disk.mount, fraction: disk.fraction,
                                 tint: disk.fraction >= 0.8 ? Theme.amber : Theme.blue)
                }
            }
        }
    }

    private func compactGauge(_ title: String, value: String, sub: String, fraction: Double, tint: Color) -> some View {
        VStack(alignment: .leading, spacing: 4) {
            HStack(alignment: .firstTextBaseline, spacing: 6) {
                Text(title).font(Theme.rounded(10.5, .semibold)).foregroundStyle(Theme.secondary).fixedSize()
                Spacer(minLength: 4)
                if !sub.isEmpty {
                    Text(sub).font(Theme.rounded(9.5).monospacedDigit()).foregroundStyle(Theme.tertiary)
                        .lineLimit(1).minimumScaleFactor(0.82)
                }
            }
            Text(value).font(Theme.rounded(18, .semibold).monospacedDigit()).foregroundStyle(Theme.text).lineLimit(1)
            SlimBar(fraction: min(1, max(0, fraction)), fill: AnyShapeStyle(tint), height: 4.5)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    private func gpuArrayGauge(_ gpus: [GPUStat]) -> some View {
        let busy = gpus.filter { $0.utilization > 5 || $0.memoryFraction > 0.1 }.count
        return VStack(alignment: .leading, spacing: 4) {
            HStack(alignment: .firstTextBaseline, spacing: 4) {
                Text("GPU ×\(gpus.count)").font(Theme.rounded(10.5, .semibold)).foregroundStyle(Theme.secondary)
                Spacer(minLength: 2)
                Text(L("\(busy) 忙", "\(busy) busy"))
                    .font(Theme.rounded(10, .semibold).monospacedDigit())
                    .foregroundStyle(busy == gpus.count ? Theme.amber : Theme.mint)
            }
            HStack(alignment: .bottom, spacing: 3.5) {
                ForEach(gpus.prefix(8)) { g in
                    let u = min(1, max(0, g.utilization / 100))
                    ZStack(alignment: .bottom) {
                        RoundedRectangle(cornerRadius: 3).fill(Theme.track)
                        if u > 0.01 {
                            RoundedRectangle(cornerRadius: 3)
                                .fill(LinearGradient(colors: [Theme.cyan, Theme.mint], startPoint: .bottom, endPoint: .top))
                                .frame(height: max(3, 28 * u))
                        }
                        if g.memoryFraction > 0.9 {
                            VStack { Capsule().fill(Theme.amber).frame(height: 2); Spacer(minLength: 0) }
                        }
                    }
                    .frame(maxWidth: 14, minHeight: 28, maxHeight: 28)
                    .help("GPU \(g.index) · \(GPUStat.shortName(g.name))\n\(Int(g.utilization))% · \(Int(g.memoryUsedMB / 1024))/\(Int(g.memoryTotalMB / 1024)) GB")
                }
                Spacer(minLength: 0)
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
    }

    @ViewBuilder
    private var focusArea: some View {
        let jobs = focusJobs
        if !host.watchJobs || jobs.isEmpty {
            Group {
                if !host.watchJobs {
                    Label(L("未开启任务监控", "Job monitoring is off"), systemImage: "eye.slash")
                        .foregroundStyle(Theme.secondary)
                } else if stale {
                    Label(L("暂无最新任务数据", "No current job data"), systemImage: "clock")
                        .foregroundStyle(Theme.secondary)
                } else if snapshot.lastUpdate == nil {
                    Text(L("等待首次同步…", "Waiting for first sync…"))
                        .foregroundStyle(Theme.secondary)
                } else {
                    Label(L("当前空闲，暂无运行中的任务", "Idle · no active jobs"), systemImage: "checkmark.seal.fill")
                        .foregroundStyle(Theme.mint)
                        .padding(.horizontal, 9).padding(.vertical, 4)
                        .background(Theme.mint.opacity(0.10), in: Capsule())
                }
            }
            .font(Theme.rounded(11.5, .medium))
            .padding(.top, 4)
        } else {
            VStack(alignment: .leading, spacing: snapshot.jobs.count > jobs.count ? 3 : 6) {
                ForEach(jobs) { job in
                    Button {
                        onOpenJob(job)
                    } label: {
                        HStack(spacing: 7) {
                            Group {
                                if starred.contains(job.id) {
                                    Image(systemName: "star.fill").font(.system(size: 9)).foregroundStyle(Theme.amber)
                                } else {
                                    Circle().fill(Theme.color(for: job.state)).frame(width: 5.5, height: 5.5)
                                }
                            }
                            .frame(width: 12, alignment: .center)
                            Text(job.name).font(Theme.rounded(11.5, .medium)).foregroundStyle(Theme.text)
                                .lineLimit(1).truncationMode(.middle)
                            Spacer(minLength: 4)
                            if let array = job.array {
                                ArrayBar(array: array, height: 4).frame(width: 44)
                                Text("\(array.done + array.failed)/\(array.total)")
                                    .font(Theme.rounded(10.5, .semibold).monospacedDigit()).foregroundStyle(Theme.secondary)
                            } else if let p = job.progress {
                                SlimBar(fraction: min(1, max(0, p)), height: 4).frame(width: 46)
                                Text(Format.percent(p))
                                    .font(Theme.rounded(10.5, .semibold).monospacedDigit()).foregroundStyle(Theme.mint)
                                if !stale, let eta = job.eta, eta > 0 {
                                    Text(Format.shortDuration(eta))
                                        .font(Theme.rounded(10).monospacedDigit()).foregroundStyle(Theme.tertiary)
                                }
                            } else if job.state == .pending {
                                Text(L("排队中", "Pending")).font(Theme.rounded(10.5, .medium)).foregroundStyle(Theme.amber)
                            } else if let elapsed = job.elapsed {
                                Text(Format.duration(elapsed)).font(Theme.rounded(10.5).monospacedDigit()).foregroundStyle(Theme.secondary)
                            }
                        }
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .opacity(stale ? 0.55 : 1)
                }
                if snapshot.jobs.count > jobs.count {
                    Text(L("还有 \(snapshot.jobs.count - jobs.count) 个任务…", "+\(snapshot.jobs.count - jobs.count) more jobs…"))
                        .font(Theme.rounded(10.5)).foregroundStyle(Theme.tertiary)
                }
            }
        }
    }

    private func tileAction(_ title: String, tint: Color, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(title).font(Theme.rounded(11.5, .semibold)).foregroundStyle(tint)
                .padding(.horizontal, 10).padding(.vertical, 4)
                .background(tint.opacity(0.15), in: Capsule())
        }
        .buttonStyle(.plain)
    }
}
