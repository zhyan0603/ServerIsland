import AppKit
import SwiftUI

/// 工作台大屏「预计完成」排期看板：
/// 默认展示甘特时间轴视图（可切到大日历网格），完全复用已有快照中的真实速度 ETA，不发额外 SSH。
/// 另提供默认关闭的轻开关，按需以虚线叠加无进度作业的调度时限上限，绝不与真实进度混淆。
struct WorkbenchSchedulePage: View {
    enum Mode: String, CaseIterable {
        case timeline
        case calendar

        var label: String {
            switch self {
            case .timeline: return L("时间轴", "Timeline")
            case .calendar: return L("日历", "Calendar")
            }
        }
        var icon: String {
            switch self {
            case .timeline: return "chart.bar.xaxis"
            case .calendar: return "calendar"
            }
        }
    }

    enum Horizon: Int, CaseIterable, Identifiable {
        case h24 = 1
        case d3 = 3
        case d7 = 7
        case d14 = 14
        case d28 = 28
        case all = 0

        var id: Int { rawValue }
        var label: String {
            switch self {
            case .h24: return L("24 小时", "24h")
            case .d3: return L("3 天", "3d")
            case .d7: return L("7 天", "7d")
            case .d14: return L("14 天", "14d")
            case .d28: return L("28 天", "28d")
            case .all: return L("全部", "All")
            }
        }
        var seconds: TimeInterval? {
            rawValue == 0 ? nil : Double(rawValue) * 86_400
        }
    }

    struct Entry: Identifiable {
        let host: HostConfig
        let job: RemoteJob
        let finish: Date
        let remaining: TimeInterval
        let limitDate: Date?
        let overrun: TimeInterval?
        let isTimeLimitOnly: Bool
        let starred: Bool

        var id: String { host.id.uuidString + "/" + job.id }
    }

    @ObservedObject var engine: MonitorEngine
    @ObservedObject var store: ConfigStore
    var query: String
    @Binding var mode: Mode
    var onOpen: (HostConfig, RemoteJob) -> Void

    @State private var horizon: Horizon = .d7
    @State private var hostFilter: UUID?
    @State private var starredOnly = false
    @State private var atRiskOnly = false
    @State private var includeTimeLimits = false
    @State private var selectedDay: Date?

    init(engine: MonitorEngine, store: ConfigStore, query: String = "",
         mode: Binding<Mode>, onOpen: @escaping (HostConfig, RemoteJob) -> Void) {
        self.engine = engine
        self.store = store
        self.query = query
        self._mode = mode
        self.onOpen = onOpen
    }

    private func buildEntries(now: Date) -> [Entry] {
        var out: [Entry] = []
        let q = query.trimmingCharacters(in: .whitespacesAndNewlines)
        for (host, snap) in engine.orderedHosts where !host.paused && !snap.health.isProblem {
            if let hostFilter, hostFilter != host.id { continue }
            guard let sample = snap.lastUpdate else { continue }
            for job in snap.jobs where job.state == .running {
                let starred = engine.isStarred(host.id, job.id)
                if starredOnly && !starred { continue }
                if !q.isEmpty {
                    let hay = [host.displayName, job.name, job.id, job.workdir ?? "", job.app?.title ?? ""]
                    if !hay.contains(where: { $0.localizedCaseInsensitiveContains(q) }) { continue }
                }
                let quiet = job.app?.updatedAt.map { sample.timeIntervalSince($0) } ?? 0
                let stalled = job.app?.finished == false
                    && quiet >= Double(max(store.settings.stalledMinutes * 60, store.interval(for: host) * 10))
                let limitDate: Date? = {
                    guard let limit = job.limit, let elapsed = job.elapsed, limit > elapsed else { return nil }
                    return sample.addingTimeInterval(limit - elapsed)
                }()
                if !stalled, let eta = job.eta, eta.isFinite, eta > 0, job.app?.hasTarget == true {
                    let finish = sample.addingTimeInterval(eta)
                    if finish > now {
                        let entry = Entry(host: host, job: job, finish: finish,
                                          remaining: finish.timeIntervalSince(now),
                                          limitDate: limitDate, overrun: job.overrun,
                                          isTimeLimitOnly: false, starred: starred)
                        if !atRiskOnly || entry.overrun != nil { out.append(entry) }
                    }
                } else if includeTimeLimits, let limitDate, limitDate > now {
                    let entry = Entry(host: host, job: job, finish: limitDate,
                                      remaining: limitDate.timeIntervalSince(now),
                                      limitDate: limitDate, overrun: nil,
                                      isTimeLimitOnly: true, starred: starred)
                    if !atRiskOnly { out.append(entry) }
                }
            }
        }
        return out.sorted { $0.finish < $1.finish }
    }

    var body: some View {
        TimelineView(.periodic(from: .now, by: 30)) { ctx in
            let now = ctx.date
            let allEntries = buildEntries(now: now)
            let horizonSeconds = effectiveSpan(now: now, entries: allEntries)
            let visibleEntries: [Entry] = {
                if mode == .calendar {
                    let cal = Calendar.current
                    let today = cal.startOfDay(for: now)
                    let count = calendarDaysCount
                    let end = cal.date(byAdding: .day, value: count, to: today) ?? now
                    return allEntries.filter { $0.finish >= today && $0.finish < end }
                }
                guard let limit = horizon.seconds else { return allEntries }
                return allEntries.filter { $0.remaining <= limit }
            }()
            let laterCount = max(0, allEntries.count - visibleEntries.count)

            VStack(alignment: .leading, spacing: 16) {
                summaryStrip(now: now, entries: allEntries)
                controlsBar
                MaybeScroll {
                    VStack(alignment: .leading, spacing: 16) {
                        if mode == .timeline {
                            timelineCard(now: now, span: horizonSeconds, entries: visibleEntries, laterCount: laterCount)
                        } else {
                            calendarSection(now: now, entries: visibleEntries, laterCount: laterCount)
                        }
                    }
                    .padding(.bottom, 12)
                }
            }
        }
    }

    private var calendarDaysCount: Int {
        switch horizon {
        case .d14: return 14
        case .d28: return 28
        default: return 7
        }
    }

    private func effectiveSpan(now: Date, entries: [Entry]) -> TimeInterval {
        if let fixed = horizon.seconds { return fixed }
        let maxRem = entries.map(\.remaining).max() ?? 86_400
        return max(3600 * 4, maxRem * 1.12)
    }

    // MARK: - 顶部 3 项摘要卡

    private func summaryStrip(now: Date, entries: [Entry]) -> some View {
        let cal = Calendar.current
        let todayEnd = cal.date(byAdding: .day, value: 1, to: cal.startOfDay(for: now)) ?? now
        let next = entries.first { !$0.isTimeLimitOnly } ?? entries.first
        let todayCount = entries.filter { $0.finish < todayEnd && !$0.isTimeLimitOnly }.count
        let riskCount = entries.filter { $0.overrun != nil }.count

        return HStack(spacing: 12) {
            Button {
                if let next { onOpen(next.host, next.job) }
            } label: {
                HStack(spacing: 12) {
                    Image(systemName: "flag.checkered")
                        .font(.system(size: 15, weight: .semibold)).foregroundStyle(Theme.mint)
                        .frame(width: 36, height: 36)
                        .background(Theme.mint.opacity(0.12), in: Circle())
                    VStack(alignment: .leading, spacing: 2) {
                        Text(L("下一个完成", "Next to Finish"))
                            .font(Theme.rounded(11, .medium)).foregroundStyle(Theme.secondary)
                        if let next {
                            HStack(alignment: .firstTextBaseline, spacing: 6) {
                                Text(next.job.name).font(Theme.rounded(15, .semibold)).lineLimit(1).truncationMode(.middle)
                                Text(L("约 ", "in ") + Format.shortDuration(next.remaining))
                                    .font(Theme.rounded(12.5, .semibold).monospacedDigit()).foregroundStyle(Theme.mint)
                            }
                            Text(next.host.displayName + " · " + localTimeLabel(next.finish, now: now))
                                .font(Theme.rounded(11).monospacedDigit()).foregroundStyle(Theme.tertiary).lineLimit(1)
                        } else {
                            Text(L("暂无预计完成任务", "No active estimates"))
                                .font(Theme.rounded(14, .medium)).foregroundStyle(Theme.tertiary)
                        }
                    }
                    Spacer(minLength: 0)
                }
                .padding(.horizontal, 14).padding(.vertical, 12)
                .frame(maxWidth: .infinity, minHeight: 72, alignment: .leading)
                .background(Theme.card, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
                .overlay(RoundedRectangle(cornerRadius: 14, style: .continuous).strokeBorder(Theme.cardBorder, lineWidth: 1))
                .shadow(color: Theme.cardShadow, radius: 6, y: 2)
            }
            .buttonStyle(.plain)
            .disabled(next == nil)

            summaryStatCard(icon: "sun.horizon.fill", title: L("今日预计完成", "Due Today"),
                            value: "\(todayCount)",
                            subtitle: L("以本地午夜前为准", "Before local midnight"),
                            tint: Theme.cyan, active: false) {
                mode = .timeline
                horizon = .h24
                atRiskOnly = false
            }

            summaryStatCard(icon: "exclamationmark.triangle.fill", title: L("时限风险", "Overrun Risk"),
                            value: "\(riskCount)",
                            subtitle: riskCount > 0
                                ? L("按当前速度将超出时限", "May exceed time limit")
                                : L("全部在时限内", "All within limits"),
                            tint: riskCount > 0 ? Theme.coral : Theme.secondary,
                            active: atRiskOnly) {
                atRiskOnly.toggle()
            }
        }
    }

    private func summaryStatCard(icon: String, title: String, value: String, subtitle: String,
                                 tint: Color, active: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            HStack(spacing: 12) {
                Image(systemName: icon)
                    .font(.system(size: 14, weight: .semibold)).foregroundStyle(tint)
                    .frame(width: 36, height: 36)
                    .background(tint.opacity(0.12), in: Circle())
                VStack(alignment: .leading, spacing: 2) {
                    Text(title).font(Theme.rounded(11, .medium)).foregroundStyle(Theme.secondary)
                    Text(value).font(Theme.rounded(22, .semibold).monospacedDigit()).foregroundStyle(Theme.text)
                    Text(subtitle).font(Theme.rounded(10.5)).foregroundStyle(Theme.tertiary).lineLimit(1)
                }
                Spacer(minLength: 0)
            }
            .padding(.horizontal, 14).padding(.vertical, 10)
            .frame(width: 218, alignment: .leading)
            .frame(minHeight: 72)
            .background(Theme.card, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 14, style: .continuous)
                .strokeBorder(active ? tint : Theme.cardBorder, lineWidth: active ? 1.5 : 1))
            .shadow(color: Theme.cardShadow, radius: 6, y: 2)
            .contentShape(RoundedRectangle(cornerRadius: 14, style: .continuous))
        }
        .buttonStyle(.plain)
    }

    // MARK: - 顶部控制栏

    private var controlsBar: some View {
        let horizons: [Horizon] = mode == .calendar ? [.d7, .d14, .d28] : [.h24, .d3, .d7, .d14, .all]
        return HStack(spacing: 10) {
            HStack(spacing: 2) {
                ForEach(Mode.allCases, id: \.self) { m in
                    let on = mode == m
                    Button {
                        withAnimation(.easeInOut(duration: 0.15)) {
                            mode = m
                            selectedDay = nil
                            if m == .calendar && ![.d7, .d14, .d28].contains(horizon) {
                                horizon = .d7
                            }
                        }
                    } label: {
                        HStack(spacing: 5) {
                            Image(systemName: m.icon).font(.system(size: 11, weight: .semibold))
                            Text(m.label).font(Theme.rounded(12, on ? .semibold : .medium))
                        }
                        .foregroundStyle(on ? Theme.text : Theme.secondary)
                        .padding(.horizontal, 10).frame(height: 26)
                        .background(on ? Theme.surfaceStrong : Color.clear, in: RoundedRectangle(cornerRadius: 7))
                    }
                    .buttonStyle(.plain)
                }
            }
            .padding(2)
            .background(Theme.surface, in: RoundedRectangle(cornerRadius: 9))
            .overlay(RoundedRectangle(cornerRadius: 9).strokeBorder(Theme.hairline, lineWidth: 0.75))

            HStack(spacing: 2) {
                ForEach(horizons) { h in
                    let on = horizon == h
                    Button {
                        horizon = h
                        selectedDay = nil
                    } label: {
                        Text(h.label)
                            .font(Theme.rounded(11.5, on ? .semibold : .medium).monospacedDigit())
                            .foregroundStyle(on ? Theme.text : Theme.secondary)
                            .padding(.horizontal, 9).frame(height: 26)
                            .background(on ? Theme.surfaceStrong : Color.clear, in: Capsule())
                    }
                    .buttonStyle(.plain)
                }
            }
            .padding(2)
            .background(Theme.surface, in: Capsule())
            .overlay(Capsule().strokeBorder(Theme.hairline, lineWidth: 0.75))

            Spacer(minLength: 4)

            scheduleHostMenu

            Button {
                starredOnly.toggle()
            } label: {
                HStack(spacing: 4) {
                    Image(systemName: starredOnly ? "star.fill" : "star").font(.system(size: 10, weight: .semibold))
                    Text(L("关注", "Starred")).font(Theme.rounded(11.5, .medium))
                }
                .foregroundStyle(starredOnly ? Theme.amber : Theme.secondary)
                .padding(.horizontal, 9).frame(height: 26)
                .background(starredOnly ? Theme.amber.opacity(0.16) : Theme.surface, in: Capsule())
                .overlay(Capsule().strokeBorder(starredOnly ? Theme.amber.opacity(0.35) : Theme.hairline, lineWidth: 0.75))
            }
            .buttonStyle(.plain)

            Button {
                includeTimeLimits.toggle()
            } label: {
                HStack(spacing: 4) {
                    Image(systemName: includeTimeLimits ? "checkmark.square.fill" : "square")
                        .font(.system(size: 11, weight: .semibold))
                        .foregroundStyle(includeTimeLimits ? Theme.cyan : Theme.tertiary)
                    Text(L("含无进度时限", "Show time limits"))
                        .font(Theme.rounded(11.5, .medium))
                        .foregroundStyle(includeTimeLimits ? Theme.text : Theme.secondary)
                }
                .padding(.horizontal, 9).frame(height: 26)
                .background(includeTimeLimits ? Theme.cyan.opacity(0.12) : Theme.surface, in: Capsule())
                .overlay(Capsule().strokeBorder(includeTimeLimits ? Theme.cyan.opacity(0.3) : Theme.hairline, lineWidth: 0.75))
            }
            .buttonStyle(.plain)
            .help(L("对没有识别到真实软件进度的作业，用虚线单独标出调度系统的最晚时限（不等同于实际完成时间）",
                    "Show dashed scheduler time-limit ceilings for jobs without real software progress (not actual completion estimates)"))
        }
    }

    private var scheduleHostMenu: some View {
        let hosts = engine.orderedHosts.map(\.0)
        let title = hosts.first { $0.id == hostFilter }?.displayName ?? L("全部服务器", "All Servers")
        return Menu {
            Button { hostFilter = nil } label: {
                Label(L("全部服务器", "All Servers"), systemImage: hostFilter == nil ? "checkmark" : "")
            }
            Divider()
            ForEach(hosts) { h in
                Button { hostFilter = h.id } label: {
                    Label(h.displayName, systemImage: hostFilter == h.id ? "checkmark" : "")
                }
            }
        } label: {
            HStack(spacing: 5) {
                Image(systemName: "server.rack").font(.system(size: 10, weight: .semibold))
                Text(title).font(Theme.rounded(11.5, .medium)).lineLimit(1).truncationMode(.middle)
                Image(systemName: "chevron.down").font(.system(size: 8.5, weight: .bold))
            }
            .foregroundStyle(hostFilter == nil ? Theme.secondary : Theme.cyan)
            .padding(.horizontal, 10).frame(height: 26)
            .background(hostFilter == nil ? Theme.surface : Theme.cyan.opacity(0.14), in: Capsule())
            .overlay(Capsule().strokeBorder(hostFilter == nil ? Theme.hairline : Theme.cyan.opacity(0.35), lineWidth: 0.75))
        }
        .menuStyle(.button)
        .buttonStyle(.plain)
        .menuIndicator(.hidden)
        .fixedSize()
    }

    // MARK: - 视图 A：甘特时间轴

    private func timelineCard(now: Date, span: TimeInterval, entries: [Entry], laterCount: Int) -> some View {
        let ticks = makeTicks(now: now, span: span)
        return VStack(alignment: .leading, spacing: 0) {
            if entries.isEmpty {
                emptyScheduleView(laterCount: laterCount)
            } else {
                // 时间刻度表头
                HStack(spacing: 14) {
                    Text(L("任务与进度", "Job & Progress"))
                        .font(Theme.rounded(11.5, .semibold)).foregroundStyle(Theme.secondary)
                        .frame(width: 242, alignment: .leading)
                    GeometryReader { geo in
                        ZStack(alignment: .leading) {
                            ForEach(Array(ticks.enumerated()), id: \.offset) { idx, tick in
                                let isFirst = idx == 0
                                let isLast = idx == ticks.count - 1
                                let x = geo.size.width * tick.fraction
                                Text(tick.label)
                                    .font(Theme.rounded(10.5, isFirst ? .semibold : .medium).monospacedDigit())
                                    .foregroundStyle(isFirst ? Theme.mint : Theme.tertiary)
                                    .fixedSize()
                                    .frame(maxWidth: .infinity, alignment: isFirst ? .leading : (isLast ? .trailing : .center))
                                    .position(x: isFirst ? geo.size.width / 2 : (isLast ? geo.size.width / 2 : x),
                                              y: geo.size.height / 2)
                            }
                        }
                        .frame(maxWidth: .infinity, maxHeight: .infinity)
                    }
                    .frame(height: 22)
                    Text(L("预计完成", "Est. Finish"))
                        .font(Theme.rounded(11.5, .semibold)).foregroundStyle(Theme.secondary)
                        .frame(width: 118, alignment: .trailing)
                }
                .padding(.bottom, 10)

                ForEach(entries) { entry in
                    Rectangle().fill(Theme.hairline).frame(height: 1)
                    timelineRow(entry, now: now, span: span, ticks: ticks)
                }

                if laterCount > 0 {
                    Rectangle().fill(Theme.hairline).frame(height: 1)
                    HStack {
                        Spacer()
                        Button {
                            horizon = .all
                        } label: {
                            Text(L("还有 \(laterCount) 项更晚结束 · 查看全部", "\(laterCount) more finishing later · Show all"))
                                .font(Theme.rounded(12, .medium)).foregroundStyle(Theme.cyan)
                        }
                        .buttonStyle(.plain)
                        Spacer()
                    }
                    .padding(.top, 12)
                }

                // 图例说明
                HStack(spacing: 16) {
                    legendDot(Theme.mint, L("实时进度推算", "Live ETA"))
                    legendDot(Theme.coral, L("竖线 = 触达时限（可能超时）", "Vertical bar = Time limit (overrun risk)"))
                    if includeTimeLimits {
                        legendDot(Theme.tertiary, L("虚线 = 仅调度时限上限", "Dashed = Time-limit ceiling only"))
                    }
                    Spacer()
                    Text(L("本地时间", "Local time")).font(Theme.rounded(10.5)).foregroundStyle(Theme.tertiary)
                }
                .padding(.top, 14)
            }
        }
        .padding(18)
        .background(Theme.card, in: RoundedRectangle(cornerRadius: 16, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 16, style: .continuous).strokeBorder(Theme.cardBorder, lineWidth: 1))
        .shadow(color: Theme.cardShadow, radius: 8, y: 2)
    }

    private func timelineRow(_ entry: Entry, now: Date, span: TimeInterval, ticks: [TimeTick]) -> some View {
        let ratio = min(1, max(0.02, entry.remaining / max(span, 1)))
        let limitRatio: Double? = entry.limitDate.map { min(1, max(0.01, $0.timeIntervalSince(now) / max(span, 1))) }
        let hasOverrun = entry.overrun != nil && limitRatio != nil && (limitRatio! < ratio)
        return Button {
            onOpen(entry.host, entry.job)
        } label: {
            HStack(spacing: 14) {
                // 左列：任务名 + 服务器 + 进度详情
                HStack(spacing: 7) {
                    Group {
                        if entry.starred {
                            Image(systemName: "star.fill").font(.system(size: 10)).foregroundStyle(Theme.amber)
                        } else {
                            Circle().fill(entry.isTimeLimitOnly ? Theme.tertiary : (hasOverrun ? Theme.coral : Theme.mint))
                                .frame(width: 6, height: 6)
                        }
                    }
                    .frame(width: 12, alignment: .center)
                    VStack(alignment: .leading, spacing: 3) {
                        HStack(spacing: 6) {
                            Text(entry.job.name)
                                .font(Theme.rounded(13, .semibold)).foregroundStyle(Theme.text)
                                .lineLimit(1).truncationMode(.middle)
                            if entry.isTimeLimitOnly {
                                Text(L("时限", "Limit"))
                                    .font(Theme.rounded(9.5, .semibold)).foregroundStyle(Theme.tertiary)
                                    .padding(.horizontal, 5).padding(.vertical, 1)
                                    .background(Theme.surface, in: Capsule())
                            } else if let p = entry.job.progress {
                                Text(Format.percent(p))
                                    .font(Theme.rounded(11, .semibold).monospacedDigit()).foregroundStyle(Theme.mint)
                            }
                        }
                        HStack(spacing: 6) {
                            Text(entry.host.displayName)
                                .font(Theme.rounded(10.5, .medium)).foregroundStyle(Theme.cyan)
                                .padding(.horizontal, 6).padding(.vertical, 1)
                                .background(Theme.cyan.opacity(0.12), in: Capsule())
                                .lineLimit(1)
                            if let speed = entry.job.app?.speedLabel {
                                Text(speed).font(Theme.rounded(10.5).monospacedDigit()).foregroundStyle(Theme.tertiary).lineLimit(1)
                            } else if let summary = entry.job.app?.summary, !summary.isEmpty {
                                Text(summary).font(Theme.rounded(10.5).monospacedDigit()).foregroundStyle(Theme.tertiary).lineLimit(1)
                            }
                        }
                    }
                }
                .frame(width: 242, alignment: .leading)

                // 中列：甘特进度条 + 网格线 + 时限红线
                GeometryReader { geo in
                    let w = geo.size.width
                    let barW = max(12, w * ratio)
                    let progressFrac = entry.job.progress ?? 0
                    ZStack(alignment: .leading) {
                        // 纵向时间辅助线
                        ForEach(Array(ticks.enumerated()), id: \.offset) { idx, tick in
                            Rectangle()
                                .fill(idx == 0 ? Theme.mint.opacity(0.45) : Theme.hairline)
                                .frame(width: idx == 0 ? 1.5 : 1)
                                .offset(x: w * tick.fraction)
                        }
                        // 背景轨道
                        RoundedRectangle(cornerRadius: 6, style: .continuous)
                            .fill(Theme.surface)
                            .frame(height: 16)
                        if entry.isTimeLimitOnly {
                            // 仅调度时限：虚线灰条
                            RoundedRectangle(cornerRadius: 6, style: .continuous)
                                .fill(Theme.track)
                                .overlay(RoundedRectangle(cornerRadius: 6, style: .continuous)
                                    .strokeBorder(Theme.tertiary.opacity(0.55), style: StrokeStyle(lineWidth: 1, dash: [4, 3])))
                                .frame(width: barW, height: 16)
                        } else if hasOverrun, let lr = limitRatio {
                            let safeW = max(6, w * lr)
                            // 超过时限的任务：时限前青绿，时限后珊瑚红提示超限
                            HStack(spacing: 0) {
                                Rectangle().fill(Theme.mint.opacity(0.45)).frame(width: safeW)
                                Rectangle().fill(Theme.coral.opacity(0.55)).frame(width: max(4, barW - safeW))
                            }
                            .frame(width: barW, height: 16)
                            .clipShape(RoundedRectangle(cornerRadius: 6, style: .continuous))
                            .overlay(RoundedRectangle(cornerRadius: 6, style: .continuous).strokeBorder(Theme.coral.opacity(0.5), lineWidth: 0.75))
                            // 时限红线
                            Rectangle().fill(Theme.coral).frame(width: 2, height: 24).offset(x: safeW - 1)
                        } else {
                            // 正常真实 ETA 条：带饱和度渐变
                            ZStack(alignment: .leading) {
                                RoundedRectangle(cornerRadius: 6, style: .continuous)
                                    .fill(LinearGradient(colors: [Theme.mint.opacity(0.32), Theme.cyan.opacity(0.24)],
                                                         startPoint: .leading, endPoint: .trailing))
                                if progressFrac > 0.02 {
                                    RoundedRectangle(cornerRadius: 6, style: .continuous)
                                        .fill(Theme.progress)
                                        .frame(width: max(6, barW * min(1, progressFrac)))
                                }
                            }
                            .frame(width: barW, height: 16)
                            .overlay(RoundedRectangle(cornerRadius: 6, style: .continuous)
                                .strokeBorder(Theme.mint.opacity(0.45), lineWidth: 0.75))
                        }
                    }
                    .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .leading)
                }
                .frame(height: 36)

                // 右列：精确完成时刻 + 倒计时 / 超限提示
                VStack(alignment: .trailing, spacing: 2) {
                    Text(localTimeLabel(entry.finish, now: now))
                        .font(Theme.rounded(12, .semibold).monospacedDigit())
                        .foregroundStyle(entry.isTimeLimitOnly ? Theme.secondary : (hasOverrun ? Theme.coral : Theme.text))
                    if let extra = entry.overrun {
                        Text(L("超时约 ", "Over ") + Format.shortDuration(extra))
                            .font(Theme.rounded(10.5, .semibold).monospacedDigit()).foregroundStyle(Theme.coral)
                    } else {
                        Text(L("还需 ", "in ") + Format.shortDuration(entry.remaining))
                            .font(Theme.rounded(10.5, .medium).monospacedDigit()).foregroundStyle(Theme.secondary)
                    }
                }
                .frame(width: 118, alignment: .trailing)
            }
            .padding(.vertical, 10)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(rowHelp(entry, now: now))
    }

    // MARK: - 视图 B：大日历网格 + 当日详情

    private func calendarSection(now: Date, entries: [Entry], laterCount: Int) -> some View {
        let cal = Calendar.current
        let today = cal.startOfDay(for: now)
        let days = (0..<calendarDaysCount).compactMap { cal.date(byAdding: .day, value: $0, to: today) }
        let grouped = Dictionary(grouping: entries) { cal.startOfDay(for: $0.finish) }
        let activeDay = selectedDay.flatMap { days.contains($0) ? $0 : nil }
        let detailEntries = activeDay.map { grouped[$0] ?? [] } ?? entries

        return VStack(alignment: .leading, spacing: 16) {
            VStack(alignment: .leading, spacing: 8) {
                HStack(spacing: 6) {
                    ForEach(days.prefix(7), id: \.self) { day in
                        Text(day == today
                             ? L("今天", "Today")
                             : day.formatted(.dateTime.weekday(.abbreviated).locale(Locale(identifier: L("zh_CN", "en_US")))))
                            .font(Theme.rounded(11, .semibold))
                            .foregroundStyle(day == today ? Theme.mint : Theme.secondary)
                            .frame(maxWidth: .infinity)
                    }
                }
                LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 8), count: 7), spacing: 8) {
                    ForEach(days, id: \.self) { day in
                        let items = grouped[day] ?? []
                        calendarCell(day: day, today: today, items: items, selected: activeDay == day)
                    }
                }
            }
            .padding(16)
            .background(Theme.card, in: RoundedRectangle(cornerRadius: 16, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 16, style: .continuous).strokeBorder(Theme.cardBorder, lineWidth: 1))
            .shadow(color: Theme.cardShadow, radius: 8, y: 2)

            // 所选日期（或当前范围）的详细任务列表
            VStack(alignment: .leading, spacing: 0) {
                HStack(spacing: 8) {
                    Text(activeDay.map { dayHeading($0, today: today) } ?? L("日程明细", "Scheduled Finishes"))
                        .font(Theme.rounded(15, .semibold))
                    Text("\(detailEntries.count)")
                        .font(Theme.rounded(12.5, .medium).monospacedDigit()).foregroundStyle(Theme.secondary)
                    Spacer()
                    if activeDay != nil {
                        Button(L("显示全部日期", "Show All Dates")) { selectedDay = nil }
                            .buttonStyle(.plain).font(Theme.rounded(12, .medium)).foregroundStyle(Theme.cyan)
                    } else if laterCount > 0 {
                        Button(L("还有 \(laterCount) 项更晚 · 切到时间轴查看", "\(laterCount) later · View in Timeline")) {
                            mode = .timeline
                            horizon = .all
                        }
                        .buttonStyle(.plain).font(Theme.rounded(12, .medium)).foregroundStyle(Theme.cyan)
                    }
                }
                .padding(.bottom, 10)

                if detailEntries.isEmpty {
                    Text(L("这一天没有预计完成的任务", "No jobs estimated to finish on this day"))
                        .font(Theme.rounded(12.5)).foregroundStyle(Theme.secondary)
                        .frame(maxWidth: .infinity).padding(.vertical, 28)
                } else {
                    ForEach(detailEntries) { entry in
                        Rectangle().fill(Theme.hairline).frame(height: 1)
                        dayDetailRow(entry, now: now)
                    }
                }
            }
            .padding(18)
            .background(Theme.card, in: RoundedRectangle(cornerRadius: 16, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 16, style: .continuous).strokeBorder(Theme.cardBorder, lineWidth: 1))
            .shadow(color: Theme.cardShadow, radius: 8, y: 2)
        }
    }

    private func calendarCell(day: Date, today: Date, items: [Entry], selected: Bool) -> some View {
        let cal = Calendar.current
        let label = String(format: "%d/%d", cal.component(.month, from: day), cal.component(.day, from: day))
        let maxChips = calendarDaysCount == 7 ? 3 : 2
        return Button {
            selectedDay = selected ? nil : day
        } label: {
            VStack(alignment: .leading, spacing: 5) {
                HStack(spacing: 4) {
                    Text(label)
                        .font(Theme.rounded(11.5, day == today ? .bold : .semibold).monospacedDigit())
                        .foregroundStyle(day == today ? Theme.mint : (items.isEmpty ? Theme.tertiary : Theme.text))
                    Spacer(minLength: 2)
                    if !items.isEmpty {
                        Text("\(items.count)")
                            .font(Theme.rounded(10, .semibold).monospacedDigit())
                            .foregroundStyle(items.contains { $0.overrun != nil } ? Theme.coral : Theme.mint)
                            .padding(.horizontal, 5).padding(.vertical, 1)
                            .background((items.contains { $0.overrun != nil } ? Theme.coral : Theme.mint).opacity(0.14), in: Capsule())
                    }
                }
                ForEach(items.prefix(maxChips)) { item in
                    let tint: Color = item.overrun != nil ? Theme.coral : (item.isTimeLimitOnly ? Theme.secondary : Theme.mint)
                    HStack(spacing: 4) {
                        Circle().fill(tint).frame(width: 4.5, height: 4.5)
                        Text(shortClock(item.finish))
                            .font(Theme.mono(9.5, .medium)).foregroundStyle(tint)
                        Text(item.job.name)
                            .font(Theme.rounded(10, .medium)).foregroundStyle(Theme.text)
                            .lineLimit(1).truncationMode(.tail)
                    }
                    .padding(.horizontal, 5).padding(.vertical, 2.5)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(tint.opacity(item.isTimeLimitOnly ? 0.08 : 0.13), in: RoundedRectangle(cornerRadius: 5))
                }
                if items.count > maxChips {
                    Text(L("+\(items.count - maxChips) 项", "+\(items.count - maxChips) more"))
                        .font(Theme.rounded(9.5, .medium)).foregroundStyle(Theme.tertiary)
                }
                Spacer(minLength: 0)
            }
            .padding(8)
            .frame(maxWidth: .infinity, minHeight: calendarDaysCount == 7 ? 112 : 84, alignment: .topLeading)
            .background(selected ? Theme.mint.opacity(0.11) : Theme.surface, in: RoundedRectangle(cornerRadius: 10, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous)
                .strokeBorder(selected ? Theme.mint : (day == today ? Theme.mint.opacity(0.35) : Theme.hairline),
                              lineWidth: selected ? 1.5 : 0.75))
            .contentShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
        }
        .buttonStyle(.plain)
    }

    private func dayDetailRow(_ entry: Entry, now: Date) -> some View {
        Button {
            onOpen(entry.host, entry.job)
        } label: {
            HStack(spacing: 12) {
                Text(localTimeLabel(entry.finish, now: now))
                    .font(Theme.mono(12, .semibold))
                    .foregroundStyle(entry.overrun != nil ? Theme.coral : (entry.isTimeLimitOnly ? Theme.secondary : Theme.mint))
                    .frame(width: 96, alignment: .leading)
                Group {
                    if entry.starred {
                        Image(systemName: "star.fill").font(.system(size: 10)).foregroundStyle(Theme.amber)
                    } else {
                        Circle().fill(entry.isTimeLimitOnly ? Theme.tertiary : (entry.overrun != nil ? Theme.coral : Theme.mint))
                            .frame(width: 5.5, height: 5.5)
                    }
                }
                .frame(width: 14, alignment: .center)
                VStack(alignment: .leading, spacing: 2) {
                    Text(entry.job.name).font(Theme.rounded(13, .semibold)).foregroundStyle(Theme.text).lineLimit(1)
                    if let summary = entry.job.app?.summary, !summary.isEmpty {
                        Text(summary)
                            .font(Theme.rounded(11).monospacedDigit()).foregroundStyle(Theme.secondary).lineLimit(1)
                    } else if entry.isTimeLimitOnly {
                        Text(L("按调度时限推算的最晚结束时间", "Latest end from scheduler time limit"))
                            .font(Theme.rounded(11)).foregroundStyle(Theme.tertiary).lineLimit(1)
                    }
                }
                Spacer(minLength: 8)
                Text(entry.host.displayName)
                    .font(Theme.rounded(11, .medium)).foregroundStyle(Theme.cyan)
                    .padding(.horizontal, 7).padding(.vertical, 2)
                    .background(Theme.cyan.opacity(0.12), in: Capsule())
                if let p = entry.job.progress {
                    HStack(spacing: 6) {
                        SlimBar(fraction: min(1, max(0, p)), height: 5).frame(width: 72)
                        Text(Format.percent(p)).font(Theme.rounded(11.5, .semibold).monospacedDigit()).foregroundStyle(Theme.mint)
                    }
                    .frame(width: 118, alignment: .trailing)
                }
                if let extra = entry.overrun {
                    Text(L("超限约 ", "Over ") + Format.shortDuration(extra))
                        .font(Theme.rounded(11, .semibold).monospacedDigit()).foregroundStyle(Theme.coral)
                        .padding(.horizontal, 7).padding(.vertical, 2)
                        .background(Theme.coral.opacity(0.14), in: Capsule())
                } else {
                    Text(L("还需 ", "in ") + Format.shortDuration(entry.remaining))
                        .font(Theme.rounded(11.5, .medium).monospacedDigit()).foregroundStyle(Theme.secondary)
                        .frame(width: 84, alignment: .trailing)
                }
                Image(systemName: "chevron.right").font(.system(size: 10, weight: .semibold)).foregroundStyle(Theme.tertiary)
            }
            .padding(.vertical, 10)
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }

    // MARK: - 辅助

    private func emptyScheduleView(laterCount: Int) -> some View {
        VStack(spacing: 10) {
            PetView(mood: .idle, size: 36)
            Text(laterCount > 0
                 ? L("当前时间范围内没有预计完成的任务", "No jobs finishing within this range")
                 : L("暂无带真实进度速度的任务", "No jobs with reliable speed-based estimates"))
                .font(Theme.rounded(13.5, .medium)).foregroundStyle(Theme.secondary)
            Text(L("识别到 NEP / GPUMD / VASP / LAMMPS 或自定义规则的目标步数后，会自动推算完成时刻。",
                   "Jobs with recognized target steps (NEP / GPUMD / VASP / LAMMPS or custom rules) appear here automatically."))
                .font(Theme.rounded(11.5)).foregroundStyle(Theme.tertiary)
                .multilineTextAlignment(.center).frame(maxWidth: 420)
            HStack(spacing: 10) {
                if laterCount > 0 {
                    Button(L("查看全部 \(laterCount) 项", "Show All \(laterCount)")) { horizon = .all }
                        .buttonStyle(.borderedProminent).controlSize(.small)
                }
                if !includeTimeLimits {
                    Button(L("叠加显示无进度时限", "Show Time-Limit Ceilings")) { includeTimeLimits = true }
                        .buttonStyle(.bordered).controlSize(.small)
                }
            }
            .padding(.top, 4)
        }
        .frame(maxWidth: .infinity).padding(.vertical, 48)
    }

    private func legendDot(_ color: Color, _ text: String) -> some View {
        HStack(spacing: 5) {
            Circle().fill(color).frame(width: 6, height: 6)
            Text(text).font(Theme.rounded(10.5)).foregroundStyle(Theme.tertiary)
        }
    }

    private struct TimeTick {
        let fraction: Double
        let label: String
    }

    private func makeTicks(now: Date, span: TimeInterval) -> [TimeTick] {
        var ticks = [TimeTick(fraction: 0, label: L("现在", "Now"))]
        let steps = 4
        for i in 1...steps {
            let frac = Double(i) / Double(steps)
            let d = now.addingTimeInterval(span * frac)
            ticks.append(TimeTick(fraction: frac, label: span <= 86_400 ? shortClock(d) : shortDateClock(d, now: now)))
        }
        return ticks
    }

    private func shortClock(_ date: Date) -> String {
        let c = Calendar.current.dateComponents([.hour, .minute], from: date)
        return String(format: "%02d:%02d", c.hour ?? 0, c.minute ?? 0)
    }

    private func shortDateClock(_ date: Date, now: Date) -> String {
        let cal = Calendar.current
        if cal.isDate(date, inSameDayAs: now) { return L("今天 ", "Today ") + shortClock(date) }
        if let tomorrow = cal.date(byAdding: .day, value: 1, to: now), cal.isDate(date, inSameDayAs: tomorrow) {
            return L("明天 ", "Tmrw ") + shortClock(date)
        }
        let c = cal.dateComponents([.month, .day, .hour], from: date)
        return String(format: "%02d/%02d %02d:00", c.month ?? 0, c.day ?? 0, c.hour ?? 0)
    }

    private func localTimeLabel(_ date: Date, now: Date) -> String {
        let cal = Calendar.current
        if cal.isDate(date, inSameDayAs: now) { return L("今天 ", "Today ") + shortClock(date) }
        if let tomorrow = cal.date(byAdding: .day, value: 1, to: now), cal.isDate(date, inSameDayAs: tomorrow) {
            return L("明天 ", "Tmrw ") + shortClock(date)
        }
        let c = cal.dateComponents([.month, .day, .hour, .minute], from: date)
        return String(format: "%02d/%02d %02d:%02d", c.month ?? 0, c.day ?? 0, c.hour ?? 0, c.minute ?? 0)
    }

    private func dayHeading(_ day: Date, today: Date) -> String {
        let cal = Calendar.current
        let md = String(format: "%d/%d", cal.component(.month, from: day), cal.component(.day, from: day))
        if cal.isDate(day, inSameDayAs: today) { return L("今天（\(md)）预计完成", "Due Today (\(md))") }
        return L("\(md) 预计完成", "Due on \(md)")
    }

    private func rowHelp(_ entry: Entry, now: Date) -> String {
        var lines = ["\(entry.job.name) · \(entry.host.displayName)"]
        lines.append(L("预计完成：", "Estimated finish: ") + localTimeLabel(entry.finish, now: now)
                     + "（" + L("还需 ", "in ") + Format.shortDuration(entry.remaining) + "）")
        if let extra = entry.overrun {
            lines.append(L("⚠ 按当前速度预计超出时限约 ", "⚠ Projected to exceed time limit by ") + Format.shortDuration(extra))
        }
        return lines.joined(separator: "\n")
    }
}
