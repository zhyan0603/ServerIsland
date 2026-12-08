import AppKit
import SwiftUI

/// AgentIsland 的主面板：展示本机（CC Switch / 直读日志）与远端服务器的 Token 用量与会话状态。
struct AgentIslandPage: View {
    enum Tab { case usage, sessions }

    @ObservedObject var engine: MonitorEngine
    @State private var localSnapshot: [String: Any]?
    @State private var loading = true
    @State private var tab: Tab
    @State private var selectedSource: UsageSource = .all
    @State private var modelPrices: [String: AIUsage.ModelPrice] = [:]
    @State private var expandedPlans: Set<String> = []
    @State private var showAllModels = false
    @State private var breakdown: Breakdown = .byTool
    @State private var sessionStatus: SessionFilter = .all
    @State private var sessionSource: UsageSource = .all

    init(engine: MonitorEngine, initialTab: Tab = .usage) {
        self.engine = engine
        _tab = State(initialValue: initialTab)
    }

    private enum UsageSource: Hashable {
        case all
        case local
        case host(UUID)
    }

    private enum Breakdown { case byTool, bySource }
    private enum SessionFilter: CaseIterable {
        case all, attention, working
        var label: String {
            switch self {
            case .all: return L("全部", "All")
            case .attention: return L("待确认", "Needs You")
            case .working: return L("工作中", "Working")
            }
        }
    }

    static func sessions(for engine: MonitorEngine) -> [AgentSession] {
        engine.allAgentSessions
    }

    var body: some View {
        let sessions = Self.sessions(for: engine)
        let waitingSessions = sessions.filter { $0.state == .attention }
        let workingSessions = sessions.filter { $0.state == .working }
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

        VStack(alignment: .leading, spacing: 0) {
            header(data: data, remotes: remotes, activeSource: activeSource,
                   activeSessionSource: activeSessionSource, sessions: sessions,
                   waitingCount: waitingSessions.count, workingCount: workingSessions.count)
                .frame(height: 40)
            Rectangle().fill(Theme.hairline).frame(height: 1)

            if tab == .sessions {
                sessionsBody(sessions, remotes: remotes, activeSessionSource: activeSessionSource)
            } else {
                if let data {
                    usageBody(data, local: localData, remotes: remotes, activeSource: activeSource)
                } else {
                    emptyUsageView(hasRemotes: !remotes.isEmpty)
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .background(Theme.card, in: RoundedRectangle(cornerRadius: 16))
        .task {
            guard !engine.demo, !IslandPreview.active else { return }
            while !Task.isCancelled {
                let (result, prices) = await Task.detached(priority: .utility) {
                    (AIUsage.snapshot(dashboard: true), AIUsage.modelPrices())
                }.value
                guard !Task.isCancelled else { return }
                localSnapshot = result
                modelPrices = prices
                loading = false
                try? await Task.sleep(for: .seconds(180))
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
            return AIUsage.remoteSnapshot(from: host.data.buckets, prices: prices)
        case .all:
            let remoteSnapshots = remotes.map { AIUsage.remoteSnapshot(from: $0.data.buckets, prices: prices) }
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

    private func header(data: [String: Any]?,
                        remotes: [(id: UUID, name: String, data: RemoteAgentData)],
                        activeSource: UsageSource,
                        activeSessionSource: UsageSource,
                        sessions: [AgentSession],
                        waitingCount: Int, workingCount: Int) -> some View {
        HStack(spacing: 8) {
            tabSwitcher(sessionCount: sessions.count, waiting: waitingCount)

            Spacer(minLength: 4)

            if tab == .usage {
                if !remotes.isEmpty {
                    sourceSwitcher(remotes: remotes, active: activeSource) { next in
                        selectedSource = next
                    }
                }
            } else {
                HStack(spacing: 4) {
                    ForEach(SessionFilter.allCases, id: \.self) { f in
                        let badge = f == .attention ? waitingCount : (f == .working ? workingCount : 0)
                        let tint: Color = f == .attention ? Theme.amber : (f == .working ? Theme.mint : Theme.cyan)
                        sessionFilterPill(title: f.label, badge: badge, tint: tint, selected: sessionStatus == f) {
                            sessionStatus = f
                        }
                    }
                }
                if !remotes.isEmpty {
                    sessionSourceMenu(remotes: remotes, active: activeSessionSource)
                }
            }
        }
        .padding(.horizontal, 14)
    }

    private func tabSwitcher(sessionCount: Int, waiting: Int) -> some View {
        HStack(spacing: 2) {
            tabPill(title: L("用量", "Usage"), icon: "chart.bar.fill", iconColor: Theme.cyan,
                    badge: nil, badgeColor: Theme.clearFallback, selected: tab == .usage) {
                tab = .usage
            }
            tabPill(title: L("会话 \(sessionCount)", "Sessions · \(sessionCount)"),
                    icon: waiting > 0 ? "exclamationmark.bubble.fill" : "terminal",
                    iconColor: waiting > 0 ? Theme.amber : Theme.violet,
                    badge: waiting > 0 ? "\(waiting)" : nil, badgeColor: Theme.amber,
                    selected: tab == .sessions) {
                tab = .sessions
            }
        }
        .padding(2.5)
        .background(Color.white.opacity(0.05), in: Capsule())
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
                if let badge {
                    Text(badge)
                        .font(Theme.rounded(9.5, .bold).monospacedDigit())
                        .foregroundStyle(.black)
                        .padding(.horizontal, 4.5).padding(.vertical, 0.5)
                        .background(badgeColor, in: Capsule())
                }
            }
            .padding(.horizontal, 8.5).padding(.vertical, 3.5)
            .background(selected ? Color.white.opacity(0.11) : Color.clear, in: Capsule())
            .contentShape(Capsule())
        }
        .buttonStyle(.plain)
    }

    private func sourceSwitcher(remotes: [(id: UUID, name: String, data: RemoteAgentData)],
                                active: UsageSource,
                                onSelect: @escaping (UsageSource) -> Void) -> some View {
        HStack(spacing: 4) {
            sourcePill(title: L("全部", "All"), icon: nil, selected: active == .all) { onSelect(.all) }
            sourcePill(title: L("本机", "Local"), icon: "laptopcomputer", selected: active == .local) { onSelect(.local) }
            ForEach(remotes.prefix(2), id: \.id) { host in
                sourcePill(title: host.name, icon: "server.rack", selected: active == .host(host.id)) {
                    onSelect(.host(host.id))
                }
            }
            if remotes.count > 2 {
                let extraSelected = { () -> String? in
                    if case .host(let id) = active, let match = remotes.dropFirst(2).first(where: { $0.id == id }) {
                        return match.name
                    }
                    return nil
                }()
                let labelView = HStack(spacing: 3.5) {
                    Image(systemName: "server.rack").font(.system(size: 8.5, weight: .semibold))
                    Text(extraSelected ?? L("+\(remotes.count - 2) 台", "+\(remotes.count - 2)")).lineLimit(1)
                    Image(systemName: "chevron.down").font(.system(size: 7.5, weight: .bold))
                }
                .font(Theme.rounded(10.5, extraSelected != nil ? .semibold : .medium))
                .foregroundStyle(extraSelected != nil ? Theme.text : Theme.secondary)
                .padding(.horizontal, 8).padding(.vertical, 3.5)
                .background(extraSelected != nil ? Theme.cyan.opacity(0.20) : Color.white.opacity(0.045), in: Capsule())
                .overlay(Capsule().strokeBorder(extraSelected != nil ? Theme.cyan.opacity(0.48) : Color.white.opacity(0.06), lineWidth: 0.75))

                if IslandPreview.active {
                    labelView
                } else {
                    Menu {
                        ForEach(remotes.dropFirst(2), id: \.id) { host in
                            Button { onSelect(.host(host.id)) } label: {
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
        }
    }

    private func sessionSourceMenu(remotes: [(id: UUID, name: String, data: RemoteAgentData)],
                                   active: UsageSource) -> some View {
        let title: String = {
            switch active {
            case .all: return L("全部来源", "All Sources")
            case .local: return L("本机", "Local")
            case .host(let id): return remotes.first { $0.id == id }?.name ?? L("全部来源", "All Sources")
            }
        }()
        let labelView = HStack(spacing: 3.5) {
            Image(systemName: active == .local ? "laptopcomputer" : "server.rack").font(.system(size: 8.5, weight: .semibold))
            Text(title).lineLimit(1).frame(maxWidth: 90)
            Image(systemName: "chevron.down").font(.system(size: 7.5, weight: .bold))
        }
        .font(Theme.rounded(10.5, active != .all ? .semibold : .medium))
        .foregroundStyle(active != .all ? Theme.cyan : Theme.secondary)
        .padding(.horizontal, 8).padding(.vertical, 3.5)
        .background(active != .all ? Theme.cyan.opacity(0.18) : Color.white.opacity(0.045), in: Capsule())
        .overlay(Capsule().strokeBorder(active != .all ? Theme.cyan.opacity(0.45) : Color.white.opacity(0.06), lineWidth: 0.75))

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
            .font(Theme.rounded(10.5, selected ? .semibold : .medium))
            .foregroundStyle(selected ? Theme.text : Theme.secondary)
            .padding(.horizontal, 8).padding(.vertical, 3.5)
            .background(selected ? tint.opacity(0.20) : Color.white.opacity(0.045), in: Capsule())
            .overlay(Capsule().strokeBorder(selected ? tint.opacity(0.48) : Color.white.opacity(0.06), lineWidth: 0.75))
        }
        .buttonStyle(.plain)
    }

    private func sourcePill(title: String, icon: String?, selected: Bool, action: @escaping () -> Void) -> some View {
        Button {
            withAnimation(.easeInOut(duration: 0.14)) { action() }
        } label: {
            HStack(spacing: 3.5) {
                if let icon {
                    Image(systemName: icon).font(.system(size: 8.5, weight: .semibold))
                }
                Text(title).lineLimit(1)
            }
            .font(Theme.rounded(10.5, selected ? .semibold : .medium))
            .foregroundStyle(selected ? Theme.text : Theme.secondary)
            .padding(.horizontal, 8).padding(.vertical, 3.5)
            .background(selected ? Theme.cyan.opacity(0.20) : Color.white.opacity(0.045), in: Capsule())
            .overlay(Capsule().strokeBorder(selected ? Theme.cyan.opacity(0.48) : Color.white.opacity(0.06), lineWidth: 0.75))
        }
        .buttonStyle(.plain)
    }

    // MARK: - 用量视图（双列铺满，支持溢出滚动）

    private func usageBody(_ data: [String: Any],
                           local: [String: Any]?,
                           remotes: [(id: UUID, name: String, data: RemoteAgentData)],
                           activeSource: UsageSource) -> some View {
        let view = resolvedUsage(from: data)
        let padV: CGFloat = 12
        let hasCostData = view.hasCost || view.cost > 0
        let avgCall = view.calls > 0 ? Format.tokens(view.tokens / Int64(view.calls)) : "—"

        return MaybeScroll(showsIndicators: false) {
            HStack(alignment: .top, spacing: 0) {
                // 左列：Token 圆环（+ 昨日对比）+ 4 项指标卡 + 构成图例 + 近 7 天柱状图（+ 均值虚线）
                VStack(alignment: .leading, spacing: 10) {
                    HStack(alignment: .center, spacing: 10) {
                        VStack(spacing: 4) {
                            tokenRing(view.mix, tokens: view.tokens, size: 88)
                            if view.days.count == 7, view.days[5] > 0 {
                                dayDeltaLabel(today: view.days[6], yesterday: view.days[5])
                            }
                        }
                        VStack(spacing: 6) {
                            HStack(spacing: 6) {
                                metric(L("请求", "Requests"), "\(view.calls)", icon: "arrow.up.arrow.down", tint: Theme.blue, valueColor: Theme.text)
                                if hasCostData {
                                    let costText = (view.partialCost ? "~" : "") + String(format: "$%.2f", view.cost)
                                    metric(L("预估费用", "Est. Cost"), costText,
                                           icon: "dollarsign.circle", tint: Theme.amber, valueColor: Theme.text)
                                        .help(view.partialCost
                                              ? L("部分模型缺少单价（表内记为 —），仅统计已匹配价格的调用",
                                                  "Some models lack pricing (shown as —); total covers matched models only")
                                              : L("今日预估花费", "Estimated cost today"))
                                } else {
                                    metric(L("近 7 天", "7d Total"), Format.tokens(view.weekTokens),
                                           icon: "calendar", tint: Theme.amber, valueColor: Theme.text)
                                }
                            }
                            HStack(spacing: 6) {
                                metric(L("缓存命中", "Cache Hit"), view.cacheText, icon: "bolt.fill", tint: Theme.mint, valueColor: Theme.mint)
                                    .help(L("缓存读取 Token 占全部输入 Token 的比例", "Cache-read tokens as a share of input tokens"))
                                if view.speed > 0 {
                                    metric(L("输出速度", "Speed"), "\(view.speed) tok/s",
                                           icon: "gauge.with.needle", tint: Theme.cyan, valueColor: Theme.cyan)
                                        .help(L("有计时的流式请求中，输出 Token 除以首字后的总生成时间",
                                                "Output tokens divided by generation time after the first token, for timed streaming requests"))
                                } else {
                                    metric(L("单次均值", "Avg / Call"), avgCall,
                                           icon: "divide.circle", tint: Theme.cyan,
                                           valueColor: view.calls > 0 ? Theme.cyan : Theme.tertiary)
                                        .help(L("今日每次调用平均消耗 Token", "Average tokens per call today"))
                                }
                            }
                        }
                    }
                    tokenLegend(view.mix)
                    Rectangle().fill(Theme.hairline).frame(height: 1)
                    if view.days.count == 7 {
                        let dailyAvg = view.weekTokens / 7
                        HStack(alignment: .firstTextBaseline, spacing: 6) {
                            Text(L("近 7 天趋势", "7-Day Trend"))
                                .font(Theme.rounded(11.5, .semibold)).foregroundStyle(Theme.text)
                            if dailyAvg > 0 {
                                Text(L("日均 \(Format.tokens(dailyAvg))", "avg \(Format.tokens(dailyAvg))"))
                                    .font(Theme.rounded(10, .medium).monospacedDigit())
                                    .foregroundStyle(Theme.tertiary)
                            }
                            Spacer()
                            Text(Format.tokens(view.weekTokens))
                                .font(Theme.rounded(11.5, .semibold).monospacedDigit()).foregroundStyle(Theme.cyan)
                        }
                        chart(view.days, barHeight: 52)
                    }
                }
                .padding(.horizontal, 12)
                .padding(.vertical, padV)
                .frame(width: 284, alignment: .topLeading)

                Rectangle().fill(Theme.hairline).frame(width: 1)

                // 右列：今日按模型 + 今日按工具 / 按来源
                VStack(alignment: .leading, spacing: 10) {
                    modelSection(view.models, total: view.tokens)
                    if !view.tools.isEmpty || (!remotes.isEmpty && activeSource == .all) {
                        Rectangle().fill(Theme.hairline).frame(height: 1)
                        let sources = sourceTotals(local: local, remotes: remotes)
                        let showSources = breakdown == .bySource && !remotes.isEmpty && activeSource == .all
                        if showSources {
                            sourcesSection(sources, total: view.tokens, hasSwitch: true)
                        } else {
                            toolsSection(view.tools, total: view.tokens, canSwitchSource: !remotes.isEmpty && activeSource == .all)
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

    private struct ResolvedUsage {
        var tokens: Int64
        var calls: Int
        var cost: Double
        var hasCost: Bool
        var partialCost: Bool
        var cacheText: String
        var speed: Int
        var mix: [Int64]
        var models: [[String: Any]]
        var days: [Int64]
        var weekTokens: Int64
        var weekCost: Double
        var tools: [(String, Int64)]
    }

    private func activeTools(from data: [String: Any]?) -> [(String, Int64)] {
        (data?["tools"] as? [[String: Any]] ?? []).compactMap { row -> (String, Int64)? in
            guard let app = row["app"] as? String, let stats = row["today"] as? [String: Any],
                  let count = stats["tokens"] as? Int64, count > 0 else { return nil }
            return (app, count)
        }.sorted { $0.1 == $1.1 ? $0.0 < $1.0 : $0.1 > $1.1 }
    }

    private func sourceTotals(local: [String: Any]?,
                              remotes: [(id: UUID, name: String, data: RemoteAgentData)]) -> [(source: UsageSource, label: String, tokens: Int64, color: Color)] {
        var out: [(UsageSource, String, Int64, Color)] = []
        let localTok = (local?["today"] as? [String: Any])?["tokens"] as? Int64 ?? 0
        if local != nil {
            out.append((.local, L("本机", "Local"), localTok, Theme.blue))
        }
        let palette = [Theme.cyan, Theme.mint, Theme.violet, Theme.amber]
        for (idx, host) in remotes.enumerated() {
            let snap = AIUsage.remoteSnapshot(from: host.data.buckets)
            let tok = (snap["today"] as? [String: Any])?["tokens"] as? Int64 ?? 0
            out.append((.host(host.id), host.name, tok, palette[idx % palette.count]))
        }
        return out.sorted { $0.2 == $1.2 ? $0.1 < $1.1 : $0.2 > $1.2 }
    }

    private func resolvedUsage(from data: [String: Any]) -> ResolvedUsage {
        let toolsList = activeTools(from: data)
        let today = data["today"] as? [String: Any] ?? [:]
        let week = data["week"] as? [String: Any] ?? [:]
        let details = data["dashboard"] as? [String: Any] ?? [:]
        let parts = details["mix"] as? [Int64] ?? []
        let cache = parts.count == 4 && (parts[0] > 0 || parts[2] > 0 || parts[3] > 0)
            ? String(format: "%.1f%%", Double(today["cache"] as? Int ?? 0) / 10) : "—"
        let costVal = today["cost"] as? Double ?? 0
        let hasCost = (data["hasCost"] as? Bool ?? false) || costVal > 0
        return ResolvedUsage(
            tokens: today["tokens"] as? Int64 ?? 0,
            calls: today["calls"] as? Int ?? 0,
            cost: costVal,
            hasCost: hasCost,
            partialCost: data["partialCost"] as? Bool ?? false,
            cacheText: cache,
            speed: details["tps"] as? Int ?? 0,
            mix: parts,
            models: details["models"] as? [[String: Any]] ?? [],
            days: data["days"] as? [Int64] ?? [],
            weekTokens: week["tokens"] as? Int64 ?? 0,
            weekCost: week["cost"] as? Double ?? 0,
            tools: toolsList
        )
    }

    @ViewBuilder
    private func modelSection(_ models: [[String: Any]], total: Int64) -> some View {
        let limit = 3
        let visible = showAllModels ? Array(models.prefix(7)) : Array(models.prefix(limit))
        let hiddenCount = max(0, models.count - limit)
        let hasAnyCost = visible.contains { ($0["cost"] as? Double) != nil }
        VStack(alignment: .leading, spacing: 5) {
            HStack {
                Text(L("今日按模型", "By Model Today"))
                    .font(Theme.rounded(11.5, .semibold)).foregroundStyle(Theme.text)
                Spacer()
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
                }
            }
            if models.isEmpty {
                Text(L("今日暂无模型记录", "No model calls today"))
                    .font(Theme.rounded(11)).foregroundStyle(Theme.secondary)
                    .padding(.vertical, 6)
            } else {
                modelRow(L("模型", "Model"), tokens: "Token", share: L("占比", "Share"),
                         calls: L("请求", "Calls"), costText: hasAnyCost ? L("费用", "Cost") : nil,
                         showCostCol: hasAnyCost, ratio: nil)
                    .foregroundStyle(Theme.tertiary)
                ForEach(visible.indices, id: \.self) { index in
                    let entry = visible[index]
                    let name = entry["model"] as? String ?? ""
                    let count = entry["tokens"] as? Int64 ?? 0
                    let c = entry["cost"] as? Double
                    let ratio = Double(count) / Double(max(1, total))
                    let costLabel: String? = {
                        guard hasAnyCost else { return nil }
                        guard let c else { return "—" }
                        if c >= 0.01 { return String(format: "$%.2f", c) }
                        if c > 0 { return "<$0.01" }
                        return "$0.00"
                    }()
                    modelRow(name.isEmpty ? L("未知模型", "Unknown Model") : name,
                             tokens: Format.tokens(count),
                             share: ratio > 0 && ratio < 0.01 ? "<1%" : Format.percent(ratio),
                             calls: "\(entry["calls"] as? Int ?? 0)",
                             costText: costLabel,
                             showCostCol: hasAnyCost,
                             ratio: ratio)
                        .foregroundStyle(Theme.text)
                }
            }
        }
    }

    private func toolColor(_ app: String) -> Color {
        switch app {
        case "antigravity": return Theme.mint
        case "claude", "claude-desktop": return Theme.violet
        case "opencode": return Theme.amber
        default: return Theme.cyan
        }
    }

    private func toolsSection(_ tools: [(String, Int64)], total: Int64, canSwitchSource: Bool) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack {
                Text(L("今日按工具", "By Tool Today"))
                    .font(Theme.rounded(11.5, .semibold)).foregroundStyle(Theme.text)
                Spacer()
                if canSwitchSource {
                    breakdownSwitch
                }
            }
            ForEach(tools.prefix(6), id: \.0) { app, count in
                let color = toolColor(app)
                let ratio = Double(count) / Double(max(1, total))
                HStack(spacing: 7) {
                    Circle().fill(color).frame(width: 5.5, height: 5.5)
                    Text(DisplayLink.toolName(app)).lineLimit(1).frame(width: 96, alignment: .leading)
                        .foregroundStyle(Theme.text)
                    meter(ratio, fill: AnyShapeStyle(color.opacity(0.85)))
                    Text(Format.tokens(count)).monospacedDigit()
                        .foregroundStyle(Theme.secondary)
                        .frame(minWidth: 44, alignment: .trailing)
                }
                .font(Theme.rounded(10.5, .medium))
                .padding(.vertical, 1)
            }
        }
    }

    private func sourcesSection(_ sources: [(source: UsageSource, label: String, tokens: Int64, color: Color)],
                                total: Int64, hasSwitch: Bool) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack {
                Text(L("今日按来源", "By Source Today"))
                    .font(Theme.rounded(11.5, .semibold)).foregroundStyle(Theme.text)
                Spacer()
                if hasSwitch {
                    breakdownSwitch
                }
            }
            ForEach(sources.prefix(4), id: \.label) { item in
                Button {
                    withAnimation(.easeInOut(duration: 0.14)) {
                        selectedSource = item.source
                    }
                } label: {
                    HStack(spacing: 7) {
                        Circle().fill(item.color).frame(width: 5.5, height: 5.5)
                        Text(item.label).lineLimit(1).frame(width: 96, alignment: .leading)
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
                .help(L("点击只看 \(item.label)", "Filter to \(item.label)"))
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
            Text("·").font(Theme.rounded(9.5)).foregroundStyle(Theme.tertiary)
            Button { breakdown = .bySource } label: {
                Text(L("来源", "Source"))
                    .font(Theme.rounded(9.5, breakdown == .bySource ? .semibold : .medium))
                    .foregroundStyle(breakdown == .bySource ? Theme.cyan : Theme.tertiary)
            }.buttonStyle(.plain)
        }
    }

    // MARK: - 会话视图

    private func sessionsBody(_ sessions: [AgentSession],
                              remotes: [(id: UUID, name: String, data: RemoteAgentData)],
                              activeSessionSource: UsageSource) -> some View {
        let filtered = sessions.filter { s in
            switch sessionStatus {
            case .all: break
            case .attention: if s.state != .attention { return false }
            case .working: if s.state != .working { return false }
            }
            switch activeSessionSource {
            case .all: return true
            case .local: return s.hostName.isEmpty
            case .host(let id):
                if let hid = s.hostID { return hid == id }
                let hostName = remotes.first { $0.id == id }?.name
                return hostName != nil && s.hostName == hostName
            }
        }
        return MaybeScroll(showsIndicators: true) {
            VStack(alignment: .leading, spacing: 0) {
                if filtered.isEmpty {
                    VStack(spacing: 8) {
                        PetView(mood: .idle, role: .agent, size: 31)
                        Text(sessions.isEmpty ? L("暂无会话", "No sessions yet") : L("没有匹配的会话", "No matching sessions"))
                            .foregroundStyle(Theme.secondary)
                        if !sessions.isEmpty && (sessionStatus != .all || activeSessionSource != .all) {
                            Button {
                                sessionStatus = .all
                                sessionSource = .all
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
                    .padding(.vertical, 48)
                } else {
                    ForEach(filtered, id: \.sessionKey) { session in
                        sessionRow(session)
                        if session.sessionKey != filtered.last?.sessionKey {
                            Rectangle().fill(Theme.hairline).frame(height: 1)
                        }
                    }
                }
            }
            .padding(.horizontal, 14)
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
        .clipped()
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
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 6) {
                    if !session.hostName.isEmpty {
                        HStack(spacing: 3) {
                            Image(systemName: "server.rack").font(.system(size: 8.5, weight: .semibold))
                            Text(session.hostName)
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
                        .background(Color.white.opacity(0.06), in: Capsule())
                        .help(session.cwd)
                    }
                    Spacer(minLength: 4)
                    Text(Format.relative(session.changedAt)).foregroundStyle(Theme.tertiary).fixedSize()
                    Text("·").foregroundStyle(Theme.tertiary)
                    Text(info.label).foregroundStyle(info.color).fixedSize()
                }
                .font(Theme.rounded(10.5, .medium))

                HStack(alignment: .center, spacing: 6) {
                    Text(title).font(Theme.rounded(12.5, .semibold)).foregroundStyle(Theme.text)
                        .lineLimit(1).help(title)
                    Spacer(minLength: 4)
                    if !session.model.isEmpty {
                        Text(shortModel(session.model))
                            .font(Theme.mono(9.5))
                            .foregroundStyle(Theme.tertiary)
                            .padding(.horizontal, 5).padding(.vertical, 1)
                            .background(Color.white.opacity(0.05), in: Capsule())
                            .help(session.model)
                    }
                    if session.tokens > 0 {
                        Text(Format.tokens(session.tokens))
                            .font(Theme.rounded(9.5, .semibold).monospacedDigit())
                            .foregroundStyle(Theme.secondary)
                            .help(L("本次会话累计 Token", "Total tokens in this session"))
                    }
                    if let resume {
                        CopyButton(value: resume, help: L("复制恢复命令：\(resume)", "Copy resume command: \(resume)"))
                    } else if !session.cwd.isEmpty {
                        CopyButton(value: session.cwd, help: L("复制工作目录", "Copy directory"))
                    }
                    if canOpenTerminal {
                        SmallIconButton(systemName: "terminal", help: session.hostName.isEmpty
                                        ? L("在终端中打开目录", "Open directory in Terminal")
                                        : L("在终端中 ssh 到目录", "Open in Terminal (ssh)")) {
                            openInTerminal(session)
                        }
                    }
                }

                if !detail.isEmpty, detail != title {
                    Text(detail).font(Theme.rounded(11)).foregroundStyle(Theme.secondary)
                        .lineLimit(2).help(detail)
                }
                if hasPlan {
                    let planItems = session.plan.items.filter { $0.status != "deleted" }
                    let canExpand = !planItems.isEmpty
                    let isExpanded = expandedPlans.contains(session.id)
                    VStack(alignment: .leading, spacing: 5) {
                        Button {
                            guard canExpand else { return }
                            withAnimation(.easeInOut(duration: 0.16)) {
                                if isExpanded { expandedPlans.remove(session.id) }
                                else { expandedPlans.insert(session.id) }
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
                        if canExpand && isExpanded {
                            planChecklist(planItems)
                        }
                    }
                }
            }
        }
        .fixedSize(horizontal: false, vertical: true)
        .padding(.vertical, 9)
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

    private func tokenRing(_ parts: [Int64], tokens: Int64, size: CGFloat) -> some View {
        let total = parts.reduce(0, +)
        let separated = parts.filter { $0 > 0 }.count > 1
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
                Text(L("今日 Token", "Today"))
                    .font(Theme.rounded(9, .medium)).foregroundStyle(Theme.secondary)
            }
            .padding(.horizontal, 10)
        }
        .frame(width: size, height: size)
        .accessibilityElement(children: .combine)
        .help(L("今日共 \(tokens) Token", "\(tokens) tokens today"))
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
                .help("\(allLabels[index]) · \(Format.tokens(value)) Token")
            }
        }
    }

    private func metric(_ label: String, _ value: String, icon: String, tint: Color, valueColor: Color) -> some View {
        VStack(alignment: .leading, spacing: 3) {
            HStack(spacing: 3.5) {
                Image(systemName: icon)
                    .font(.system(size: 8.5, weight: .semibold))
                    .foregroundStyle(tint.opacity(0.85))
                Text(label).font(Theme.rounded(9.5, .medium)).foregroundStyle(Theme.secondary).lineLimit(1)
            }
            Text(value).font(Theme.rounded(13.5, .semibold).monospacedDigit()).foregroundStyle(valueColor)
                .lineLimit(1).minimumScaleFactor(0.7)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 8.5)
        .padding(.vertical, 6)
        .background(Color.white.opacity(0.042), in: RoundedRectangle(cornerRadius: 8.5))
        .overlay(RoundedRectangle(cornerRadius: 8.5).strokeBorder(Color.white.opacity(0.055), lineWidth: 0.75))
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
        .background(Color.white.opacity(0.035), in: RoundedRectangle(cornerRadius: 7))
        .overlay(RoundedRectangle(cornerRadius: 7).strokeBorder(Color.white.opacity(0.05), lineWidth: 0.75))
    }

    private func modelRow(_ name: String, tokens: String, share: String, calls: String,
                          costText: String?, showCostCol: Bool, ratio: Double?) -> some View {
        HStack(spacing: 4) {
            Text(name).lineLimit(1).truncationMode(.middle).help(name)
                .frame(maxWidth: .infinity, alignment: .leading)
            Text(tokens).lineLimit(1).monospacedDigit().frame(width: 46, alignment: .trailing)
            Group {
                if let ratio {
                    HStack(spacing: 4) {
                        meter(ratio, fill: AnyShapeStyle(Theme.progress))
                            .frame(width: 16)
                        Text(share).lineLimit(1).monospacedDigit().frame(width: 38, alignment: .trailing)
                    }
                } else {
                    Text(share).lineLimit(1).monospacedDigit()
                }
            }
            .frame(width: 58, height: 18, alignment: .trailing)
            Text(calls).lineLimit(1).monospacedDigit().frame(width: 32, alignment: .trailing)
            if showCostCol {
                Text(costText ?? "")
                    .lineLimit(1)
                    .monospacedDigit()
                    .foregroundStyle(ratio == nil ? Theme.tertiary : (costText == "—" ? Theme.tertiary : Theme.amber))
                    .frame(width: 40, alignment: .trailing)
            }
        }
        .font(Theme.rounded(10.5, .medium))
    }

    private func chart(_ days: [Int64], barHeight: CGFloat) -> some View {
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
                .accessibilityElement(children: .ignore)
                .accessibilityLabel("\(date.formatted(date: .abbreviated, time: .omitted)) · \(Format.tokens(days[i])) Token")
                .help("\(date.formatted(date: .abbreviated, time: .omitted)) · \(Format.tokens(days[i])) Token")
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
