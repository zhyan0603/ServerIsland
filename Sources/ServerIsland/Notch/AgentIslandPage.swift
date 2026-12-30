import AppKit
import SwiftUI

/// AgentIsland 的主面板：展示本机（CC Switch / 直读日志）与远端服务器的 Token 用量与会话状态。
struct AgentIslandPage: View {
    enum Tab { case usage, sessions }

    @ObservedObject var engine: MonitorEngine
    var externalTab: Binding<Tab>? = nil
    private let workbench: Bool
    private let sessionQuery: String
    @State private var maximized: Tab?
    @State private var beforeSearch: Tab?
    @State private var localSnapshot: [String: Any]?
    @State private var loading = true
    @State private var localTab: Tab
    @State private var selectedSource: UsageSource = .all
    @State private var modelPrices: [String: AIUsage.ModelPrice] = [:]
    @State private var expandedPlans: Set<String> = []
    @State private var showAllModels = false
    @State private var breakdown: Breakdown = .byTool
    @State private var modelView: ModelViewMode
    @State private var range: UsageRange = .today
    @State private var selectedDay: Int?
    @State private var chartMode: ChartMode = .days7
    @State private var selectedTool: String?
    @State private var selectedModel: String?
    @State private var sessionStatus: SessionFilter = .all
    @State private var sessionSource: UsageSource = .all
    @State private var sessionTool: String?

    init(engine: MonitorEngine, initialTab: Tab = .usage, initialShowPerf: Bool = false, externalTab: Binding<Tab>? = nil,
         workbench: Bool = false, sessionQuery: String = "") {
        self.engine = engine
        self.externalTab = externalTab
        self.workbench = workbench
        self.sessionQuery = sessionQuery.trimmingCharacters(in: .whitespacesAndNewlines)
        _localTab = State(initialValue: initialTab)
        _modelView = State(initialValue: initialShowPerf ? .perf : .usage)
        let cached = engine.currentLocalAgentUsage
        if cached.hasDashboard, let snap = cached.snapshot {
            _localSnapshot = State(initialValue: snap)
            _modelPrices = State(initialValue: cached.prices)
            _loading = State(initialValue: false)
        }
    }

    private var tab: Tab { externalTab?.wrappedValue ?? localTab }
    private func setTab(_ next: Tab) {
        if let externalTab { externalTab.wrappedValue = next }
        else { localTab = next }
    }

    private enum UsageSource: Hashable {
        case all
        case local
        case host(UUID)
    }

    private enum Breakdown { case byTool, bySource }
    private enum ModelViewMode { case usage, perf }
    private enum UsageRange: CaseIterable {
        case today, week, month
        var label: String {
            switch self {
            case .today: return L("今日", "Today")
            case .week: return L("7 天", "7d")
            case .month: return L("30 天", "30d")
            }
        }
    }
    private enum ChartMode { case days7, hours24 }
    private enum SessionFilter: CaseIterable {
        case all, attention, error, working
        var label: String {
            switch self {
            case .all: return L("全部", "All")
            case .attention: return L("待确认", "Needs You")
            case .error: return L("出错", "Error")
            case .working: return L("工作中", "Working")
            }
        }
    }

    static func sessions(for engine: MonitorEngine) -> [AgentSession] {
        engine.allAgentSessions
    }

    var body: some View {
        let sessions = Self.sessions(for: engine)
        let remotes = engine.remoteAgentHosts
        let localData: [String: Any]? = engine.demo || IslandPreview.active ? DemoData.agentUsage : localSnapshot
        let activeSource: UsageSource = {
            if case .host(let id) = selectedSource, !remotes.contains(where: { $0.id == id }) {
                return .all
            }
            return selectedSource
        }()
        let activeSessionSource: UsageSource = {
            if case .host(let id) = sessionSource, !remotes.contains(where: { $0.id == id }) {
                return .all
            }
            return sessionSource
        }()
        let data = activeUsageData(source: activeSource, local: localData, remotes: remotes)
        let canMonth = !isRemote(activeSource) && data?["month"] != nil
            && (data?["monthScope"] as? String) != "7d"
        let effectiveRange: UsageRange = (range == .month && !canMonth) ? .week : range
        let availableSessionTools = Array(Set(sessions.map { AIUsage.canonicalTool($0.tool) }))
            .filter { !$0.isEmpty }
            .sorted { DisplayLink.toolName($0) < DisplayLink.toolName($1) }
        let activeSessionTool = sessionTool.flatMap { availableSessionTools.contains($0) ? $0 : nil }

        let matching = matchingSessions(sessions, remotes: remotes, source: activeSessionSource, tool: activeSessionTool)
        // 用量和会话共享一次读取。小窗口给会话留出一整行，空数据不占半屏。
        let panels: [Tab] = workbench ? maximized.map { [$0] } ?? [.usage, .sessions] : [tab]
        let gutter = workbench ? WorkbenchView.scrollGutter : 0
        GeometryReader { size in
            let usageHeight = data == nil ? 134 : min(380, size.size.height * 0.65)
            VStack(spacing: 14) {
                ForEach(panels, id: \.self) { panel in
                    VStack(alignment: .leading, spacing: 0) {
                        header(panel: panel, data: data, remotes: remotes, activeSource: activeSource,
                               activeSessionSource: activeSessionSource, sessions: sessions,
                               matching: matching, canMonth: canMonth,
                               effectiveRange: effectiveRange, sessionTools: availableSessionTools,
                               activeSessionTool: activeSessionTool)
                            .frame(height: workbench ? 46 : 40)
                        Rectangle().fill(Theme.hairline).frame(height: 1)
                        if panel == .sessions {
                            sessionsBody(matching, hasSessions: !sessions.isEmpty,
                                         hasFilters: activeSessionSource != .all || activeSessionTool != nil)
                        } else if let data {
                            usageBody(data, local: localData, remotes: remotes, activeSource: activeSource,
                                      effectiveRange: effectiveRange, width: size.size.width,
                                      compact: panels.count == 2 && usageHeight < 365)
                        } else {
                            emptyUsageView(hasRemotes: !remotes.isEmpty)
                        }
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                    .frame(height: panel == .usage && panels.count == 2 ? usageHeight : nil)
                    .padding(.trailing, gutter)
                    .clipShape(RoundedRectangle(cornerRadius: 16))
                    .padding(.trailing, -gutter)
                    .background(Theme.card, in: RoundedRectangle(cornerRadius: 16))
                    .overlay(RoundedRectangle(cornerRadius: 16).strokeBorder(Theme.cardBorder, lineWidth: workbench ? 1 : 0))
                    .shadow(color: Theme.cardShadow, radius: workbench ? 8 : 0, y: workbench ? 2 : 0)
                }
            }
        }
        .onChange(of: sessionQuery.isEmpty) { _, empty in
            if empty {
                maximized = beforeSearch
            } else {
                beforeSearch = maximized
                maximized = .sessions
            }
        }
        .task(id: engine.agentRefreshNonce) {
            guard !engine.demo, !IslandPreview.active else { return }
            let nonce = engine.agentRefreshNonce
            var manual = nonce != 0
            while !Task.isCancelled {
                let force = manual
                manual = false
                let cached = engine.currentLocalAgentUsage
                let needsNetworkOrDisk = force || !cached.hasDashboard || cached.snapshot == nil
                if needsNetworkOrDisk { engine.localAgentUsageRefreshing = true }
                let (result, prices) = await engine.refreshLocalAgentUsage(dashboard: true, force: force)
                if engine.agentRefreshNonce == nonce { engine.localAgentUsageRefreshing = false }
                guard !Task.isCancelled else { return }
                localSnapshot = result
                modelPrices = prices
                loading = false
                try? await Task.sleep(for: .seconds(MonitorEngine.nextUsageDelay))
            }
        }
    }

    private func isRemote(_ source: UsageSource) -> Bool {
        if case .host = source { return true }
        return false
    }

    private func activeUsageData(source: UsageSource, local: [String: Any]?,
                                 remotes: [(id: UUID, name: String, data: RemoteAgentData)]) -> [String: Any]? {
        let prices = modelPrices
        switch source {
        case .local:
            return local
        case .host(let id):
            guard let host = remotes.first(where: { $0.id == id }) else { return nil }
            return engine.cachedRemoteSnapshot(for: host.id, buckets: host.data.buckets, prices: prices)
        case .all:
            let remoteSnapshots = remotes.map { engine.cachedRemoteSnapshot(for: $0.id, buckets: $0.data.buckets, prices: prices) }
            return AIUsage.mergedSnapshot(local: local, remotes: remoteSnapshots)
        }
    }

    private func emptyUsageView(hasRemotes: Bool) -> some View {
        VStack(spacing: 8) {
            Image(systemName: "chart.bar.xaxis")
                .font(.system(size: 20, weight: .light))
                .foregroundStyle(Theme.tertiary)
            Text(loading && !hasRemotes
                 ? L("正在读取用量…", "Loading usage…")
                 : L("暂无用量数据（可在服务器设置中开启远端 AI Agent 采集）",
                     "No usage data (enable Remote AI Agents in host settings)"))
                .font(Theme.rounded(11.5, .medium))
                .foregroundStyle(Theme.secondary)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity)
    }

    // MARK: - 顶部栏

    @ViewBuilder
    private func header(panel: Tab, data: [String: Any]?,
                        remotes: [(id: UUID, name: String, data: RemoteAgentData)],
                        activeSource: UsageSource,
                        activeSessionSource: UsageSource,
                        sessions: [AgentSession],
                        matching: [AgentSession],
                        canMonth: Bool, effectiveRange: UsageRange,
                        sessionTools: [String], activeSessionTool: String?) -> some View {
        let waitingCount = matching.filter { $0.state == .attention }.count
        let errorCount = matching.filter { $0.state == .error }.count
        let workingCount = matching.filter { $0.state == .working }.count
        let title = Group {
            if workbench {
                Text(panel == .usage ? L("Token 用量", "Token Usage") : L("会话", "Sessions"))
                    .font(Theme.rounded(15, .semibold)).foregroundStyle(Theme.text)
                if panel == .sessions {
                    Text("\(matching.count)").font(Theme.rounded(12, .semibold).monospacedDigit())
                        .foregroundStyle(Theme.secondary)
                }
            } else {
                tabSwitcher(sessionCount: sessions.count, waiting: sessions.filter { $0.state == .attention }.count)
            }
        }
        let controls = Group {
            if panel == .usage {
                if data != nil {
                    rangeSwitcher(canMonth: canMonth, active: effectiveRange)
                }
                if !remotes.isEmpty {
                    ViewThatFits(in: .horizontal) {
                        sourceSwitcher(remotes: remotes, active: activeSource, sessions: sessions, inline: 2)
                        sourceSwitcher(remotes: remotes, active: activeSource, sessions: sessions, inline: 0)
                    }
                }
            } else {
                HStack(spacing: 4) {
                    ForEach(SessionFilter.allCases, id: \.self) { f in
                        if f != .error || errorCount > 0 || sessionStatus == .error {
                            let badge = f == .attention ? waitingCount : (f == .error ? errorCount : (f == .working ? workingCount : 0))
                            let tint: Color = f == .attention ? Theme.amber : (f == .error ? Theme.coral : (f == .working ? Theme.mint : Theme.cyan))
                            sessionFilterPill(title: f.label, badge: badge, tint: tint, selected: sessionStatus == f) {
                                sessionStatus = f
                            }
                        }
                    }
                }
                if sessionTools.count > 1 || activeSessionTool != nil || !remotes.isEmpty {
                    ViewThatFits(in: .horizontal) {
                        ForEach([false, true], id: \.self) { compact in
                            HStack(spacing: 8) {
                                if sessionTools.count > 1 || activeSessionTool != nil {
                                    sessionToolMenu(tools: sessionTools, active: activeSessionTool, compact: compact)
                                }
                                if !remotes.isEmpty {
                                    sessionSourceMenu(remotes: remotes, active: activeSessionSource, compact: compact)
                                }
                            }
                        }
                    }
                }
            }
        }
        HStack(spacing: 8) {
            title.fixedSize()
            Spacer(minLength: 4)
            controls
            if workbench { expandButton(panel) }
        }
        .padding(.horizontal, 14)
    }

    private func expandButton(_ panel: Tab) -> some View {
        IslandIconButton(systemName: maximized == nil ? "arrow.up.left.and.arrow.down.right" : "arrow.down.right.and.arrow.up.left",
                         help: maximized == nil ? L("放大此区域", "Expand Section") : L("显示用量与会话", "Show Both Sections")) {
            maximized = maximized == nil ? panel : nil
        }
    }

    private func rangeSwitcher(canMonth: Bool, active: UsageRange) -> some View {
        let items: [UsageRange] = canMonth ? [.today, .week, .month] : [.today, .week]
        return HStack(spacing: 2) {
            ForEach(items, id: \.self) { item in
                let selected = active == item
                Button {
                    withAnimation(.easeInOut(duration: 0.14)) { range = item; selectedDay = nil }
                } label: {
                    Text(item.label)
                        .font(Theme.rounded(10.5, selected ? .semibold : .medium).monospacedDigit())
                        .foregroundStyle(selected ? Theme.text : Theme.secondary)
                        .padding(.horizontal, 7).padding(.vertical, 3)
                        .background(selected ? Theme.surfaceStrong : Color.clear, in: Capsule())
                        .contentShape(Capsule())
                }
                .buttonStyle(.plain)
                .help(item == .month && selectedSource == .all && !engine.remoteAgentHosts.isEmpty
                      ? L("本机 30 天 + 远端近 7 天", "Local 30d + remote 7d")
                      : L("按此时段汇总用量，趋势图单独切换", "Usage totals for this period. The chart has its own time scale."))
            }
        }
        .padding(2)
        .background(Theme.surface, in: Capsule())
        .overlay(Capsule().strokeBorder(Theme.hairline, lineWidth: 0.75))
    }

    private func tabSwitcher(sessionCount: Int, waiting: Int) -> some View {
        HStack(spacing: 2) {
            tabPill(title: L("用量", "Usage"), icon: "chart.bar.fill", iconColor: Theme.cyan,
                    badge: nil, badgeColor: Theme.clearFallback, selected: tab == .usage) {
                setTab(.usage)
            }
            tabPill(title: L("会话 \(sessionCount)", "Sessions · \(sessionCount)"),
                    icon: waiting > 0 ? "exclamationmark.bubble.fill" : "terminal",
                    iconColor: waiting > 0 ? Theme.amber : Theme.violet,
                    badge: waiting > 0 ? "\(waiting)" : nil, badgeColor: Theme.amber,
                    selected: tab == .sessions) {
                setTab(.sessions)
            }
        }
        .padding(2.5)
        .background(Theme.surface, in: Capsule())
        .overlay(Capsule().strokeBorder(Theme.hairline, lineWidth: 0.75))
    }

    private func tabPill(title: String, icon: String, iconColor: Color, badge: String?, badgeColor: Color,
                         selected: Bool, action: @escaping () -> Void) -> some View {
        Button {
            withAnimation(.easeInOut(duration: 0.16)) { action() }
        } label: {
            HStack(spacing: 4) {
                Image(systemName: icon)
                    .font(.system(size: 10, weight: .semibold))
                    .foregroundStyle(selected || badge != nil ? iconColor : Theme.tertiary)
                Text(title)
                    .font(Theme.rounded(11, selected ? .semibold : .medium).monospacedDigit())
                    .foregroundStyle(selected ? Theme.text : Theme.secondary)
                    .lineLimit(1)
                if let badge {
                    Text(badge)
                        .font(Theme.rounded(9.5, .bold).monospacedDigit())
                        .foregroundStyle(.black)
                        .padding(.horizontal, 4.5).padding(.vertical, 0.5)
                        .background(badgeColor, in: Capsule())
                }
            }
            .fixedSize()
            .padding(.horizontal, 8.5).padding(.vertical, 3.5)
            .background(selected ? Theme.surfaceStrong : Color.clear, in: Capsule())
            .contentShape(Capsule())
        }
        .buttonStyle(.plain)
    }

    private func sourceStatusDot(for source: UsageSource,
                                 sessions: [AgentSession],
                                 remotes: [(id: UUID, name: String, data: RemoteAgentData)]) -> (color: Color, help: String)? {
        let matched = sessions.filter { s in
            switch source {
            case .all: return true
            case .local: return s.hostName.isEmpty
            case .host(let id):
                if let hid = s.hostID { return hid == id }
                let hostName = remotes.first { $0.id == id }?.name
                return hostName != nil && s.hostName == hostName
            }
        }
        let attn = matched.filter { $0.state == .attention }.count
        let err = matched.filter { $0.state == .error }.count
        let work = matched.filter { $0.state == .working }.count
        if attn > 0 { return (Theme.amber, L("\(attn) 个会话待确认", "\(attn) session(s) need attention")) }
        if err > 0 { return (Theme.coral, L("\(err) 个会话出错", "\(err) session(s) failed")) }
        if work > 0 { return (Theme.mint, L("\(work) 个会话工作中", "\(work) session(s) working")) }
        return nil
    }

    private func sourceSwitcher(remotes: [(id: UUID, name: String, data: RemoteAgentData)],
                                active: UsageSource,
                                sessions: [AgentSession],
                                inline: Int) -> some View {
        HStack(spacing: 4) {
            sourcePill(title: L("全部", "All"), icon: nil, dot: nil, selected: active == .all) { selectedSource = .all }
            let localDot = sourceStatusDot(for: .local, sessions: sessions, remotes: remotes)
            sourcePill(title: L("本机", "Local"), icon: "laptopcomputer", dot: localDot?.color,
                       help: localDot?.help, selected: active == .local) { selectedSource = .local }
            ForEach(remotes.prefix(inline), id: \.id) { host in
                let hDot = sourceStatusDot(for: .host(host.id), sessions: sessions, remotes: remotes)
                sourcePill(title: host.name, icon: "server.rack", dot: hDot?.color,
                           help: hDot?.help, selected: active == .host(host.id)) {
                    selectedSource = .host(host.id)
                }
            }
            if remotes.count > inline {
                let extraSelected = { () -> String? in
                    if case .host(let id) = active, let match = remotes.dropFirst(inline).first(where: { $0.id == id }) {
                        return match.name
                    }
                    return nil
                }()
                let extraDots = remotes.dropFirst(inline).compactMap { sourceStatusDot(for: .host($0.id), sessions: sessions, remotes: remotes) }
                let extraDotColor: Color? = extraDots.contains(where: { $0.color == Theme.amber }) ? Theme.amber
                    : (extraDots.contains(where: { $0.color == Theme.coral }) ? Theme.coral : extraDots.first?.color)
                let labelView = HStack(spacing: 3.5) {
                    Image(systemName: "server.rack").font(.system(size: 8.5, weight: .semibold))
                    Text(extraSelected ?? L("+\(remotes.count - inline) 台", "+\(remotes.count - inline)"))
                        .lineLimit(1).truncationMode(.middle).frame(maxWidth: 72)
                    if let extraDotColor {
                        Circle().fill(extraDotColor).frame(width: 4.5, height: 4.5)
                    }
                    Image(systemName: "chevron.down").font(.system(size: 7.5, weight: .bold))
                }
                .font(Theme.rounded(10.5, extraSelected != nil ? .semibold : .medium))
                .foregroundStyle(extraSelected != nil ? Theme.text : Theme.secondary)
                .padding(.horizontal, 8).padding(.vertical, 3.5)
                .background(extraSelected != nil ? Theme.cyan.opacity(0.20) : Theme.surface, in: Capsule())
                .overlay(Capsule().strokeBorder(extraSelected != nil ? Theme.cyan.opacity(0.48) : Theme.hairline, lineWidth: 0.75))

                if IslandPreview.active {
                    labelView
                } else {
                    Menu {
                        ForEach(remotes.dropFirst(inline), id: \.id) { host in
                            Button { selectedSource = .host(host.id) } label: {
                                Label(host.name, systemImage: active == .host(host.id) ? "checkmark" : "")
                            }
                        }
                    } label: { labelView }
                    .menuStyle(.button)
                    .buttonStyle(.plain)
                    .menuIndicator(.hidden)
                    .fixedSize()
                    .help(extraSelected ?? L("其他服务器", "Other servers"))
                }
            }
        }
    }

    private func sessionToolMenu(tools: [String], active: String?, compact: Bool) -> some View {
        let raw = active.map { DisplayLink.toolName($0) } ?? L("全部工具", "All Tools")
        let title = raw.count > 12 ? String(raw.prefix(11)) + "…" : raw
        let labelView = HStack(spacing: 3.5) {
            Image(systemName: "wrench.and.screwdriver").font(.system(size: 8, weight: .semibold))
            if !compact { Text(title).lineLimit(1) }
            Image(systemName: "chevron.down").font(.system(size: 7.5, weight: .bold))
        }
        .fixedSize()
        .font(Theme.rounded(10.5, active != nil ? .semibold : .medium))
        .foregroundStyle(active != nil ? Theme.cyan : Theme.secondary)
        .padding(.horizontal, 8).padding(.vertical, 3.5)
        .background(active != nil ? Theme.cyan.opacity(0.18) : Theme.surface, in: Capsule())
        .overlay(Capsule().strokeBorder(active != nil ? Theme.cyan.opacity(0.45) : Theme.hairline, lineWidth: 0.75))

        return Group {
            if IslandPreview.active {
                labelView
            } else {
                Menu {
                    Button { sessionTool = nil } label: {
                        Label(L("全部工具", "All Tools"), systemImage: active == nil ? "checkmark" : "")
                    }
                    Divider()
                    ForEach(tools, id: \.self) { tool in
                        Button { sessionTool = tool } label: {
                            Label(DisplayLink.toolName(tool), systemImage: active == tool ? "checkmark" : "")
                        }
                    }
                } label: { labelView }
                .menuStyle(.button)
                .buttonStyle(.plain)
                .menuIndicator(.hidden)
                .fixedSize()
            }
        }
        .accessibilityLabel(L("会话工具 · ", "Session tool · ") + raw)
        .help(L("会话工具 · ", "Session tool · ") + raw)
    }

    private func sessionSourceMenu(remotes: [(id: UUID, name: String, data: RemoteAgentData)],
                                   active: UsageSource, compact: Bool) -> some View {
        let rawTitle: String = {
            switch active {
            case .all: return L("全部来源", "All Sources")
            case .local: return L("本机", "Local")
            case .host(let id): return remotes.first { $0.id == id }?.name ?? L("全部来源", "All Sources")
            }
        }()
        let title = rawTitle.count > 12 ? String(rawTitle.prefix(11)) + "…" : rawTitle
        let labelView = HStack(spacing: 3.5) {
            Image(systemName: active == .local ? "laptopcomputer" : "server.rack").font(.system(size: 8.5, weight: .semibold))
            if !compact { Text(title).lineLimit(1) }
            Image(systemName: "chevron.down").font(.system(size: 7.5, weight: .bold))
        }
        .fixedSize()
        .font(Theme.rounded(10.5, active != .all ? .semibold : .medium))
        .foregroundStyle(active != .all ? Theme.cyan : Theme.secondary)
        .padding(.horizontal, 8).padding(.vertical, 3.5)
        .background(active != .all ? Theme.cyan.opacity(0.18) : Theme.surface, in: Capsule())
        .overlay(Capsule().strokeBorder(active != .all ? Theme.cyan.opacity(0.45) : Theme.hairline, lineWidth: 0.75))

        return Group {
            if IslandPreview.active {
                labelView
            } else {
                Menu {
                    Button { sessionSource = .all } label: {
                        Label(L("全部来源", "All Sources"), systemImage: active == .all ? "checkmark" : "")
                    }
                    Button { sessionSource = .local } label: {
                        Label(L("本机", "Local"), systemImage: active == .local ? "checkmark" : "")
                    }
                    Divider()
                    ForEach(remotes, id: \.id) { host in
                        Button { sessionSource = .host(host.id) } label: {
                            Label(host.name, systemImage: active == .host(host.id) ? "checkmark" : "")
                        }
                    }
                } label: { labelView }
                .menuStyle(.button)
                .buttonStyle(.plain)
                .menuIndicator(.hidden)
                .fixedSize()
            }
        }
        .accessibilityLabel(L("会话来源 · ", "Session source · ") + rawTitle)
        .help(L("会话来源 · ", "Session source · ") + rawTitle)
    }

    private func sessionFilterPill(title: String, badge: Int, tint: Color, selected: Bool, action: @escaping () -> Void) -> some View {
        Button {
            withAnimation(.easeInOut(duration: 0.14)) { action() }
        } label: {
            HStack(spacing: 4) {
                Text(title).lineLimit(1)
                if badge > 0 {
                    Text("\(badge)").font(Theme.rounded(9.5, .bold).monospacedDigit())
                        .foregroundStyle(selected ? Theme.text : tint)
                }
            }
            .fixedSize()
            .font(Theme.rounded(10.5, selected ? .semibold : .medium))
            .foregroundStyle(selected ? Theme.text : Theme.secondary)
            .padding(.horizontal, 8).padding(.vertical, 3.5)
            .background(selected ? tint.opacity(0.20) : Theme.surface, in: Capsule())
            .overlay(Capsule().strokeBorder(selected ? tint.opacity(0.48) : Theme.hairline, lineWidth: 0.75))
        }
        .buttonStyle(.plain)
    }

    private func sourcePill(title: String, icon: String?, dot: Color? = nil, help: String? = nil,
                            selected: Bool, action: @escaping () -> Void) -> some View {
        Button {
            withAnimation(.easeInOut(duration: 0.14)) { action() }
        } label: {
            HStack(spacing: 3.5) {
                if let icon {
                    Image(systemName: icon).font(.system(size: 8.5, weight: .semibold))
                }
                Text(title).lineLimit(1).truncationMode(.middle).frame(maxWidth: 84)
                    .fixedSize(horizontal: true, vertical: false)
                if let dot {
                    Circle().fill(dot).frame(width: 4.5, height: 4.5)
                }
            }
            .font(Theme.rounded(10.5, selected ? .semibold : .medium))
            .foregroundStyle(selected ? Theme.text : Theme.secondary)
            .padding(.horizontal, 8).padding(.vertical, 3.5)
            .background(selected ? Theme.cyan.opacity(0.20) : Theme.surface, in: Capsule())
            .overlay(Capsule().strokeBorder(selected ? Theme.cyan.opacity(0.48) : Theme.hairline, lineWidth: 0.75))
        }
        .buttonStyle(.plain)
        .help(help.map { title + " · " + $0 } ?? (icon == nil ? L("合并本机和远端用量", "Combined local and remote usage") : title))
    }

    // MARK: - 用量视图（双列铺满，支持溢出滚动）

    private func filterPill(_ label: String, help: String, action: @escaping () -> Void) -> some View {
        Button {
            withAnimation(.easeInOut(duration: 0.14)) { action() }
        } label: {
            HStack(spacing: 3) {
                Text(label).lineLimit(1).truncationMode(.middle).frame(maxWidth: 84)
                Image(systemName: "xmark").font(.system(size: 7, weight: .bold))
            }
            .font(Theme.rounded(9, .semibold))
            .foregroundStyle(Theme.cyan)
            .padding(.horizontal, 6).padding(.vertical, 1.5)
            .background(Theme.cyan.opacity(0.15), in: Capsule())
        }
        .buttonStyle(.plain)
        .help(help)
    }

    private func usageBody(_ data: [String: Any],
                           local: [String: Any]?,
                           remotes: [(id: UUID, name: String, data: RemoteAgentData)],
                           activeSource: UsageSource,
                           effectiveRange: UsageRange, width: CGFloat, compact: Bool) -> some View {
        let view = resolvedUsage(from: data, range: effectiveRange, toolFilter: selectedTool, modelFilter: selectedModel)
        let padV: CGFloat = compact ? 8 : 12
        let gap: CGFloat = compact ? 6 : 10
        let roomy = workbench && width >= 800 && !compact
        let bars: CGFloat = compact ? 48 : (roomy ? 76 : 68)
        let hasCostData = view.hasCost || view.cost > 0
        let known = view.models.reduce(Int64(0)) { sum, row in
            sum + ((row["covered"] as? Int64) ?? (row["cost"] != nil ? row["tokens"] as? Int64 ?? 0 : 0))
        }
        let avgCall = view.calls > 0 ? Format.tokens(view.tokens / Int64(view.calls)) : "—"
        let canHours = view.hours.count == 24
        let showHours = chartMode == .hours24 && canHours
        let rangeShort = effectiveRange.label
        let rows = (data["daily"] as? [[String: Any]] ?? []).filter { row in
            (view.activeTool == nil || view.activeTool == row["app"] as? String) &&
            (view.activeModel == nil || view.activeModel == row["model"] as? String)
        }

        return MaybeScroll(showsIndicators: workbench) {
            HStack(alignment: .top, spacing: 0) {
                // 左列：Token 圆环（+ 昨日对比 / 工具或模型筛选标签）+ 4 项指标卡 + 构成图例 + 近 7 天 / 今日 24h 柱状图
                VStack(alignment: .leading, spacing: gap) {
                    HStack(alignment: .center, spacing: 10) {
                        VStack(spacing: 4) {
                            tokenRing(view.mix, tokens: view.tokens, range: effectiveRange, size: roomy ? 100 : 88)
                            if view.activeTool != nil || view.activeModel != nil {
                                VStack(spacing: 2.5) {
                                    if let activeTool = view.activeTool {
                                        filterPill(DisplayLink.toolName(activeTool), help: L("点击显示全部工具", "Show all tools")) {
                                            selectedTool = nil
                                        }
                                    }
                                    if let activeModel = view.activeModel {
                                        let mTitle = activeModel.isEmpty ? L("未知模型", "Unknown Model") : activeModel
                                        filterPill(mTitle, help: L("点击显示全部模型", "Show all models")) {
                                            selectedModel = nil
                                        }
                                    }
                                }
                            } else if effectiveRange == .today, view.days.count == 7, view.days[5] > 0 {
                                dayDeltaLabel(today: view.days[6], yesterday: view.days[5])
                            }
                        }
                        VStack(spacing: 6) {
                            HStack(spacing: 6) {
                                let reqTip = view.ttft > 0
                                    ? (view.err > 0
                                        ? L("失败 \(view.err) 次 · 首字平均 \(view.ttft) ms", "\(view.err) failed · avg TTFT \(view.ttft) ms")
                                        : L("首字平均延迟 \(view.ttft) ms", "Avg TTFT \(view.ttft) ms"))
                                    : (view.err > 0 ? L("失败 \(view.err) 次", "\(view.err) failed") : L("请求总数", "Total requests"))
                                metric(L("请求", "Requests"), "\(view.calls)", icon: "arrow.up.arrow.down", tint: Theme.blue,
                                       valueColor: Theme.text, badge: view.err > 0 ? "!\(view.err)" : nil, badgeColor: Theme.coral)
                                    .help(reqTip)
                                if hasCostData {
                                    let costText = (view.partialCost ? "~" : "") + String(format: "$%.2f", view.cost)
                                    let costTip: String = {
                                        if view.partialCost {
                                            return L("部分模型缺少单价（表内记为 —），仅统计已匹配价格的调用",
                                                     "Some models lack pricing (shown as —); total covers matched models only")
                                        }
                                        switch effectiveRange {
                                        case .today: return L("今日预估花费", "Estimated cost today")
                                        case .week: return L("近 7 天预估花费", "Estimated cost in 7 days")
                                        case .month: return L("近 30 天预估花费", "Estimated cost in 30 days")
                                        }
                                    }()
                                    metric(L("预估费用", "Est. Cost"), costText,
                                           icon: "dollarsign.circle", tint: Theme.amber, valueColor: Theme.text)
                                        .help(costTip)
                                } else if effectiveRange == .today {
                                    metric(L("近 7 天", "7d Total"), Format.tokens(view.weekTokens),
                                           icon: "calendar", tint: Theme.amber, valueColor: Theme.text)
                                } else {
                                    let dCount: Int64 = effectiveRange == .month ? 30 : 7
                                    metric(L("日均 Token", "Daily Avg"), Format.tokens(view.tokens / dCount),
                                           icon: "calendar", tint: Theme.amber, valueColor: Theme.text)
                                }
                            }
                            HStack(spacing: 6) {
                                metric(L("缓存命中", "Cache Hit"), view.cacheText, icon: "bolt.fill", tint: Theme.mint, valueColor: Theme.mint)
                                    .help(L("缓存读取 Token 占全部输入 Token 的比例", "Cache-read tokens as a share of input tokens"))
                                if view.speed > 0 {
                                    let speedTip = view.ttft > 0
                                        ? L("首字后生成速度（均值）· 首字延迟 \(view.ttft) ms",
                                            "Generation speed after first token · avg TTFT \(view.ttft) ms")
                                        : L("有计时的流式请求中，输出 Token 除以首字后的总生成时间",
                                            "Output tokens divided by generation time after the first token, for timed streaming requests")
                                    metric(L("输出速度", "Speed"), "\(view.speed) tok/s",
                                           icon: "gauge.with.needle", tint: Theme.cyan, valueColor: Theme.cyan)
                                        .help(speedTip)
                                } else {
                                    metric(L("单次均值", "Avg / Call"), avgCall,
                                           icon: "divide.circle", tint: Theme.cyan,
                                           valueColor: view.calls > 0 ? Theme.cyan : Theme.tertiary)
                                        .help(L("每次调用平均消耗 Token", "Average tokens per call"))
                                }
                            }
                        }
                    }
                    .fixedSize(horizontal: false, vertical: true)
                    tokenLegend(view.mix)
                    Rectangle().fill(Theme.hairline).frame(height: 1)
                    if showHours || view.days.count == 7 {
                        let dailyAvg = view.weekTokens / 7
                        let peakHour = showHours ? view.hours.enumerated().max(by: { $0.element < $1.element }) : nil
                        HStack(alignment: .firstTextBaseline, spacing: 6) {
                            Text(showHours ? L("今日 24 小时", "Today Hourly") : L("近 7 天趋势", "7-Day Trend"))
                                .font(Theme.rounded(11.5, .semibold)).foregroundStyle(Theme.text)
                            if showHours, let peak = peakHour, peak.element > 0 {
                                Text(L("峰值 \(peak.offset)时", "peak \(peak.offset)h"))
                                    .font(Theme.rounded(10, .medium).monospacedDigit())
                                    .foregroundStyle(Theme.tertiary)
                            } else if !showHours && dailyAvg > 0 {
                                Text(L("日均 \(Format.tokens(dailyAvg))", "avg \(Format.tokens(dailyAvg))"))
                                    .font(Theme.rounded(10, .medium).monospacedDigit())
                                    .foregroundStyle(Theme.tertiary)
                            }
                            Spacer()
                            if canHours && view.days.count == 7 {
                                chartToggle
                            }
                            Text(Format.tokens(showHours ? view.hours.reduce(0, +) : view.weekTokens))
                                .font(Theme.rounded(11.5, .semibold).monospacedDigit()).foregroundStyle(Theme.cyan)
                        }
                        if showHours {
                            chart24h(view.hours, barHeight: bars)
                        } else {
                            chart(view.days, rows: rows, barHeight: bars)
                        }
                    }
                }
                .safeAreaInset(edge: .bottom, spacing: 4) {
                    if effectiveRange == .month && activeSource == .all && !remotes.isEmpty {
                        Text(L("本机 30 天 · 远端 7 天", "Local 30d · remote 7d")).font(Theme.rounded(10)).foregroundStyle(Theme.secondary)
                    }
                    if view.partialCost && hasCostData && view.tokens > 0 {
                        Text(L("计价覆盖 ", "Pricing covers ") + Format.percent(min(1, Double(known) / Double(view.tokens))) + L(" Token", " of tokens"))
                            .font(Theme.rounded(10)).foregroundStyle(Theme.amber)
                            .help(L("仅统计有单价的模型，实际费用可能更高", "The estimate only covers models with known prices"))
                    }
                }
                .padding(.horizontal, 12)
                .padding(.vertical, padV)
                .frame(width: workbench ? min(480, max(284, width * 0.42)) : 284, alignment: .topLeading)

                Rectangle().fill(Theme.hairline).frame(width: 1)

                // 右列：按模型 + 按工具 / 按来源
                VStack(alignment: .leading, spacing: gap) {
                    if let day = selectedDay, !showHours, !rows.isEmpty {
                        dayBreakdown(day, rows: rows.filter { $0["day"] as? Int == day })
                    } else {
                    modelSection(view.models, total: view.modelTotal, rangeLabel: rangeShort,
                                     activeTool: view.activeTool, wide: workbench && width >= 800, compact: compact)
                    if !view.tools.isEmpty || (!remotes.isEmpty && activeSource == .all) {
                        Rectangle().fill(Theme.hairline).frame(height: 1)
                        let showSources = breakdown == .bySource && !remotes.isEmpty && activeSource == .all
                        if showSources {
                            let sources = sourceTotals(local: local, remotes: remotes, range: effectiveRange)
                            sourcesSection(sources, total: view.overallTotal, rangeLabel: rangeShort, hasSwitch: true)
                        } else {
                            toolsSection(view.tools, total: view.overallTotal, rangeLabel: rangeShort,
                                         canSwitchSource: !remotes.isEmpty && activeSource == .all, compact: compact)
                        }
                    }
                    }
                }
                .padding(.horizontal, 12)
                .padding(.vertical, padV)
                .frame(maxWidth: .infinity, alignment: .topLeading)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }

    private var chartToggle: some View {
        HStack(spacing: 4) {
            Button {
                withAnimation(.easeInOut(duration: 0.14)) { chartMode = .days7 }
            } label: {
                Text(L("7 天", "7d"))
                    .font(Theme.rounded(9.5, chartMode == .days7 ? .semibold : .medium))
                    .foregroundStyle(chartMode == .days7 ? Theme.cyan : Theme.tertiary)
            }.buttonStyle(.plain)
            .help(L("近 7 天每日 Token 用量", "Daily token usage over the last 7 days"))
            Text("·").font(Theme.rounded(9.5)).foregroundStyle(Theme.tertiary)
            Button {
                withAnimation(.easeInOut(duration: 0.14)) { chartMode = .hours24 }
            } label: {
                Text(L("24h", "24h"))
                    .font(Theme.rounded(9.5, chartMode == .hours24 ? .semibold : .medium))
                    .foregroundStyle(chartMode == .hours24 ? Theme.cyan : Theme.tertiary)
            }.buttonStyle(.plain)
            .help(L("今日每小时 Token 用量", "Hourly token usage today"))
        }
        .padding(.trailing, 4)
    }

    private var modelViewSwitch: some View {
        HStack(spacing: 4) {
            Button {
                withAnimation(.easeInOut(duration: 0.14)) { modelView = .usage }
            } label: {
                Text(L("用量", "Usage"))
                    .font(Theme.rounded(9.5, modelView == .usage ? .semibold : .medium))
                    .foregroundStyle(modelView == .usage ? Theme.cyan : Theme.tertiary)
            }.buttonStyle(.plain)
            .help(L("按模型查看 Token 占比、请求数和费用", "Token share, requests and cost by model"))
            Text("·").font(Theme.rounded(9.5)).foregroundStyle(Theme.tertiary)
            Button {
                withAnimation(.easeInOut(duration: 0.14)) { modelView = .perf }
            } label: {
                Text(L("性能", "Perf"))
                    .font(Theme.rounded(9.5, modelView == .perf ? .semibold : .medium))
                    .foregroundStyle(modelView == .perf ? Theme.cyan : Theme.tertiary)
            }.buttonStyle(.plain)
            .help(L("按模型查看缓存命中率与请求性能", "Cache hit rate and request performance by model"))
        }
        .fixedSize()
    }

    private struct ResolvedUsage {
        var tokens: Int64
        var modelTotal: Int64
        var overallTotal: Int64
        var calls: Int
        var err: Int
        var cost: Double
        var hasCost: Bool
        var partialCost: Bool
        var cacheText: String
        var speed: Int
        var ttft: Int
        var mix: [Int64]
        var models: [[String: Any]]
        var days: [Int64]
        var hours: [Int64]
        var weekTokens: Int64
        var weekCost: Double
        var tools: [(app: String, tokens: Int64, window: [String: Any]?)]
        var activeTool: String?
        var activeModel: String?
    }

    private func activeTools(from data: [String: Any]?, range: UsageRange) -> [(app: String, tokens: Int64, window: [String: Any]?)] {
        let key = range == .month ? "month" : (range == .week ? "week" : "today")
        return (data?["tools"] as? [[String: Any]] ?? []).compactMap { row -> (String, Int64, [String: Any]?)? in
            guard let app = row["app"] as? String else { return nil }
            let period = row[key] as? [String: Any]
            let count = period?["tokens"] as? Int64 ?? 0
            let win = row["window"] as? [String: Any]
            guard count > 0 || win != nil else { return nil }
            return (app, count, win)
        }.sorted { $0.1 == $1.1 ? $0.0 < $1.0 : $0.1 > $1.1 }
    }

    private func sourceTotals(local: [String: Any]?,
                              remotes: [(id: UUID, name: String, data: RemoteAgentData)],
                              range: UsageRange) -> [(source: UsageSource, label: String, tokens: Int64, color: Color)] {
        var out: [(UsageSource, String, Int64, Color)] = []
        let localKey = range == .month ? "month" : (range == .week ? "week" : "today")
        let remKey = range == .today ? "today" : "week"
        let localTok = (local?[localKey] as? [String: Any])?["tokens"] as? Int64 ?? 0
        if local != nil {
            out.append((.local, L("本机", "Local"), localTok, Theme.blue))
        }
        let palette = [Theme.cyan, Theme.mint, Theme.violet, Theme.amber]
        for (idx, host) in remotes.enumerated() {
            let snap = engine.cachedRemoteSnapshot(for: host.id, buckets: host.data.buckets, prices: modelPrices)
            let tok = (snap[remKey] as? [String: Any])?["tokens"] as? Int64 ?? 0
            out.append((.host(host.id), host.name, tok, palette[idx % palette.count]))
        }
        return out.sorted { $0.2 == $1.2 ? $0.1 < $1.1 : $0.2 > $1.2 }
    }

    private func cachePercentText(cacheVal: Int, mix: [Int64]) -> String {
        if mix.count == 4 {
            let cacheable = mix[0] + mix[2] + mix[3]
            if cacheable > 0 {
                if cacheVal >= 0 { return String(format: "%.1f%%", Double(cacheVal) / 10) }
                return String(format: "%.1f%%", Double(mix[2]) * 100 / Double(cacheable))
            }
        } else if cacheVal >= 0 {
            return String(format: "%.1f%%", Double(cacheVal) / 10)
        }
        return "—"
    }

    private func resolvedUsage(from data: [String: Any], range: UsageRange,
                               toolFilter: String?, modelFilter: String?) -> ResolvedUsage {
        let toolsList = activeTools(from: data, range: range)
        let overallWeek = data["week"] as? [String: Any] ?? [:]
        let details = data["dashboard"] as? [String: Any] ?? [:]
        let key = range == .month ? "month" : (range == .week ? "week" : "today")
        let gp = data[key] as? [String: Any] ?? (data["today"] as? [String: Any] ?? [:])
        let overallTotal = gp["tokens"] as? Int64 ?? 0

        let matchedRow = toolFilter.flatMap { t in
            (data["tools"] as? [[String: Any]] ?? []).first { ($0["app"] as? String) == t }
        }
        let baseTokens: Int64
        let baseCalls: Int
        let baseErr: Int
        let baseCost: Double
        let baseHasCost: Bool
        let basePartial: Bool
        let baseCache: String
        let baseSpeed: Int
        let baseTTFT: Int
        let baseMix: [Int64]
        let baseModels: [[String: Any]]
        let baseDays: [Int64]
        let baseHours: [Int64]
        let baseWeekTokens: Int64
        let baseWeekCost: Double
        let baseWeekModels: [[String: Any]]
        let activeTool = matchedRow?["app"] as? String

        if let row = matchedRow {
            let p = row[key] as? [String: Any] ?? [:]
            let w = row["week"] as? [String: Any] ?? [:]
            let parts = p["mix"] as? [Int64] ?? []
            baseTokens = p["tokens"] as? Int64 ?? 0
            baseCalls = p["calls"] as? Int ?? 0
            baseErr = p["err"] as? Int ?? 0
            baseCost = p["cost"] as? Double ?? 0
            baseHasCost = (row["hasCost"] as? Bool ?? false) || baseCost > 0
            basePartial = (data["partialCost"] as? Bool ?? false) && !(row["hasCost"] as? Bool ?? true)
            baseCache = cachePercentText(cacheVal: p["cache"] as? Int ?? -1, mix: parts)
            baseSpeed = p["tps"] as? Int ?? 0
            baseTTFT = p["ttft"] as? Int ?? 0
            baseMix = parts
            baseModels = range == .today ? (row["models"] as? [[String: Any]] ?? []) : (p["models"] as? [[String: Any]] ?? [])
            baseDays = row["days"] as? [Int64] ?? (data["days"] as? [Int64] ?? [])
            baseHours = row["hours"] as? [Int64] ?? []
            baseWeekTokens = w["tokens"] as? Int64 ?? 0
            baseWeekCost = w["cost"] as? Double ?? 0
            baseWeekModels = w["models"] as? [[String: Any]] ?? []
        } else {
            let parts: [Int64] = {
                if range == .today { return details["mix"] as? [Int64] ?? [] }
                if let m = gp["mix"] as? [Int64], m.count == 4 { return m }
                if range == .month {
                    return [gp["in"] as? Int64 ?? 0, gp["out"] as? Int64 ?? 0, gp["cr"] as? Int64 ?? 0, gp["cw"] as? Int64 ?? 0]
                }
                return []
            }()
            baseTokens = overallTotal
            baseCalls = gp["calls"] as? Int ?? 0
            baseErr = gp["err"] as? Int ?? 0
            baseCost = gp["cost"] as? Double ?? 0
            baseHasCost = (data["hasCost"] as? Bool ?? false) || baseCost > 0
            basePartial = data["partialCost"] as? Bool ?? false
            baseCache = cachePercentText(cacheVal: gp["cache"] as? Int ?? -1, mix: parts)
            baseSpeed = range == .today ? (details["tps"] as? Int ?? 0) : (gp["tps"] as? Int ?? 0)
            baseTTFT = gp["ttft"] as? Int ?? 0
            baseMix = parts
            baseModels = range == .today ? (details["models"] as? [[String: Any]] ?? []) : (gp["models"] as? [[String: Any]] ?? [])
            baseDays = data["days"] as? [Int64] ?? []
            baseHours = data["hours"] as? [Int64] ?? []
            baseWeekTokens = overallWeek["tokens"] as? Int64 ?? 0
            baseWeekCost = overallWeek["cost"] as? Double ?? 0
            baseWeekModels = overallWeek["models"] as? [[String: Any]] ?? []
        }

        if let modelFilter,
           let me = baseModels.first(where: { ($0["model"] as? String ?? "") == modelFilter }) {
            let mMix = me["mix"] as? [Int64] ?? []
            let mDays = me["days"] as? [Int64] ?? baseDays
            let mHours = me["hours"] as? [Int64] ?? baseHours
            let weekEntry = baseWeekModels.first { ($0["model"] as? String ?? "") == modelFilter }
            let mWeekTok = (weekEntry?["tokens"] as? Int64)
                ?? ((me["days"] as? [Int64])?.reduce(0, +))
                ?? (me["tokens"] as? Int64 ?? 0)
            let mCost = me["cost"] as? Double ?? 0
            return ResolvedUsage(
                tokens: me["tokens"] as? Int64 ?? 0,
                modelTotal: baseTokens,
                overallTotal: overallTotal,
                calls: me["calls"] as? Int ?? 0,
                err: me["err"] as? Int ?? 0,
                cost: mCost,
                hasCost: me["cost"] != nil,
                partialCost: false,
                cacheText: cachePercentText(cacheVal: me["cache"] as? Int ?? -1, mix: mMix),
                speed: me["tps"] as? Int ?? 0,
                ttft: me["ttft"] as? Int ?? 0,
                mix: mMix,
                models: baseModels,
                days: mDays,
                hours: mHours,
                weekTokens: mWeekTok,
                weekCost: weekEntry?["cost"] as? Double ?? 0,
                tools: toolsList,
                activeTool: activeTool,
                activeModel: modelFilter
            )
        }

        let known = baseModels.reduce(Int64(0)) { sum, row in
            sum + ((row["covered"] as? Int64) ?? (row["cost"] != nil ? row["tokens"] as? Int64 ?? 0 : 0))
        }
        return ResolvedUsage(
            tokens: baseTokens,
            modelTotal: baseTokens,
            overallTotal: overallTotal,
            calls: baseCalls,
            err: baseErr,
            cost: baseCost,
            hasCost: baseModels.isEmpty ? baseHasCost && baseTokens == 0 : known > 0,
            partialCost: baseModels.isEmpty ? basePartial : known < baseTokens,
            cacheText: baseCache,
            speed: baseSpeed,
            ttft: baseTTFT,
            mix: baseMix,
            models: baseModels,
            days: baseDays,
            hours: baseHours,
            weekTokens: baseWeekTokens,
            weekCost: baseWeekCost,
            tools: toolsList,
            activeTool: activeTool,
            activeModel: nil
        )
    }

    @ViewBuilder
    private func modelSection(_ models: [[String: Any]], total: Int64, rangeLabel: String, activeTool: String?,
                              wide: Bool, compact: Bool) -> some View {
        let limit = 5
        let visible = showAllModels ? models : Array(models.prefix(limit))
        let hiddenCount = max(0, models.count - limit)
        let hasAnyCost = visible.contains { ($0["cost"] as? Double) != nil }
        let hasTiming = models.contains { ($0["tps"] as? Int ?? 0) > 0 || ($0["ttft"] as? Int ?? 0) > 0 }
        VStack(alignment: .leading, spacing: compact ? 3 : 5) {
            HStack(spacing: 6) {
                Text("\(activeTool.map { "\(DisplayLink.toolName($0)) · " } ?? "")\(L("\(rangeLabel)按模型", "By Model · \(rangeLabel)"))")
                    .font(Theme.rounded(11.5, .semibold)).foregroundStyle(Theme.text).lineLimit(1)
                Spacer(minLength: 4)
                modelViewSwitch
                if hiddenCount > 0 {
                    Button {
                        withAnimation(.easeInOut(duration: 0.16)) { showAllModels.toggle() }
                    } label: {
                        HStack(spacing: 3) {
                            Text(showAllModels ? L("收起", "Less") : L("展开 +\(hiddenCount)", "+\(hiddenCount) more"))
                            Image(systemName: showAllModels ? "chevron.up" : "chevron.down")
                                .font(.system(size: 8.5, weight: .bold))
                        }
                        .font(Theme.rounded(10, .semibold))
                        .foregroundStyle(Theme.cyan)
                    }
                    .buttonStyle(.plain)
                    .fixedSize()
                }
            }
            if models.isEmpty {
                Text(L("暂无模型记录", "No model calls"))
                    .font(Theme.rounded(11)).foregroundStyle(Theme.secondary)
                    .padding(.vertical, 6)
            } else {
                if modelView == .perf {
                    modelPerfRow(L("模型", "Model"),
                                 col1: L("缓存", "Cache"),
                                 col2: hasTiming ? L("速度", "Speed") : L("均耗", "Avg"),
                                 col3: hasTiming ? L("首字", "TTFT") : L("请求", "Calls"),
                                 isHeader: true,
                                 col2Color: Theme.tertiary,
                                 col3Color: Theme.tertiary,
                                 selected: false, wide: wide)
                        .padding(.horizontal, 4)
                } else {
                    modelRow(L("模型", "Model"), tokens: "Token", share: L("占比", "Share"),
                             calls: L("请求", "Calls"), costText: hasAnyCost ? L("费用", "Cost") : nil,
                             showCostCol: hasAnyCost, ratio: nil, selected: false, wide: wide)
                        .padding(.horizontal, 4)
                }
                ForEach(visible.indices, id: \.self) { index in
                    let entry = visible[index]
                    let rawName = entry["model"] as? String ?? ""
                    let displayName = rawName.isEmpty ? L("未知模型", "Unknown Model") : rawName
                    let count = entry["tokens"] as? Int64 ?? 0
                    let calls = entry["calls"] as? Int ?? 0
                    let err = entry["err"] as? Int ?? 0
                    let tps = entry["tps"] as? Int ?? 0
                    let ttft = entry["ttft"] as? Int ?? 0
                    let mix = entry["mix"] as? [Int64] ?? []
                    let cacheStr = cachePercentText(cacheVal: entry["cache"] as? Int ?? -1, mix: mix)
                    let isSelected = selectedModel == rawName
                    let tip = modelRowTooltip(name: displayName, calls: calls, err: err, count: count,
                                              mix: mix, cache: cacheStr, tps: tps, ttft: ttft, selected: isSelected)
                    Button {
                        withAnimation(.easeInOut(duration: 0.14)) {
                            selectedModel = isSelected ? nil : rawName
                        }
                    } label: {
                        Group {
                            if modelView == .perf {
                                let col2 = hasTiming
                                    ? (tps > 0 ? "\(tps) t/s" : "—")
                                    : (calls > 0 ? Format.tokens(count / Int64(calls)) : "—")
                                let col3 = hasTiming
                                    ? (ttft > 0 ? (ttft >= 1000 ? String(format: "%.1fs", Double(ttft) / 1000) : "\(ttft)ms") : "—")
                                    : "\(calls)"
                                let c2Color: Color = hasTiming ? (tps > 0 ? Theme.cyan : Theme.tertiary) : Theme.cyan
                                let c3Color: Color = hasTiming ? (ttft > 0 ? Theme.secondary : Theme.tertiary) : (err > 0 ? Theme.coral : Theme.secondary)
                                modelPerfRow(displayName, col1: cacheStr, col2: col2, col3: col3,
                                             isHeader: false, col2Color: c2Color, col3Color: c3Color, selected: isSelected, wide: wide)
                            } else {
                                let c = entry["cost"] as? Double
                                let ratio = Double(count) / Double(max(1, total))
                                let costLabel: String? = {
                                    guard hasAnyCost else { return nil }
                                    guard let c else { return "—" }
                                    if c >= 0.01 { return String(format: "$%.2f", c) }
                                    if c > 0 { return "<$0.01" }
                                    return "$0.00"
                                }()
                                modelRow(displayName,
                                         tokens: Format.tokens(count),
                                         share: ratio > 0 && ratio < 0.01 ? "<1%" : Format.percent(ratio),
                                         calls: "\(calls)",
                                         costText: costLabel,
                                         showCostCol: hasAnyCost,
                                         ratio: ratio,
                                         selected: isSelected, wide: wide)
                            }
                        }
                        .padding(.horizontal, 4).padding(.vertical, 1.5)
                        .background(isSelected ? Theme.cyan.opacity(0.12) : Color.clear, in: RoundedRectangle(cornerRadius: 6))
                        .overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(isSelected ? Theme.cyan.opacity(0.35) : Color.clear, lineWidth: 0.75))
                        .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .help(tip)
                }
            }
        }
    }

    private func modelRowTooltip(name: String, calls: Int, err: Int, count: Int64, mix: [Int64],
                                 cache: String, tps: Int, ttft: Int, selected: Bool) -> String {
        var lines: [String] = []
        var head = name
        if calls > 0 { head += " · \(calls) \(L("次调用", "calls"))" }
        if err > 0 { head += " · \(L("失败 \(err) 次", "\(err) failed"))" }
        lines.append(head)
        if mix.count == 4, mix.reduce(0, +) > 0 {
            var mp = [L("输入 \(Format.tokens(mix[0]))", "In \(Format.tokens(mix[0]))"),
                      L("输出 \(Format.tokens(mix[1]))", "Out \(Format.tokens(mix[1]))"),
                      L("缓存读 \(Format.tokens(mix[2]))", "Cache \(Format.tokens(mix[2]))")]
            if mix[3] > 0 { mp.append(L("缓存写 \(Format.tokens(mix[3]))", "Write \(Format.tokens(mix[3]))")) }
            lines.append(mp.joined(separator: " · "))
        }
        var perfParts: [String] = []
        if cache != "—" { perfParts.append(L("缓存命中 \(cache)", "Cache \(cache)")) }
        if tps > 0 { perfParts.append("\(tps) tok/s") }
        if ttft > 0 { perfParts.append("TTFT \(ttft) ms") }
        if calls > 0 { perfParts.append(L("均耗 \(Format.tokens(count / Int64(calls)))/次", "Avg \(Format.tokens(count / Int64(calls)))/call")) }
        if !perfParts.isEmpty { lines.append(perfParts.joined(separator: " · ")) }
        lines.append(selected ? L("点击取消模型筛选", "Click to clear model filter") : L("点击只看该模型", "Click to filter to this model"))
        return lines.joined(separator: "\n")
    }

    private func toolColor(_ app: String) -> Color {
        switch app {
        case "antigravity": return Theme.mint
        case "claude", "claude-desktop": return Theme.violet
        case "opencode": return Theme.amber
        case "dsh": return Theme.blue
        default: return Theme.cyan
        }
    }

    private func toolsSection(_ tools: [(app: String, tokens: Int64, window: [String: Any]?)],
                              total: Int64, rangeLabel: String, canSwitchSource: Bool, compact: Bool) -> some View {
        VStack(alignment: .leading, spacing: compact ? 3 : 6) {
            HStack {
                Text(L("\(rangeLabel)按工具", "By Tool · \(rangeLabel)"))
                    .font(Theme.rounded(11.5, .semibold)).foregroundStyle(Theme.text)
                Spacer()
                if canSwitchSource {
                    breakdownSwitch
                }
            }
            ForEach(tools.prefix(6), id: \.app) { item in
                let app = item.app, count = item.tokens
                let color = toolColor(app)
                let ratio = Double(count) / Double(max(1, total))
                let isSelected = selectedTool == app
                let winInfo: String? = {
                    guard app == "claude", let w = item.window,
                          let resetTs = (w["reset"] as? NSNumber)?.int64Value,
                          let wTok = (w["tokens"] as? NSNumber)?.int64Value, wTok > 0 else { return nil }
                    let left = max(0, Int(Date(timeIntervalSince1970: Double(resetTs)).timeIntervalSinceNow))
                    guard left > 0 else { return nil }
                    let h = left / 3600, m = (left % 3600) / 60
                    let leftText = h > 0 ? "\(h)h\(m)m" : "\(m)m"
                    return L("5h \(Format.tokens(wTok)) · \(leftText)后重置", "5h \(Format.tokens(wTok)) · \(leftText) left")
                }()
                Button {
                    withAnimation(.easeInOut(duration: 0.14)) {
                        selectedTool = isSelected ? nil : app
                    }
                } label: {
                    VStack(alignment: .leading, spacing: 2) {
                        HStack(spacing: 7) {
                            Circle().fill(color).frame(width: 5.5, height: 5.5)
                            Text(DisplayLink.toolName(app)).lineLimit(1).frame(width: 96, alignment: .leading)
                                .foregroundStyle(isSelected ? Theme.cyan : Theme.text)
                            meter(ratio, fill: AnyShapeStyle(color.opacity(0.85)))
                            Text(Format.tokens(count)).monospacedDigit()
                                .foregroundStyle(isSelected ? Theme.text : Theme.secondary)
                                .frame(minWidth: 44, alignment: .trailing)
                        }
                        if let winInfo {
                            Text(winInfo)
                                .font(Theme.rounded(9, .medium).monospacedDigit())
                                .foregroundStyle(Theme.violet.opacity(0.9))
                                .padding(.leading, 12.5)
                        }
                    }
                    .font(Theme.rounded(10.5, isSelected ? .semibold : .medium))
                    .padding(.horizontal, 4).padding(.vertical, 2)
                    .background(isSelected ? Theme.cyan.opacity(0.12) : Color.clear, in: RoundedRectangle(cornerRadius: 6))
                    .overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(isSelected ? Theme.cyan.opacity(0.35) : Color.clear, lineWidth: 0.75))
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .help(isSelected ? L("点击取消工具筛选", "Clear tool filter") : L("点击只看 \(DisplayLink.toolName(app))", "Filter to \(DisplayLink.toolName(app))"))
            }
        }
    }

    private func sourcesSection(_ sources: [(source: UsageSource, label: String, tokens: Int64, color: Color)],
                                total: Int64, rangeLabel: String, hasSwitch: Bool) -> some View {
        let sessions = Self.sessions(for: engine)
        let remotes = engine.remoteAgentHosts
        return VStack(alignment: .leading, spacing: 6) {
            HStack {
                Text(L("\(rangeLabel)按来源", "By Source · \(rangeLabel)"))
                    .font(Theme.rounded(11.5, .semibold)).foregroundStyle(Theme.text)
                Spacer()
                if hasSwitch {
                    breakdownSwitch
                }
            }
            ForEach(sources.prefix(4), id: \.label) { item in
                let dot = sourceStatusDot(for: item.source, sessions: sessions, remotes: remotes)
                Button {
                    withAnimation(.easeInOut(duration: 0.14)) {
                        selectedSource = item.source
                    }
                } label: {
                    HStack(spacing: 7) {
                        Circle().fill(item.color).frame(width: 5.5, height: 5.5)
                        HStack(spacing: 4) {
                            Text(item.label).lineLimit(1)
                            if let dot {
                                Circle().fill(dot.color).frame(width: 4.5, height: 4.5)
                            }
                        }
                        .frame(width: 96, alignment: .leading)
                        .foregroundStyle(Theme.text)
                        meter(Double(item.tokens) / Double(max(1, total)), fill: AnyShapeStyle(item.color.opacity(0.85)))
                        Text(Format.tokens(item.tokens)).monospacedDigit()
                            .foregroundStyle(Theme.secondary)
                            .frame(minWidth: 42, alignment: .trailing)
                    }
                    .font(Theme.rounded(10.5, .medium))
                    .padding(.vertical, 1)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .help(dot.map { "\(L("点击只看 \(item.label)", "Filter to \(item.label)")) · \($0.help)" }
                      ?? L("点击只看 \(item.label)", "Filter to \(item.label)"))
            }
        }
    }

    private var breakdownSwitch: some View {
        HStack(spacing: 6) {
            Button { breakdown = .byTool } label: {
                Text(L("工具", "Tool"))
                    .font(Theme.rounded(9.5, breakdown == .byTool ? .semibold : .medium))
                    .foregroundStyle(breakdown == .byTool ? Theme.cyan : Theme.tertiary)
            }.buttonStyle(.plain)
            .help(L("按工具统计 Token 用量", "Token usage by tool"))
            Text("·").font(Theme.rounded(9.5)).foregroundStyle(Theme.tertiary)
            Button { breakdown = .bySource } label: {
                Text(L("来源", "Source"))
                    .font(Theme.rounded(9.5, breakdown == .bySource ? .semibold : .medium))
                    .foregroundStyle(breakdown == .bySource ? Theme.cyan : Theme.tertiary)
            }.buttonStyle(.plain)
            .help(L("按本机和各台服务器统计 Token 用量", "Token usage by computer"))
        }
    }

    // MARK: - 会话视图

    @State private var showCompleted = false

    // 数字和状态筛选共用搜索、工具、来源范围，避免筛选后徽标仍显示全局数量。
    private func matchingSessions(_ sessions: [AgentSession],
                                  remotes: [(id: UUID, name: String, data: RemoteAgentData)],
                                  source: UsageSource, tool: String?) -> [AgentSession] {
        sessions.filter { s in
            if !sessionQuery.isEmpty && ![s.title, s.message, s.plan.now, s.model, s.cwd, s.hostName, DisplayLink.toolName(s.tool)]
                .contains(where: { $0.localizedCaseInsensitiveContains(sessionQuery) }) { return false }
            if let tool, AIUsage.canonicalTool(s.tool) != tool { return false }
            switch source {
            case .all: return true
            case .local: return s.hostName.isEmpty
            case .host(let id):
                if let hid = s.hostID { return hid == id }
                let hostName = remotes.first { $0.id == id }?.name
                return hostName != nil && s.hostName == hostName
            }
        }
    }

    private func sessionsBody(_ matching: [AgentSession], hasSessions: Bool, hasFilters: Bool) -> some View {
        let filtered = matching.filter { s in
            switch sessionStatus {
            case .all: return true
            case .attention: return s.state == .attention
            case .error: return s.state == .error
            case .working: return s.state == .working
            }
        }
        let completed = filtered.filter { $0.state == .done }.count
        let fold = !workbench && filtered.count > 4 && completed > 0
        return MaybeScroll(showsIndicators: true) {
            VStack(alignment: .leading, spacing: 0) {
                if filtered.isEmpty {
                    VStack(spacing: 8) {
                        PetView(mood: .idle, role: .agent, size: 31)
                        Text(!hasSessions ? L("暂无会话", "No sessions yet") : L("没有匹配的会话", "No matching sessions"))
                            .foregroundStyle(Theme.secondary)
                        if hasSessions && (sessionStatus != .all || hasFilters) {
                            Button {
                                sessionStatus = .all
                                sessionSource = .all
                                sessionTool = nil
                            } label: {
                                Text(L("清除筛选", "Clear Filters"))
                                    .font(Theme.rounded(10.5, .semibold))
                                    .foregroundStyle(Theme.cyan)
                                    .padding(.horizontal, 10).padding(.vertical, 3.5)
                                    .background(Theme.cyan.opacity(0.15), in: Capsule())
                            }
                            .buttonStyle(.plain)
                        }
                    }
                    .font(Theme.rounded(12, .medium))
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, workbench ? 16 : 48)
                } else {
                    ForEach(filtered.filter { !fold || $0.state != .done }, id: \.sessionKey) { session in
                        sessionRow(session)
                        if session.sessionKey != filtered.last?.sessionKey {
                            Rectangle().fill(Theme.hairline).frame(height: 1)
                        }
                    }
                    if fold {
                        Button {
                            showCompleted.toggle()
                        } label: {
                            Label(L("已完成 \(completed)", "Completed \(completed)"), systemImage: showCompleted ? "chevron.up" : "chevron.down")
                                .font(Theme.rounded(10.5, .medium)).foregroundStyle(Theme.secondary).padding(.vertical, 6)
                        }.buttonStyle(.plain)
                    }
                    if fold && showCompleted {
                        ForEach(filtered.filter { $0.state == .done }, id: \.sessionKey) { sessionRow($0) }
                    }
                }
            }
            .padding(.horizontal, 14)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
    }

    private func sessionRow(_ session: AgentSession) -> some View {
        let info = status(session.state)
        let project = DisplayLink.project(session.cwd)
        let tool = DisplayLink.toolName(session.tool)
        let title = session.title.isEmpty ? (project.isEmpty ? tool : project) : session.title
        let hasPlan = session.plan.total > 0
        let detail = hasPlan && !session.plan.now.isEmpty ? session.plan.now : session.message
        let resume = resumeCommand(for: session)
        let canOpenTerminal = !session.cwd.isEmpty || !session.hostName.isEmpty

        return HStack(alignment: .top, spacing: 9) {
            RoundedRectangle(cornerRadius: 1.5).fill(info.color).frame(width: 3).padding(.vertical, 2)
            VStack(alignment: .leading, spacing: workbench ? 5 : 4) {
                HStack(spacing: 6) {
                    if !session.hostName.isEmpty {
                        HStack(spacing: 3) {
                            Image(systemName: "server.rack").font(.system(size: 8.5, weight: .semibold))
                            Text(session.hostName).lineLimit(1).truncationMode(.middle).help(session.hostName)
                        }
                        .font(Theme.rounded(9.5, .semibold))
                        .foregroundStyle(Theme.cyan)
                        .padding(.horizontal, 5.5).padding(.vertical, 1.5)
                        .background(Theme.cyan.opacity(0.14), in: Capsule())
                    }
                    Text(tool).foregroundStyle(Theme.secondary).lineLimit(1)
                    if !project.isEmpty {
                        HStack(spacing: 3) {
                            Image(systemName: "folder").font(.system(size: 8.5))
                            Text(project).lineLimit(1).truncationMode(.middle)
                        }
                        .font(Theme.rounded(9.5, .medium))
                        .foregroundStyle(Theme.secondary)
                        .padding(.horizontal, 5.5).padding(.vertical, 1.5)
                        .background(Theme.surface, in: Capsule())
                        .help(session.cwd)
                    }
                    Spacer(minLength: 4)
                    Text(Format.relative(session.changedAt)).foregroundStyle(Theme.tertiary).fixedSize()
                        .help(L("最后活动 ", "Last activity ") + session.changedAt.formatted(date: .abbreviated, time: .standard))
                    Text("·").foregroundStyle(Theme.tertiary)
                    Text(info.label).foregroundStyle(info.color).fixedSize()
                }
                .font(Theme.rounded(10.5, .medium))

                HStack(alignment: .center, spacing: 6) {
                    Text(title).font(Theme.rounded(workbench ? 14 : 12.5, .semibold)).foregroundStyle(Theme.text)
                        .lineLimit(workbench && maximized == .sessions ? 2 : 1).help(title)
                    Spacer(minLength: 4)
                    if !session.model.isEmpty {
                        Text(shortModel(session.model))
                            .font(Theme.mono(9.5))
                            .foregroundStyle(Theme.tertiary)
                            .padding(.horizontal, 5).padding(.vertical, 1)
                            .background(Theme.surface, in: Capsule())
                            .help(session.model)
                    }
                    if session.tokens > 0 {
                        Text(Format.tokens(session.tokens))
                            .font(Theme.rounded(9.5, .semibold).monospacedDigit())
                            .foregroundStyle(Theme.secondary)
                            .help(L("本次会话累计 \(session.tokens.formatted()) Token", "\(session.tokens.formatted()) tokens in this session"))
                    }
                    if let resume {
                        CopyButton(value: resume, help: L("复制恢复命令：\(resume)", "Copy resume command: \(resume)"))
                    } else if !session.cwd.isEmpty {
                        CopyButton(value: session.cwd, help: L("复制工作目录", "Copy directory"))
                    }
                    if canOpenTerminal && session.state == .attention {
                        Button(L("打开终端 ↗", "Terminal ↗")) { openInTerminal(session) }
                            .buttonStyle(.plain).font(Theme.rounded(10.5, .semibold)).foregroundStyle(Theme.amber)
                            .help(L("打开工作目录，不自动执行恢复命令", "Open the directory without running a resume command"))
                    } else if canOpenTerminal {
                        SmallIconButton(systemName: "terminal", help: session.hostName.isEmpty
                                        ? L("在终端中打开目录", "Open directory in Terminal")
                                        : L("在终端中 ssh 到目录", "Open in Terminal (ssh)")) {
                            openInTerminal(session)
                        }
                    }
                }

                if !detail.isEmpty, detail != title {
                    Text(detail).font(Theme.rounded(workbench ? 12 : 11)).foregroundStyle(Theme.secondary)
                        .lineLimit(workbench && maximized == .sessions ? 3 : 2).help(detail)
                }
                if hasPlan {
                    let planItems = session.plan.items.filter { $0.status != "deleted" }
                    let canExpand = !planItems.isEmpty
                    let isExpanded = expandedPlans.contains(session.sessionKey)
                    VStack(alignment: .leading, spacing: 5) {
                        Button {
                            guard canExpand else { return }
                            withAnimation(.easeInOut(duration: 0.16)) {
                                if isExpanded { expandedPlans.remove(session.sessionKey) }
                                else { expandedPlans.insert(session.sessionKey) }
                            }
                        } label: {
                            HStack(spacing: 7) {
                                meter(Double(session.plan.done) / Double(session.plan.total), fill: AnyShapeStyle(Theme.progress))
                                Text("\(session.plan.done)/\(session.plan.total)")
                                    .font(Theme.mono(10)).foregroundStyle(Theme.secondary)
                                if canExpand {
                                    Image(systemName: isExpanded ? "chevron.up" : "chevron.down")
                                        .font(.system(size: 8.5, weight: .semibold))
                                        .foregroundStyle(Theme.tertiary)
                                }
                            }
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                        .disabled(!canExpand)
                        .help(isExpanded ? L("收起计划步骤", "Hide plan steps") : L("查看计划步骤", "Show plan steps"))
                        if canExpand && isExpanded {
                            planChecklist(planItems)
                        }
                    }
                }
            }
        }
        .fixedSize(horizontal: false, vertical: true)
        .padding(.vertical, workbench ? 10 : 9)
        .background {
            if session.state == .attention {
                RoundedRectangle(cornerRadius: 9).fill(Theme.amber.opacity(0.06))
                    .overlay(RoundedRectangle(cornerRadius: 9).strokeBorder(Theme.amber.opacity(0.22), lineWidth: 0.75))
                    .padding(.horizontal, -6).padding(.vertical, 3)
            }
        }
    }

    private func resumeCommand(for session: AgentSession) -> String? {
        let rawID = session.id.components(separatedBy: "|").last ?? session.id
        guard !rawID.isEmpty else { return nil }
        let cmd: String
        switch session.tool {
        case "claude": cmd = "claude --resume \(SSHRunner.shellQuote(rawID))"
        case "codex": cmd = "codex resume \(SSHRunner.shellQuote(rawID))"
        case "opencode": cmd = "opencode -s \(SSHRunner.shellQuote(rawID))"
        default: return nil
        }
        if !session.cwd.isEmpty {
            return "cd \(SSHRunner.shellQuote(session.cwd)) && \(cmd)"
        }
        return cmd
    }

    private func openInTerminal(_ session: AgentSession) {
        guard !engine.demo else { return }
        let dir = session.cwd.isEmpty ? nil : session.cwd
        if let hid = session.hostID, let host = engine.store.host(hid) {
            SSHRunner.openShellInTerminal(host: host, directory: dir)
        } else if !session.hostName.isEmpty,
                  let host = engine.store.settings.hosts.first(where: { $0.enabled && $0.displayName == session.hostName }) {
            SSHRunner.openShellInTerminal(host: host, directory: dir)
        } else if let dir {
            SSHRunner.openLocalDirectoryInTerminal(dir)
        }
    }

    private func shortModel(_ m: String) -> String {
        m.count > 22 ? String(m.prefix(21)) + "…" : m
    }

    private func status(_ state: AgentSession.State) -> (rank: Int, label: String, color: Color) {
        switch state {
        case .attention: return (0, L("待确认", "Needs approval"), Theme.amber)
        case .error: return (1, L("出错", "Error"), Theme.coral)
        case .working: return (2, L("工作中", "Working"), Theme.mint)
        case .done: return (3, L("已完成", "Done"), Theme.blue)
        }
    }

    // MARK: - 小部件

    private let tokenColors = [Theme.cyan, Theme.mint, Theme.violet, Theme.amber]

    private func tokenRing(_ parts: [Int64], tokens: Int64, range: UsageRange, size: CGFloat) -> some View {
        let total = parts.reduce(0, +)
        let separated = parts.filter { $0 > 0 }.count > 1
        let subLabel: String = {
            switch range {
            case .today: return L("今日 Token", "Today")
            case .week: return L("近 7 天", "7 Days")
            case .month: return L("近 30 天", "30 Days")
            }
        }()
        return ZStack {
            Circle().strokeBorder(Theme.track, lineWidth: 7)
            if total > 0 {
                ForEach(parts.indices, id: \.self) { index in
                    let fraction = Double(parts[index]) / Double(total)
                    let start = Double(parts.prefix(index).reduce(0, +)) / Double(total)
                    let gap = separated ? min(0.012, fraction / 3.5) : 0
                    if fraction > 0 {
                        Circle().inset(by: 3.5)
                            .trim(from: start + gap, to: max(start + gap + 0.002, start + fraction - gap))
                            .stroke(tokenColors[index], style: StrokeStyle(lineWidth: 7, lineCap: .round))
                            .rotationEffect(.degrees(-90))
                    }
                }
            }
            VStack(spacing: 1.5) {
                Text(Format.tokens(tokens))
                    .font(Theme.rounded(19, .bold).monospacedDigit()).foregroundStyle(Theme.text)
                    .lineLimit(1).minimumScaleFactor(0.65)
                Text(subLabel)
                    .font(Theme.rounded(9, .medium)).foregroundStyle(Theme.secondary)
            }
            .padding(.horizontal, 10)
        }
        .frame(width: size, height: size)
        .accessibilityElement(children: .combine)
        .help(L("\(subLabel)共 \(tokens) Token", "\(tokens) tokens (\(subLabel))"))
    }

    private func dayDeltaLabel(today: Int64, yesterday: Int64) -> some View {
        let diff = Double(today - yesterday)
        let pct = Int((abs(diff) / Double(max(1, yesterday)) * 100).rounded())
        let up = today >= yesterday
        let arrow = up ? "↑" : "↓"
        return Text(L("\(arrow)\(pct)% 较昨日", "\(arrow)\(pct)% vs yday"))
            .font(Theme.rounded(9, .semibold).monospacedDigit())
            .foregroundStyle(up ? Theme.mint : Theme.secondary)
            .lineLimit(1)
    }

    private func tokenLegend(_ parts: [Int64]) -> some View {
        let allLabels = [L("输入", "In"), L("输出", "Out"), L("缓存读", "Cache"), L("缓存写", "Write")]
        let indices = allLabels.indices.filter { $0 < 3 || (parts.indices.contains($0) && parts[$0] > 0) }
        return HStack(spacing: 4) {
            ForEach(indices, id: \.self) { index in
                let value = parts.indices.contains(index) ? parts[index] : 0
                VStack(alignment: .leading, spacing: 1.5) {
                    HStack(spacing: 3.5) {
                        Circle().fill(tokenColors[index]).frame(width: 5, height: 5)
                        Text(allLabels[index]).foregroundStyle(Theme.secondary).lineLimit(1)
                    }
                    .font(Theme.rounded(9, .medium))
                    Text(Format.tokens(value))
                        .font(Theme.rounded(10.5, .semibold).monospacedDigit())
                        .foregroundStyle(Theme.text.opacity(0.88))
                        .lineLimit(1)
                        .padding(.leading, 8.5)
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .help("\(allLabels[index]) · \(value.formatted()) Token")
            }
        }
    }

    private func metric(_ label: String, _ value: String, icon: String, tint: Color, valueColor: Color,
                        badge: String? = nil, badgeColor: Color = Theme.coral) -> some View {
        VStack(alignment: .leading, spacing: 3) {
            HStack(spacing: 3.5) {
                Image(systemName: icon)
                    .font(.system(size: 8.5, weight: .semibold))
                    .foregroundStyle(tint.opacity(0.85))
                Text(label).font(Theme.rounded(9.5, .medium)).foregroundStyle(Theme.secondary).lineLimit(1)
            }
            HStack(alignment: .firstTextBaseline, spacing: 4) {
                Text(value).font(Theme.rounded(13.5, .semibold).monospacedDigit()).foregroundStyle(valueColor)
                    .lineLimit(1).minimumScaleFactor(0.7)
                if let badge {
                    Spacer(minLength: 2)
                    Text(badge)
                        .font(Theme.rounded(9, .bold).monospacedDigit())
                        .foregroundStyle(badgeColor)
                        .lineLimit(1)
                        .fixedSize()
                }
            }
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 8.5)
        .padding(.vertical, 6)
        .background(Theme.surface, in: RoundedRectangle(cornerRadius: 8.5))
        .overlay(RoundedRectangle(cornerRadius: 8.5).strokeBorder(Theme.hairline, lineWidth: 0.75))
    }

    private func planChecklist(_ items: [AgentPlan.Item]) -> some View {
        VStack(alignment: .leading, spacing: 3) {
            ForEach(Array(items.prefix(10).enumerated()), id: \.offset) { _, item in
                HStack(alignment: .top, spacing: 6) {
                    let (icon, color): (String, Color) = {
                        switch item.status {
                        case "completed": return ("checkmark.circle.fill", Theme.mint)
                        case "in_progress": return ("circle.inset.filled", Theme.cyan)
                        default: return ("circle", Theme.tertiary)
                        }
                    }()
                    Image(systemName: icon)
                        .font(.system(size: 9.5, weight: .semibold))
                        .foregroundStyle(color)
                        .padding(.top, 1.5)
                    Text(item.text)
                        .font(Theme.rounded(10, item.status == "in_progress" ? .medium : .regular))
                        .foregroundStyle(item.status == "completed" ? Theme.tertiary : (item.status == "in_progress" ? Theme.text : Theme.secondary))
                        .lineLimit(2)
                }
            }
            if items.count > 10 {
                Text(L("其余 \(items.count - 10) 项已折叠", "+\(items.count - 10) more steps"))
                    .font(Theme.rounded(9.5))
                    .foregroundStyle(Theme.tertiary)
                    .padding(.leading, 15)
            }
        }
        .padding(.horizontal, 8)
        .padding(.vertical, 6)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(Theme.surface, in: RoundedRectangle(cornerRadius: 7))
        .overlay(RoundedRectangle(cornerRadius: 7).strokeBorder(Theme.hairline, lineWidth: 0.75))
    }

    private func modelRow(_ name: String, tokens: String, share: String, calls: String,
                          costText: String?, showCostCol: Bool, ratio: Double?, selected: Bool, wide: Bool) -> some View {
        let baseColor = ratio == nil ? Theme.tertiary : (selected ? Theme.cyan : Theme.text)
        return HStack(spacing: 4) {
            Text(name).lineLimit(1).truncationMode(.middle)
                .foregroundStyle(baseColor)
                .frame(maxWidth: .infinity, alignment: .leading)
            Text(tokens).lineLimit(1).monospacedDigit()
                .foregroundStyle(ratio == nil ? Theme.tertiary : (selected ? Theme.text : Theme.text))
                .frame(width: wide ? 62 : 44, alignment: .trailing)
            Group {
                if let ratio {
                    HStack(spacing: 4) {
                        meter(ratio, fill: AnyShapeStyle(Theme.progress))
                            .frame(width: wide ? 62 : 16)
                        Text(share).lineLimit(1).monospacedDigit().foregroundStyle(baseColor).frame(width: 36, alignment: .trailing)
                    }
                } else {
                    Text(share).lineLimit(1).monospacedDigit().foregroundStyle(Theme.tertiary)
                }
            }
            .frame(width: wide ? 102 : 56, height: 18, alignment: .trailing)
            Text(calls).lineLimit(1).monospacedDigit().foregroundStyle(baseColor).frame(width: wide ? 50 : 30, alignment: .trailing)
            if showCostCol {
                Text(costText ?? "")
                    .lineLimit(1)
                    .monospacedDigit()
                    .foregroundStyle(ratio == nil ? Theme.tertiary : (costText == "—" ? Theme.tertiary : Theme.amber))
                    .frame(width: wide ? 62 : 38, alignment: .trailing)
            }
        }
        .font(Theme.rounded(wide ? 11.5 : 10.5, selected ? .semibold : .medium))
    }

    private func modelPerfRow(_ name: String, col1: String, col2: String, col3: String,
                              isHeader: Bool, col2Color: Color, col3Color: Color, selected: Bool, wide: Bool) -> some View {
        let nameColor = isHeader ? Theme.tertiary : (selected ? Theme.cyan : Theme.text)
        let cacheColor = isHeader ? Theme.tertiary : (col1 == "—" ? Theme.tertiary : Theme.mint)
        return HStack(spacing: 4) {
            Text(name).lineLimit(1).truncationMode(.middle)
                .foregroundStyle(nameColor)
                .frame(maxWidth: .infinity, alignment: .leading)
            Text(col1).lineLimit(1).monospacedDigit().foregroundStyle(cacheColor).frame(width: wide ? 82 : 46, alignment: .trailing)
            Text(col2).lineLimit(1).monospacedDigit().foregroundStyle(col2Color).frame(width: wide ? 92 : 54, alignment: .trailing)
            Text(col3).lineLimit(1).monospacedDigit().foregroundStyle(col3Color).frame(width: wide ? 84 : 48, alignment: .trailing)
        }
        .font(Theme.rounded(wide ? 11.5 : 10.5, selected ? .semibold : .medium))
    }

    private func daySummary(_ rows: [[String: Any]]) -> String {
        guard !rows.isEmpty else { return "" }
        let calls = rows.reduce(0) { $0 + ($1["calls"] as? Int ?? 0) }
        let costs = rows.compactMap { $0["cost"] as? Double }
        let cost = costs.isEmpty ? "—" : (costs.count < rows.count ? "~" : "") + String(format: "$%.2f", costs.reduce(0, +))
        return L("\(calls) 次请求", "\(calls) calls") + " · " + cost
    }

    private func dayBreakdown(_ day: Int, rows: [[String: Any]]) -> some View {
        let date = Calendar.current.date(byAdding: .day, value: day - 6, to: Date()) ?? Date()
        return VStack(alignment: .leading, spacing: 10) {
            HStack {
                Text(date.formatted(.dateTime.month().day())).foregroundStyle(Theme.mint)
                Text(daySummary(rows)).foregroundStyle(Theme.secondary)
                Spacer()
                Button(L("返回汇总", "Overview")) { selectedDay = nil }.buttonStyle(.plain).foregroundStyle(Theme.cyan)
            }
            dayRanks(rows, by: "model", title: L("模型", "Models"))
            Rectangle().fill(Theme.hairline).frame(height: 1)
            dayRanks(rows, by: "app", title: L("工具", "Tools"))
        }.font(Theme.rounded(11, .medium).monospacedDigit())
    }

    private func dayRanks(_ rows: [[String: Any]], by key: String, title: String) -> some View {
        var totals: [String: Int64] = [:]
        for row in rows {
            let name = row[key] as? String ?? ""
            totals[name, default: 0] += row["tokens"] as? Int64 ?? 0
        }
        let ranked = totals.keys.sorted { totals[$0, default: 0] > totals[$1, default: 0] }
        return VStack(alignment: .leading, spacing: 8) {
            Text(title).foregroundStyle(Theme.secondary)
            ForEach(ranked, id: \.self) { name in
                HStack {
                    Text(name.isEmpty ? "—" : key == "app" ? DisplayLink.toolName(name) : name).lineLimit(1)
                    Spacer()
                    Text(Format.tokens(totals[name] ?? 0)).foregroundStyle(Theme.cyan)
                }.foregroundStyle(Theme.text)
            }
        }
    }

    private func chart(_ days: [Int64], rows: [[String: Any]], barHeight: CGFloat) -> some View {
        let peak = max(1, days.max() ?? 0)
        let avg = days.reduce(0, +) / 7
        let calendar = Calendar.current
        let now = Date()
        let todayFill = LinearGradient(colors: [Theme.mint, Theme.cyan], startPoint: .top, endPoint: .bottom)
        let pastFill = LinearGradient(colors: [Theme.cyan.opacity(0.55), Theme.cyan.opacity(0.25)], startPoint: .top, endPoint: .bottom)
        return HStack(spacing: 6) {
            ForEach(days.indices, id: \.self) { i in
                let date = calendar.date(byAdding: .day, value: i - 6, to: now) ?? now
                let dayNum = calendar.component(.day, from: date)
                let monthNum = calendar.component(.month, from: date)
                let label = i == 6 ? L("今天", "Today") : ((i == 0 || dayNum == 1) ? "\(monthNum)/\(dayNum)" : "\(dayNum)")
                let fill: AnyShapeStyle = i == 6 ? AnyShapeStyle(todayFill) : AnyShapeStyle(pastFill)
                VStack(spacing: 4) {
                    ZStack(alignment: .bottom) {
                        RoundedRectangle(cornerRadius: 4.5).fill(Theme.track)
                        if days[i] > 0 {
                            RoundedRectangle(cornerRadius: 4.5).fill(fill)
                                .frame(height: max(3.5, barHeight * Double(days[i]) / Double(peak)))
                        }
                    }
                    .frame(width: 22, height: barHeight)
                    Text(label)
                        .font(Theme.rounded(9.5, i == 6 ? .semibold : .medium).monospacedDigit())
                        .foregroundStyle(i == 6 ? Theme.mint : Theme.secondary)
                        .lineLimit(1)
                }
                .frame(maxWidth: .infinity)
                .contentShape(Rectangle())
                .opacity(selectedDay == nil || selectedDay == i || rows.isEmpty ? 1 : 0.5)
                .onTapGesture { if !rows.isEmpty { selectedDay = selectedDay == i ? nil : i } }
                .accessibilityElement(children: .ignore)
                .accessibilityLabel("\(date.formatted(date: .abbreviated, time: .omitted)) · \(Format.tokens(days[i])) Token")
                .help("\(date.formatted(date: .abbreviated, time: .omitted)) · \(Format.tokens(days[i])) Token " + daySummary(rows.filter { $0["day"] as? Int == i }))
            }
        }
        .overlay(alignment: .bottom) {
            if avg > 0 {
                let yRatio = Double(avg) / Double(peak)
                let avgOffset = barHeight * yRatio + 16
                GeometryReader { geo in
                    Path { p in
                        p.move(to: .zero)
                        p.addLine(to: CGPoint(x: geo.size.width, y: 0))
                    }
                    .stroke(Theme.secondary.opacity(0.32), style: StrokeStyle(lineWidth: 1, dash: [3, 3]))
                }
                .frame(height: 1)
                .padding(.bottom, avgOffset)
                .allowsHitTesting(false)
            }
        }
    }

    private func chart24h(_ hours: [Int64], barHeight: CGFloat) -> some View {
        let peak = max(1, hours.max() ?? 0)
        let currentHour = Calendar.current.component(.hour, from: Date())
        let nowFill = LinearGradient(colors: [Theme.mint, Theme.cyan], startPoint: .top, endPoint: .bottom)
        let pastFill = LinearGradient(colors: [Theme.cyan.opacity(0.55), Theme.cyan.opacity(0.25)], startPoint: .top, endPoint: .bottom)
        return VStack(spacing: 4) {
            HStack(spacing: 2) {
                ForEach(0..<min(24, hours.count), id: \.self) { h in
                    let fill: AnyShapeStyle = h == currentHour ? AnyShapeStyle(nowFill) : AnyShapeStyle(pastFill)
                    ZStack(alignment: .bottom) {
                        RoundedRectangle(cornerRadius: 2).fill(h <= currentHour ? Theme.track : Theme.surface)
                        if hours[h] > 0 {
                            RoundedRectangle(cornerRadius: 2).fill(fill)
                                .frame(height: max(3, barHeight * Double(hours[h]) / Double(peak)))
                        }
                    }
                    .frame(maxWidth: .infinity)
                    .frame(height: barHeight)
                    .help(String(format: "%02d:00–%02d:59 · %@ Token", h, h, Format.tokens(hours[h])))
                }
            }
            HStack {
                Text("0:00")
                Spacer()
                Text("6:00")
                Spacer()
                Text("12:00")
                Spacer()
                Text("18:00")
                Spacer()
                Text("23:00")
            }
            .font(Theme.rounded(9, .medium).monospacedDigit())
            .foregroundStyle(Theme.tertiary)
        }
    }

    private func meter(_ fraction: Double, fill: AnyShapeStyle) -> some View {
        GeometryReader { geometry in
            Capsule().fill(Theme.track)
                .overlay(alignment: .leading) {
                    Capsule().fill(fill).frame(width: geometry.size.width * min(1, max(0, fraction)))
                }
        }
        .frame(height: 4.5)
        .accessibilityHidden(true)
    }
}

private extension Theme {
    static let clearFallback = Color.clear
}
