import AppKit
import SwiftUI

/// AgentIsland 的主面板：默认全宽展示 Token 用量（支持按客户端筛选、模型折叠），会话列表点击切换或有待确认时高亮提示。
struct AgentIslandPage: View {
    @ObservedObject var engine: MonitorEngine
    @State private var snapshot: [String: Any]?
    @State private var loading = true
    @State private var tab: Tab = .usage
    @State private var selectedTool: String?
    @State private var showAllModels = false

    private enum Tab { case usage, sessions }

    static func sessions(for engine: MonitorEngine) -> [AgentSession] {
        IslandPreview.active || engine.demo ? DemoData.agentSessions : engine.displayLink?.agents.list ?? []
    }

    var body: some View {
        let sessions = Self.sessions(for: engine).sorted {
            let a = status($0.state).rank, b = status($1.state).rank
            return a == b ? $0.changedAt > $1.changedAt : a < b
        }
        let waitingSessions = sessions.filter { $0.state == .attention }
        let data = engine.demo || IslandPreview.active ? DemoData.agentUsage : snapshot

        VStack(alignment: .leading, spacing: 0) {
            header(data: data, sessionCount: sessions.count, waiting: waitingSessions.count)
                .frame(height: 38)
            Rectangle().fill(Theme.hairline).frame(height: 1)

            if tab == .sessions {
                sessionsBody(sessions)
            } else {
                if let firstWaiting = waitingSessions.first {
                    attentionBanner(firstWaiting, total: waitingSessions.count)
                    Rectangle().fill(Theme.hairline).frame(height: 1)
                }
                if let data {
                    usageBody(data, hasAttentionBanner: !waitingSessions.isEmpty)
                } else {
                    Text(loading ? L("正在读取用量…", "Loading usage…") :
                          L("暂无 CC Switch 用量数据", "No CC Switch usage data"))
                        .font(Theme.rounded(12, .medium))
                        .foregroundStyle(Theme.secondary)
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                }
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .background(Theme.card, in: RoundedRectangle(cornerRadius: 16))
        .task {
            guard !engine.demo, !IslandPreview.active else { return }
            while !Task.isCancelled {
                let result = await Task.detached(priority: .utility) { AIUsage.snapshot(dashboard: true) }.value
                guard !Task.isCancelled else { return }
                snapshot = result
                loading = false
                try? await Task.sleep(for: .seconds(180))
            }
        }
    }

    // MARK: - 顶部栏

    private func header(data: [String: Any]?, sessionCount: Int, waiting: Int) -> some View {
        let tools = activeTools(from: data)
        return HStack(spacing: 8) {
            if tab == .sessions {
                Image(systemName: "terminal").font(.system(size: 11, weight: .semibold)).foregroundStyle(Theme.violet)
                Text(L("会话", "Sessions")).font(Theme.rounded(13, .semibold)).foregroundStyle(Theme.text)
                if waiting > 0 {
                    Text(L("待处理 \(waiting)", "Needs You · \(waiting)"))
                        .font(Theme.rounded(10.5, .semibold).monospacedDigit())
                        .foregroundStyle(Theme.amber)
                        .padding(.horizontal, 7).padding(.vertical, 2.5)
                        .background(Theme.amber.opacity(0.14), in: Capsule())
                }
                Spacer()
                Button {
                    withAnimation(.easeInOut(duration: 0.16)) { tab = .usage }
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: "chart.bar.fill").font(.system(size: 10, weight: .semibold))
                        Text(L("返回用量", "Usage"))
                    }
                    .font(Theme.rounded(11, .semibold))
                    .foregroundStyle(Theme.text)
                    .padding(.horizontal, 9).padding(.vertical, 4)
                    .background(Color.white.opacity(0.08), in: Capsule())
                }
                .buttonStyle(.plain)
            } else {
                Image(systemName: "chart.bar.fill").font(.system(size: 11, weight: .semibold)).foregroundStyle(Theme.cyan)
                Text(L("用量", "Usage")).font(Theme.rounded(13, .semibold)).foregroundStyle(Theme.text)

                if !tools.isEmpty {
                    Rectangle().fill(Theme.hairline).frame(width: 1, height: 14).padding(.horizontal, 2)
                    HStack(spacing: 4) {
                        filterPill(title: L("全部", "All"), selected: selectedTool == nil) {
                            selectedTool = nil
                        }
                        ForEach(tools.prefix(4), id: \.0) { app, _ in
                            filterPill(title: DisplayLink.toolName(app), selected: selectedTool == app) {
                                selectedTool = selectedTool == app ? nil : app
                            }
                        }
                    }
                }

                Spacer(minLength: 4)

                Text("CC Switch").font(Theme.rounded(10, .medium)).foregroundStyle(Theme.tertiary)

                Button {
                    withAnimation(.easeInOut(duration: 0.16)) { tab = .sessions }
                } label: {
                    HStack(spacing: 4) {
                        Image(systemName: waiting > 0 ? "exclamationmark.bubble.fill" : "terminal")
                            .font(.system(size: 10, weight: .semibold))
                        Text(waiting > 0 ? L("待确认 \(waiting)", "Needs You · \(waiting)") : L("会话 \(sessionCount)", "Sessions · \(sessionCount)"))
                            .monospacedDigit()
                    }
                    .font(Theme.rounded(10.5, .semibold))
                    .foregroundStyle(waiting > 0 ? Theme.amber : Theme.secondary)
                    .padding(.horizontal, 8).padding(.vertical, 3.5)
                    .background(waiting > 0 ? Theme.amber.opacity(0.14) : Color.white.opacity(0.06), in: Capsule())
                    .overlay(Capsule().strokeBorder(waiting > 0 ? Theme.amber.opacity(0.30) : Theme.hairline, lineWidth: 0.75))
                }
                .buttonStyle(.plain)
                .help(L("查看 AI 工具会话", "View AI tool sessions"))
            }
        }
        .padding(.horizontal, 14)
    }

    private func filterPill(title: String, selected: Bool, action: @escaping () -> Void) -> some View {
        Button {
            withAnimation(.easeInOut(duration: 0.14)) { action() }
        } label: {
            Text(title)
                .font(Theme.rounded(10.5, selected ? .semibold : .medium))
                .foregroundStyle(selected ? Theme.text : Theme.secondary)
                .lineLimit(1)
                .padding(.horizontal, 8).padding(.vertical, 3.5)
                .background(selected ? Theme.cyan.opacity(0.20) : Color.white.opacity(0.04), in: Capsule())
                .overlay(Capsule().strokeBorder(selected ? Theme.cyan.opacity(0.45) : Color.clear, lineWidth: 0.75))
        }
        .buttonStyle(.plain)
    }

    private func attentionBanner(_ session: AgentSession, total: Int) -> some View {
        let project = DisplayLink.project(session.cwd)
        let tool = DisplayLink.toolName(session.tool)
        let head = project.isEmpty ? tool : "\(tool) · \(project)"
        let msg = session.message.isEmpty ? session.title : session.message
        return Button {
            withAnimation(.easeInOut(duration: 0.16)) { tab = .sessions }
        } label: {
            HStack(spacing: 7) {
                Image(systemName: "exclamationmark.triangle.fill")
                    .font(.system(size: 10.5, weight: .semibold))
                    .foregroundStyle(Theme.amber)
                Text(head).font(Theme.rounded(11, .semibold)).foregroundStyle(Theme.amber)
                if !msg.isEmpty {
                    Text(msg).font(Theme.rounded(11)).foregroundStyle(Theme.text).lineLimit(1).truncationMode(.tail)
                }
                Spacer(minLength: 4)
                Text(total > 1 ? L("共 \(total) 项 · 查看", "\(total) items · View") : L("查看", "View"))
                    .font(Theme.rounded(10.5, .semibold))
                    .foregroundStyle(Theme.amber)
                Image(systemName: "chevron.right").font(.system(size: 9, weight: .bold)).foregroundStyle(Theme.amber)
            }
            .padding(.horizontal, 14)
            .padding(.vertical, 7)
            .background(Theme.amber.opacity(0.08))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }

    // MARK: - 用量视图（双列铺满，无需翻页）

    private func usageBody(_ data: [String: Any], hasAttentionBanner: Bool) -> some View {
        let view = resolvedUsage(from: data)
        let compact = hasAttentionBanner
        let padV: CGFloat = compact ? 10 : 13

        return HStack(alignment: .top, spacing: 0) {
            // 左列：Token 圆环 + 4 项指标 + 图例 + 近 7 天柱状图
            VStack(alignment: .leading, spacing: compact ? 8 : 10) {
                HStack(spacing: 14) {
                    tokenRing(view.mix, tokens: view.tokens, size: compact ? 86 : 94)
                    VStack(spacing: 6) {
                        HStack(spacing: 6) {
                            metric(L("请求", "Requests"), "\(view.calls)", color: Theme.text)
                            metric(L("预估费用", "Est. Cost"), String(format: "$%.2f", view.cost), color: Theme.text)
                        }
                        HStack(spacing: 6) {
                            metric(L("缓存命中", "Cache Hit"), view.cacheText, color: Theme.mint)
                                .help(L("缓存读取 Token 占全部输入 Token 的比例", "Cache-read tokens as a share of input tokens"))
                            metric(L("输出速度", "Output Speed"), view.speed > 0 ? "\(view.speed) tok/s" : "—", color: Theme.cyan)
                                .help(L("有计时的流式请求中，输出 Token 除以首字后的总生成时间",
                                        "Output tokens divided by generation time after the first token, for timed streaming requests"))
                        }
                    }
                }
                tokenLegend(view.mix)
                Rectangle().fill(Theme.hairline).frame(height: 1)
                if view.days.count == 7 {
                    HStack {
                        Text(L("近 7 天 Token", "Tokens · Last 7 Days"))
                        Spacer()
                        Text(Format.tokens(view.weekTokens)).monospacedDigit()
                    }
                    .font(Theme.rounded(11.5, .semibold)).foregroundStyle(Theme.text)
                    chart(view.days, barHeight: compact ? 40 : 48)
                }
            }
            .padding(.horizontal, 14)
            .padding(.vertical, padV)
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)

            Rectangle().fill(Theme.hairline).frame(width: 1)

            // 右列：今日按模型（默认前 3 条，可展开） + 今日按工具
            VStack(alignment: .leading, spacing: compact ? 8 : 10) {
                modelSection(view.models, total: view.tokens)
                if selectedTool == nil, !view.tools.isEmpty {
                    Rectangle().fill(Theme.hairline).frame(height: 1)
                    toolsSection(view.tools, total: view.tokens)
                } else if let selectedTool {
                    Rectangle().fill(Theme.hairline).frame(height: 1)
                    selectedToolFooter(selectedTool, view: view)
                }
            }
            .padding(.horizontal, 14)
            .padding(.vertical, padV)
            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        }
    }

    private struct ResolvedUsage {
        var tokens: Int64
        var calls: Int
        var cost: Double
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

    private func resolvedUsage(from data: [String: Any]) -> ResolvedUsage {
        let toolsList = activeTools(from: data)
        if let app = selectedTool,
           let row = (data["tools"] as? [[String: Any]] ?? []).first(where: { $0["app"] as? String == app }) {
            let today = row["today"] as? [String: Any] ?? [:]
            let week = row["week"] as? [String: Any] ?? [:]
            let parts = today["mix"] as? [Int64] ?? []
            let cacheRaw = today["cache"] as? Int ?? -1
            let cacheText = cacheRaw >= 0 ? String(format: "%.1f%%", Double(cacheRaw) / 10) : "—"
            return ResolvedUsage(
                tokens: today["tokens"] as? Int64 ?? 0,
                calls: today["calls"] as? Int ?? 0,
                cost: today["cost"] as? Double ?? 0,
                cacheText: cacheText,
                speed: today["tps"] as? Int ?? 0,
                mix: parts,
                models: row["models"] as? [[String: Any]] ?? [],
                days: row["days"] as? [Int64] ?? [],
                weekTokens: week["tokens"] as? Int64 ?? 0,
                weekCost: week["cost"] as? Double ?? 0,
                tools: toolsList
            )
        }

        let today = data["today"] as? [String: Any] ?? [:]
        let week = data["week"] as? [String: Any] ?? [:]
        let details = data["dashboard"] as? [String: Any] ?? [:]
        let parts = details["mix"] as? [Int64] ?? []
        let cache = parts.count == 4 && (parts[0] > 0 || parts[2] > 0 || parts[3] > 0)
            ? String(format: "%.1f%%", Double(today["cache"] as? Int ?? 0) / 10) : "—"
        return ResolvedUsage(
            tokens: today["tokens"] as? Int64 ?? 0,
            calls: today["calls"] as? Int ?? 0,
            cost: today["cost"] as? Double ?? 0,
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
                modelRow(L("模型", "Model"), tokens: "Token", share: L("占比", "Share"), calls: L("请求", "Calls"))
                    .foregroundStyle(Theme.secondary)
                ForEach(visible.indices, id: \.self) { index in
                    let entry = visible[index]
                    let name = entry["model"] as? String ?? ""
                    let count = entry["tokens"] as? Int64 ?? 0
                    let ratio = Double(count) / Double(max(1, total))
                    modelRow(name.isEmpty ? L("未知模型", "Unknown Model") : name,
                             tokens: Format.tokens(count),
                             share: ratio > 0 && ratio < 0.01 ? "<1%" : Format.percent(ratio),
                             calls: "\(entry["calls"] as? Int ?? 0)", ratio: ratio)
                        .foregroundStyle(Theme.text)
                }
            }
        }
    }

    private func toolsSection(_ tools: [(String, Int64)], total: Int64) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            Text(L("今日按工具", "By Tool Today"))
                .font(Theme.rounded(11.5, .semibold)).foregroundStyle(Theme.text)
            ForEach(tools.prefix(4), id: \.0) { app, count in
                Button {
                    withAnimation(.easeInOut(duration: 0.14)) { selectedTool = app }
                } label: {
                    HStack(spacing: 8) {
                        Text(DisplayLink.toolName(app)).lineLimit(1).frame(width: 82, alignment: .leading)
                        meter(Double(count) / Double(max(1, total)), fill: AnyShapeStyle(Theme.progress))
                        Text(Format.tokens(count)).monospacedDigit()
                            .frame(minWidth: 42, alignment: .trailing)
                    }
                    .font(Theme.rounded(10.5, .medium)).foregroundStyle(Theme.secondary)
                    .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .help(L("点击只看 \(DisplayLink.toolName(app))", "Filter to \(DisplayLink.toolName(app))"))
            }
        }
    }

    private func selectedToolFooter(_ app: String, view: ResolvedUsage) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack {
                Text(L("\(DisplayLink.toolName(app)) · 本周", "\(DisplayLink.toolName(app)) · Week"))
                    .font(Theme.rounded(11.5, .semibold)).foregroundStyle(Theme.text)
                Spacer()
                Button {
                    withAnimation(.easeInOut(duration: 0.14)) { selectedTool = nil }
                } label: {
                    Text(L("查看全部 ›", "All Tools ›"))
                        .font(Theme.rounded(10.5, .semibold)).foregroundStyle(Theme.cyan)
                }
                .buttonStyle(.plain)
            }
            HStack(spacing: 8) {
                metric(L("近 7 天 Token", "7d Tokens"), Format.tokens(view.weekTokens), color: Theme.text)
                metric(L("近 7 天费用", "7d Cost"), String(format: "$%.2f", view.weekCost), color: Theme.text)
            }
        }
    }

    // MARK: - 会话视图

    private func sessionsBody(_ sessions: [AgentSession]) -> some View {
        MaybeScroll(showsIndicators: true) {
            VStack(alignment: .leading, spacing: 0) {
                if sessions.isEmpty {
                    VStack(spacing: 8) {
                        PetView(mood: .idle, role: .agent, size: 31)
                        Text(L("暂无会话", "No sessions yet")).foregroundStyle(Theme.secondary)
                    }
                    .font(Theme.rounded(12, .medium))
                    .frame(maxWidth: .infinity)
                    .padding(.vertical, 48)
                } else {
                    ForEach(sessions, id: \.sessionKey) { session in
                        sessionRow(session)
                        if session.sessionKey != sessions.last?.sessionKey {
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
        let context = project.isEmpty || project == title ? tool : "\(tool) · \(project)"
        let hasPlan = session.state == .working && session.plan.total > 0
        let detail = hasPlan && !session.plan.now.isEmpty ? session.plan.now : session.message

        return HStack(alignment: .top, spacing: 9) {
            RoundedRectangle(cornerRadius: 1.5).fill(info.color).frame(width: 3).padding(.vertical, 2)
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 5) {
                    Text(context).foregroundStyle(Theme.secondary).lineLimit(1).truncationMode(.middle)
                    Spacer(minLength: 4)
                    Text(info.label).foregroundStyle(info.color).fixedSize()
                }
                .font(Theme.rounded(10.5, .medium))
                Text(title).font(Theme.rounded(12.5, .semibold)).foregroundStyle(Theme.text)
                    .lineLimit(1).help(title)
                if !detail.isEmpty, detail != title {
                    Text(detail).font(Theme.rounded(11)).foregroundStyle(Theme.secondary)
                        .lineLimit(2).help(detail)
                }
                if hasPlan {
                    HStack(spacing: 7) {
                        meter(Double(session.plan.done) / Double(session.plan.total), fill: AnyShapeStyle(Theme.progress))
                        Text("\(session.plan.done)/\(session.plan.total)")
                            .font(Theme.mono(10)).foregroundStyle(Theme.secondary)
                    }
                }
            }
        }
        .fixedSize(horizontal: false, vertical: true)
        .padding(.vertical, 10)
        .background {
            if session.state == .attention {
                RoundedRectangle(cornerRadius: 9).fill(Theme.amber.opacity(0.06))
                    .overlay(RoundedRectangle(cornerRadius: 9).strokeBorder(Theme.amber.opacity(0.22), lineWidth: 0.75))
                    .padding(.horizontal, -6).padding(.vertical, 4)
            }
        }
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
            Circle().strokeBorder(Theme.track, lineWidth: 6.5)
            if total > 0 {
                ForEach(parts.indices, id: \.self) { index in
                    let fraction = Double(parts[index]) / Double(total)
                    let start = Double(parts.prefix(index).reduce(0, +)) / Double(total)
                    let gap = separated ? min(0.007, fraction / 4) : 0
                    if fraction > 0 {
                        Circle().inset(by: 3.25)
                            .trim(from: start + gap, to: start + fraction - gap)
                            .stroke(tokenColors[index], lineWidth: 6.5)
                            .rotationEffect(.degrees(-90))
                    }
                }
            }
            VStack(spacing: 2) {
                Text(Format.tokens(tokens))
                    .font(Theme.rounded(20, .semibold).monospacedDigit()).foregroundStyle(Theme.text)
                    .lineLimit(1).minimumScaleFactor(0.65)
                Text(L("今日 Token", "Tokens Today"))
                    .font(Theme.rounded(9, .medium)).foregroundStyle(Theme.secondary)
            }
            .padding(.horizontal, 10)
        }
        .frame(width: size, height: size)
        .accessibilityElement(children: .combine)
        .help(L("今日共 \(tokens) Token", "\(tokens) tokens today"))
    }

    private func tokenLegend(_ parts: [Int64]) -> some View {
        let labels = [L("输入", "Input"), L("输出", "Output"), L("缓存读", "Cache Read"), L("缓存写", "Cache Write")]
        return HStack(spacing: 4) {
            ForEach(labels.indices, id: \.self) { index in
                HStack(spacing: 3) {
                    Circle().fill(tokenColors[index]).frame(width: 5, height: 5)
                    Text(labels[index]).lineLimit(1)
                }
                .font(Theme.rounded(9.5, .medium)).foregroundStyle(Theme.secondary)
                .frame(maxWidth: .infinity)
                .help("\(labels[index]) · \(Format.tokens(parts.indices.contains(index) ? parts[index] : 0)) Token")
            }
        }
    }

    private func metric(_ label: String, _ value: String, color: Color) -> some View {
        VStack(alignment: .leading, spacing: 2) {
            Text(label).font(Theme.rounded(9.5, .medium)).foregroundStyle(Theme.secondary).lineLimit(1)
            Text(value).font(Theme.rounded(13.5, .semibold).monospacedDigit()).foregroundStyle(color)
                .lineLimit(1).minimumScaleFactor(0.7)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.horizontal, 8)
        .padding(.vertical, 6)
        .background(Color.white.opacity(0.035), in: RoundedRectangle(cornerRadius: 8))
    }

    private func modelRow(_ name: String, tokens: String, share: String, calls: String, ratio: Double? = nil) -> some View {
        HStack(spacing: 6) {
            Text(name).lineLimit(1).truncationMode(.middle).help(name)
                .frame(maxWidth: .infinity, alignment: .leading)
            Text(tokens).monospacedDigit().frame(width: 42, alignment: .trailing)
            HStack(spacing: 4) {
                if let ratio {
                    meter(ratio, fill: AnyShapeStyle(Theme.cyan))
                        .frame(width: 22)
                }
                Text(share).monospacedDigit().frame(width: 30, alignment: .trailing)
            }
            .frame(width: 56, height: 18, alignment: .trailing)
            Text(calls).monospacedDigit().frame(width: 32, alignment: .trailing)
        }
        .font(Theme.rounded(10.5, .medium))
    }

    private func chart(_ days: [Int64], barHeight: CGFloat) -> some View {
        let peak = max(1, days.max() ?? 0)
        let calendar = Calendar.current
        let now = Date()
        let todayFill = LinearGradient(colors: [Theme.mint, Theme.cyan], startPoint: .top, endPoint: .bottom)
        return HStack(spacing: 6) {
            ForEach(days.indices, id: \.self) { i in
                let date = calendar.date(byAdding: .day, value: i - 6, to: now) ?? now
                let fill: AnyShapeStyle = i == 6 ? AnyShapeStyle(todayFill) : AnyShapeStyle(Theme.cyan.opacity(0.38))
                VStack(spacing: 4) {
                    ZStack(alignment: .bottom) {
                        RoundedRectangle(cornerRadius: 4).fill(Theme.track)
                        if days[i] > 0 {
                            RoundedRectangle(cornerRadius: 4).fill(fill)
                                .frame(height: max(3, barHeight * Double(days[i]) / Double(peak)))
                        }
                    }
                    .frame(width: 20, height: barHeight)
                    Text(i == 6 ? L("今天", "Today") : "\(calendar.component(.day, from: date))")
                        .font(Theme.rounded(9.5, .medium))
                        .foregroundStyle(i == 6 ? Theme.cyan : Theme.secondary)
                }
                .frame(maxWidth: .infinity)
                .accessibilityElement(children: .ignore)
                .accessibilityLabel("\(date.formatted(date: .abbreviated, time: .omitted)) · \(Format.tokens(days[i])) Token")
                .help("\(date.formatted(date: .abbreviated, time: .omitted)) · \(Format.tokens(days[i])) Token")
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
        .frame(height: 4)
        .accessibilityHidden(true)
    }
}
