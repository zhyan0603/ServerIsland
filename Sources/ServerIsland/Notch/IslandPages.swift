import AppKit
import SwiftUI

/// 展开面板里的二级页面。
enum IslandPage: Hashable {
    case list
    case job(host: UUID, job: String)
    case history(host: UUID)
    case picker(host: UUID)
    case jobs
    case partitions(host: UUID)
    case costs
}

// MARK: - 通用

/// 预览渲染（ImageRenderer）画不出 ScrollView 的内容，预览时换成普通布局。
enum IslandPreview { static var active = false }

struct MaybeScroll<Content: View>: View {
    @Environment(\.inWorkbench) private var inWorkbench
    var showsIndicators = true
    var workbenchGutter = true
    @ViewBuilder var content: Content
    var body: some View {
        if IslandPreview.active {
            VStack(spacing: 0) { content; Spacer(minLength: 0) }
        } else if inWorkbench && workbenchGutter {
            // 工作台右边距 26pt，仅把滚动区域扩展到留白里，保持正文与标题对齐。
            GeometryReader { bounds in
                ScrollView {
                    content
                        .frame(width: bounds.size.width)
                        .frame(maxWidth: .infinity, alignment: .leading)
                }
                .frame(width: bounds.size.width + WorkbenchView.scrollGutter)
            }
        } else {
            ScrollView(.vertical, showsIndicators: showsIndicators) { content }
        }
    }
}

struct PageHeader<Trailing: View>: View {
    @Environment(\.inWorkbench) private var inWorkbench
    var title: String
    var subtitle: String
    var onBack: () -> Void
    @ViewBuilder var trailing: Trailing

    var body: some View {
        HStack(spacing: 10) {
            if !inWorkbench {
                IslandIconButton(systemName: "chevron.left", help: L("返回", "Back"), action: onBack)
            }
            VStack(alignment: .leading, spacing: 1) {
                if !inWorkbench {
                    Text(title)
                        .font(Theme.rounded(13.5, .semibold))
                        .foregroundStyle(Theme.text)
                        .lineLimit(1).truncationMode(.middle)
                }
                Text(subtitle)
                    .font(Theme.rounded(inWorkbench ? 12 : 10.5))
                    .foregroundStyle(inWorkbench ? Theme.secondary : Theme.tertiary)
                    .lineLimit(1).truncationMode(.middle)
            }
            Spacer(minLength: 8)
            trailing
        }
        .frame(height: inWorkbench ? 28 : 30)
    }
}

/// 按住一段时间才会触发的按钮（防误触）。
struct HoldToConfirmButton: View {
    var title: String
    var tint: Color
    var duration: Double = 1.5
    var action: () -> Void
    @State private var progress: CGFloat = 0
    @State private var pressing = false

    var body: some View {
        ZStack(alignment: .leading) {
            Capsule().fill(tint.opacity(0.12))
            GeometryReader { geo in
                Capsule().fill(tint.opacity(0.35)).frame(width: geo.size.width * progress)
            }
            HStack(spacing: 6) {
                Image(systemName: "hand.tap.fill").font(.system(size: 10, weight: .semibold))
                Text(pressing ? L("继续按住…", "Keep holding…") : title).font(Theme.rounded(11, .semibold))
            }
            .foregroundStyle(tint)
            .frame(maxWidth: .infinity)
        }
        .frame(width: 190, height: 28)
        .contentShape(Capsule())
        .onLongPressGesture(minimumDuration: duration, maximumDistance: 30) {
            progress = 0
            action()
        } onPressingChanged: { down in
            pressing = down
            if down {
                withAnimation(.linear(duration: duration)) { progress = 1 }
            } else {
                withAnimation(.easeOut(duration: 0.2)) { progress = 0 }
            }
        }
        .help(L("为防止误触，需要按住 ", "To avoid accidents, hold for ") + String(format: "%.1f", duration) + L(" 秒", " s"))
    }
}

struct SmallIconButton: View {
    var systemName: String
    var help: String
    var tint: Color = Theme.tertiary
    var action: () -> Void
    @State private var hovering = false

    var body: some View {
        Button(action: action) {
            Image(systemName: systemName)
                .font(.system(size: 10, weight: .semibold))
                .foregroundStyle(hovering ? Theme.text : tint)
                .frame(width: 20, height: 20)
                .background(Circle().fill(hovering ? Theme.surfaceStrong : Color.clear))
        }
        .buttonStyle(.plain)
        .onHover { hovering = $0 }
        .help(help)
    }
}

// MARK: - 任务详情

struct JobDetailPage: View {
    @Environment(\.inWorkbench) private var inWorkbench
    var host: HostConfig
    var job: RemoteJob
    var sampledAt: Date?
    var stillListed: Bool
    @ObservedObject var engine: MonitorEngine
    var onBack: () -> Void
    var openSettings: () -> Void
    /// 预览渲染用：直接给定详情，不连接服务器。
    var preloaded: JobDetail?
    var previewStage: CancelStage?
    var onOpenElement: (RemoteJob) -> Void = { _ in }
    /// 预览渲染用：直接给定曲线。
    var preloadedCurves: [AppCurve] = []
    var previewExpandedChart: Int?

    enum CancelStage: Equatable {
        case idle
        case confirm(force: Bool)
        case running
        case result(CancelOutcome, wasTerm: Bool)
    }

    @State private var detail: JobDetail?
    @State private var loadingCount = 0
    @State private var showStderr = false
    @State private var stage: CancelStage = .idle
    @State private var expandedChart: Int?
    @State private var curves: [AppCurve] = []

    private var isLoading: Bool {
        loadingCount > 0 || engine.snapshots[host.id]?.isRefreshing == true
    }

    private var liveJob: RemoteJob {
        let snap = engine.snapshots[host.id]
        return snap?.jobs.first { $0.id == job.id }
            ?? snap?.jobs.compactMap(\.array).flatMap(\.running).first { $0.id == job.id }
            ?? job
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            PageHeader(title: job.name,
                       subtitle: "\(host.displayName) · " + (job.array != nil ? L("数组作业 #\(job.id)", "Job array #\(job.id)")
                                                                : job.source == .slurm ? L("作业 #\(job.id)", "Job #\(job.id)")
                                                                : job.source == .process ? "PID \(job.id)" : L("进度文件", "Progress file"))
                           + (stillListed ? "" : L(" · 已不在列表中", " · no longer listed")),
                       onBack: onBack) {
                HStack(spacing: 6) {
                    // 数组里的单个元素不能单独关注（关注的是整个数组）
                    if job.array != nil || job.arrayJobID == nil {
                        let starred = engine.isStarred(host.id, job.id)
                        IslandIconButton(systemName: starred ? "star.fill" : "star",
                                         help: starred ? L("取消关注", "Unstar") : L("关注：排在前面，可以只提醒关注的任务", "Star: keep it on top; alerts can be limited to starred jobs"),
                                         active: starred, activeTint: Theme.amber) {
                            engine.toggleStar(hostID: host.id, job: job)
                        }
                    }
                    if job.source != .progressFile {
                        CopyButton(value: job.id, help: job.source == .process ? L("复制 PID", "Copy PID") : L("复制作业号", "Copy job ID"),
                                   label: job.source == .process ? "PID" : L("作业号", "Job ID"))
                    }
                    CopyButton(value: DebugContext.format(host: host, job: job, detail: detail),
                               help: L("复制排障上下文（作业信息、软件进度与日志末尾），可直接粘贴给 AI 排查",
                                       "Copy diagnostics (job info, solver progress, and log tail) to paste into an AI assistant"),
                               label: L("给 AI", "For AI"), icon: "sparkles")
                    stateChip
                    IslandIconButton(systemName: "arrow.clockwise",
                                     help: L("刷新任务状态、详情与曲线", "Refresh job status, details & curves"),
                                     spinning: isLoading) {
                        Task { await refreshNow() }
                    }
                }
            }
            if let a = job.array {
                if let c = costText {
                    Label(c, systemImage: Billing.symbol(engine.store.settings.currency))
                        .font(Theme.rounded(10.5)).foregroundStyle(Theme.secondary)
                }
                ArrayOverview(job: job, array: a, onOpen: onOpenElement)
            } else {
                if IslandPreview.active {
                    fields
                } else {
                    MaybeScroll { fields }
                        .frame(maxHeight: curves.isEmpty ? 196 : 148)
                }
                let selected = expandedChart.flatMap { curves.indices.contains($0) ? $0 : nil }
                if !curves.isEmpty {
                    HStack(spacing: 8) {
                        ForEach(Array(curves.enumerated()), id: \.offset) { index, curve in
                            if selected == nil || selected == index {
                                CurveChart(curve: curve, compact: curves.count > 1 && selected == nil, enlarged: selected != nil) {
                                    expandedChart = selected == nil ? index : nil
                                }
                            }
                        }
                    }
                    .frame(height: selected == nil ? 104 : nil)
                    .frame(maxHeight: selected == nil ? 104 : .infinity)
                }
                if selected == nil { logBox }
            }
            dangerZone.frame(height: 30)
        }
        .onAppear {
            if let preloaded { detail = preloaded }
            if let previewStage { stage = previewStage }
            if !preloadedCurves.isEmpty { curves = preloadedCurves; expandedChart = previewExpandedChart }
        }
        .onChange(of: job.app?.dir) { _, dir in
            guard preloaded == nil, job.array == nil, dir != nil else { return }
            Task { await loadCurves() }
        }
        .task(id: job.id) {
            guard preloaded == nil, job.array == nil else { return }
            // 打开期间每 4 秒刷新一次日志末尾；曲线（增量）每 20 秒一次。离开页面自动停止。
            var tick = 0
            while !Task.isCancelled {
                await load()
                if tick % 5 == 0 {
                    await loadCurves()
                }
                tick += 1
                try? await Task.sleep(for: .seconds(4))
            }
        }
    }

    private func refreshNow() async {
        guard preloaded == nil else { return }
        // 同时刷新该服务器快照（更新进度、Loss、状态、费用与数组元素）以及详情日志与曲线。
        engine.refresh(host.id)
        guard job.array == nil else { return }
        await load()
        await loadCurves()
    }

    private func load() async {
        loadingCount += 1
        defer { loadingCount = max(0, loadingCount - 1) }
        let d = await engine.fetchDetail(host: host, job: liveJob)
        if detail != d { detail = d }
    }

    private func loadCurves() async {
        guard let app = liveJob.app, !AppCurves.sources(for: app).isEmpty else { return }
        loadingCount += 1
        defer { loadingCount = max(0, loadingCount - 1) }
        let c = await engine.fetchCurves(host: host, app: app)
        if c != curves { curves = c }
    }

    private var stateChip: some View {
        let c = Theme.color(for: job.state)
        return Text(job.state.label)
            .font(Theme.rounded(10, .bold))
            .foregroundStyle(c)
            .padding(.horizontal, 7).padding(.vertical, 2.5)
            .background(Capsule().fill(c.opacity(0.15)))
    }

    /// 计算软件（NEP / GPUMD）识别到的信息，排在服务器字段前面。
    private var appFields: [(String, String)] {
        if job.state == .pending, let r = PendingReason.explain(job.reason) {
            return [(L("排队原因", "Pending reason"), r.short + "：" + r.long.replacingOccurrences(of: "\n", with: " "))]
        }
        guard let a = job.app else { return [] }
        var f: [(String, String)] = [(L("软件", "Software"), a.title)]
        if a.isTraining { f.removeAll() }
        if !a.isTraining, let c = a.current {
            var p = AppProgress.compact(c) + (a.total.map { " / " + AppProgress.compact($0) } ?? "") + " " + a.unit
            if let fr = a.fraction { p += "（\(Format.percent(fr))）" }
            if !a.hasTarget {
                switch a.kind {
                case .gpumd: p += L("，run.in 无 run 步数", ", no run steps in run.in")
                case .nep, .gnep, .wpt: p += L("，未设目标按默认值", ", default target")
                case .vasp: p += a.vaspMode == .relax ? L("（收敛前不知道总步数）", " (total unknown until converged)") : ""
                case .torchnep, .mace, .hyff: p += L("，没读到总 epoch", ", total epochs unknown")
                case .deepmd: p += L("，没读到总步数", ", total steps unknown")
                case .lammps, .custom: break
                }
            }
            f.append((L("进度", "Progress"), p))
        }
        if !a.isTraining, a.eta == nil, let r = a.rate { f.append((L("速度", "Speed"), AppProgress.compact(r) + L(" \(a.unit)/秒", " \(a.unit)/s"))) }

        if let u = a.updatedAt { f.append((L("输出更新", "Last output"), Format.relative(u))) }
        if let m = a.endMarker {
            f.append((L("结束标记", "End marker"), m ? L("已正常结束", "finished normally") : L("还没有出现", "not yet")))
        }
        if let n = a.neighbor {
            f.append((L("近邻", "Neighbors"), L("径向 \(n.radialActual)/\(n.radialMax) · 角向 \(n.angularActual)/\(n.angularMax)",
                                                  "radial \(n.radialActual)/\(n.radialMax) · angular \(n.angularActual)/\(n.angularMax)")))
        }
        if !a.losses.isEmpty && (!a.isTraining || a.losses.count > 4) {
            f.append(("Loss", a.losses.filter { !["L1", "L2"].contains($0.label) }
                .map { "\($0.label) \(AppProgress.sci($0.value))" }.joined(separator: " · ")))
        }
        f.append((L("工作目录", "Directory"), a.dir))
        return f
    }

    /// 费用（打开计费、填了单价、知道分到的资源时）："¥12.40 · ¥4.00/小时 · 4 卡 × ¥1.00/卡时"。
    private var costText: String? {
        guard let c = engine.liveCost(host, job) else { return nil }
        let cur = engine.store.settings.currency
        var parts = [L("约 ", "≈ ") + Billing.money(c.spent, currency: cur)]
        if c.perHour > 0 { parts.append(Billing.money(c.perHour, currency: cur) + L("/小时", "/h")) }
        if !c.detail.isEmpty { parts.append(c.detail) }
        return parts.joined(separator: " · ")
    }

    private var fields: some View {
        var all = appFields
        // 费用整行显示（见下面的 long），不会因为字段太多被截掉
        if let c = costText { all.insert((L("费用", "Cost"), c), at: 0) }
        for kv in detail?.fields ?? [] where !all.contains(where: { $0.0 == kv.0 }) { all.append(kv) }
        let long = Set([L("命令", "Command"), L("工作目录", "Directory"), L("资源", "Resources"), L("节点", "Nodes"), "Loss", L("费用", "Cost"),
                        L("近邻", "Neighbors"), L("进度", "Progress"), L("排队原因", "Pending reason")])
        let brief = IslandPreview.active && job.app?.isTraining == true
        let short = all.filter { !long.contains($0.0) }.prefix(brief ? 2 : (job.app == nil ? 8 : 10))
        let wide = all.filter { !brief && long.contains($0.0) }
        return VStack(alignment: .leading, spacing: 5) {
            if let app = job.app, app.isTraining {
                trainingHeader(app)
            } else if let app = job.app, let eta = app.eta, let speed = app.rate, let progress = app.fraction {
                HStack {
                    detailMetric(L("进度", "Progress"), Format.percent(progress), Theme.mint)
                    detailMetric(L("速度", "Speed"), AppProgress.compact(speed) + " \(app.unit)/s", Theme.text)
                    detailMetric(L("预计剩余", "ETA"), Format.duration(eta), job.overrunSamples >= 3 ? Theme.amber : Theme.text)
                }.padding(.bottom, 4)
            }
            if let err = detail?.error {
                Label(err, systemImage: "exclamationmark.triangle.fill")
                    .font(Theme.rounded(11)).foregroundStyle(Theme.amber)
            } else if detail == nil {
                HStack(spacing: 6) {
                    ProgressView().controlSize(.mini).scaleEffect(0.7)
                    Text(L("正在从服务器读取…", "Loading from server…")).font(Theme.rounded(11)).foregroundStyle(Theme.tertiary)
                }
            }
            LazyVGrid(columns: [GridItem(.flexible(), spacing: 14), GridItem(.flexible(), spacing: 14)],
                      alignment: .leading, spacing: 5) {
                ForEach(Array(short.enumerated()), id: \.offset) { _, kv in fieldRow(kv.0, kv.1) }
            }
            ForEach(Array(wide.enumerated()), id: \.offset) { _, kv in fieldRow(kv.0, kv.1) }
        }
        .padding(10)
        .frame(maxWidth: .infinity, alignment: .leading)
        .background(RoundedRectangle(cornerRadius: 12, style: .continuous).fill(Theme.card))
    }

    private func trainingHeader(_ app: AppProgress) -> some View {
        let metrics = app.losses.filter { !["L1", "L2"].contains($0.label) }.prefix(4)
        return VStack(spacing: 6) {
            HStack(spacing: 10) {
                Text(app.title).foregroundStyle(Theme.text)
                Text(app.trainingPosition).foregroundStyle(Theme.cyan)
                Spacer(minLength: 0)
                if let fraction = app.fraction {
                    Text((app.hasTarget ? "" : "≈ ") + Format.percent(fraction)).foregroundStyle(Theme.mint)
                }
            }.font(Theme.rounded(12, .semibold).monospacedDigit()).lineLimit(1).minimumScaleFactor(0.8)
            if let fraction = app.fraction {
                SlimBar(fraction: fraction, fill: AnyShapeStyle(Theme.progress), height: 4)
            }
            if !metrics.isEmpty {
                HStack(spacing: 6) {
                    ForEach(Array(metrics.enumerated()), id: \.offset) { i, metric in
                        detailMetric(metric.label, AppProgress.sci(metric.value), i == 0 ? Theme.mint : Theme.text)
                    }
                }
            }
            if let speed = app.speedLabel {
                HStack {
                    Text(L("速度 ", "Speed ") + speed)
                    Spacer()
                    if let eta = app.eta, app.hasTarget {
                        Text(L("预计剩余 ", "ETA ") + Format.duration(eta))
                            .foregroundStyle(job.overrunSamples >= 3 ? Theme.amber : Theme.secondary)
                    }
                }.font(Theme.rounded(10).monospacedDigit()).foregroundStyle(Theme.secondary)
            }
        }
    }

    private func detailMetric(_ label: String, _ value: String, _ tint: Color) -> some View {
        VStack(spacing: 2) {
            Text(value).font(Theme.rounded(15, .semibold).monospacedDigit()).foregroundStyle(tint)
            Text(label).font(Theme.rounded(10)).foregroundStyle(Theme.secondary)
        }.frame(maxWidth: .infinity)
    }

    private func fieldRow(_ k: String, _ v: String) -> some View {
        HStack(spacing: 8) {
            Text(k).font(Theme.rounded(10, .medium)).foregroundStyle(Theme.tertiary)
                .frame(width: 58, alignment: .leading)
            Text(v).font(Theme.mono(10.5)).foregroundStyle(Theme.secondary)
                .lineLimit(1).truncationMode(.middle)
                .textSelection(.enabled)
                .help(v)
            if [L("工作目录", "Directory"), L("命令", "Command"), L("节点", "Nodes")].contains(k) {
                CopyButton(value: v, help: L("复制", "Copy ") + k)
            }
        }
    }

    private var currentLog: JobDetail.LogTail? {
        showStderr ? detail?.stderr : detail?.stdout
    }

    private var logBox: some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 6) {
                Text(L("日志末尾", "Log tail")).font(Theme.rounded(10.5, .semibold)).foregroundStyle(Theme.secondary)
                if detail?.stderr != nil {
                    segment("stdout", on: !showStderr) { showStderr = false }
                    segment("stderr", on: showStderr) { showStderr = true }
                }
                if let path = currentLog?.path {
                    Text(path).font(Theme.mono(9.5)).foregroundStyle(Theme.tertiary)
                        .lineLimit(1).truncationMode(.head).help(path)
                    CopyButton(value: path, help: L("复制日志路径", "Copy log path"))
                    CopyButton(value: "ssh \(host.alias) " + SSHRunner.shellQuote("tail -f " + SSHRunner.shellQuote(path)),
                               help: L("复制一条可以在本机终端里实时查看日志的命令", "Copy a command to follow this log from your terminal"), label: "tail -f")
                }
                Spacer(minLength: 0)
                if let dir = detail?.fields.first(where: { $0.0 == L("工作目录", "Directory") })?.1 {
                    SmallIconButton(systemName: "terminal", help: L("在终端中打开（ssh 到工作目录）", "Open in Terminal (ssh to the directory)")) {
                        SSHRunner.openShellInTerminal(host: host, directory: dir)
                    }
                }
            }
            GeometryReader { geo in
            ScrollViewReader { proxy in
                MaybeScroll(workbenchGutter: false) {
                    VStack(alignment: .leading, spacing: 1) {
                        if let log = currentLog, !log.lines.isEmpty {
                            ForEach(Array(log.lines.enumerated()), id: \.offset) { i, line in
                                Text(line.isEmpty ? " " : line)
                                    .font(Theme.mono(10))
                                    .foregroundStyle(Self.tint(line))
                                    .frame(maxWidth: .infinity, alignment: .leading)
                                    .id(i)
                            }
                        } else {
                            Text(currentLog?.note ?? (detail == nil ? "" : L("（日志为空）", "(empty log)")))
                                .font(Theme.rounded(10.5)).foregroundStyle(Theme.tertiary)
                                .frame(maxWidth: .infinity, alignment: .leading)
                        }
                    }
                    .textSelection(.enabled)
                    .padding(8)
                    .padding(.trailing, inWorkbench ? 12 : 0)
                }
                .onChange(of: currentLog?.lines.count ?? 0) { _, n in
                    if n > 0 { proxy.scrollTo(n - 1, anchor: .bottom) }
                }
                .onChange(of: showStderr) { _, _ in
                    if let n = currentLog?.lines.count, n > 0 { proxy.scrollTo(n - 1, anchor: .bottom) }
                }
            }
            .frame(width: geo.size.width, height: geo.size.height, alignment: .bottom)
            .clipped()
            }
            .background(RoundedRectangle(cornerRadius: 10, style: .continuous).fill(Theme.surface))
            .overlay(RoundedRectangle(cornerRadius: 10, style: .continuous).strokeBorder(Theme.hairline, lineWidth: 0.5))
        }
    }

    private func segment(_ title: String, on: Bool, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(title).font(Theme.mono(9.5, .semibold))
                .foregroundStyle(on ? Theme.text : Theme.tertiary)
                .padding(.horizontal, 6).padding(.vertical, 2)
                .background(Capsule().fill(on ? Theme.surfaceStrong : Color.clear))
        }
        .buttonStyle(.plain)
    }

    /// 报错行标红，便于一眼看到。
    static func tint(_ line: String) -> Color {
        let l = line.lowercased()
        if l.contains("error") || l.contains("traceback") || l.contains("exception") || l.contains("out of memory") || l.contains("killed") || l.contains("fatal") || l.contains("oom-kill") || l.contains("oom_kill") {
            return Theme.coral.opacity(0.9)
        }
        if l.contains("warn") { return Theme.amber.opacity(0.85) }
        if l.contains("general timing and accounting") || l.contains("total wall time:") || l.contains("finished successfully") { return Theme.mint }
        return Theme.secondary
    }

    // MARK: 取消

    private var cancellable: Bool { job.source != .progressFile && job.state.isActive && stillListed }

    private var cancelCommand: String {
        job.source == .slurm ? "\(host.kind.cancelCommand) \(job.id)" : "kill -TERM \(job.id)"
    }

    private var cancelTarget: String {
        if let a = job.array {
            return L("整个数组「\(job.name)」（运行 \(a.running.count) + 排队 \(a.pending) 个元素）",
                     "the whole array “\(job.name)” (\(a.running.count) running + \(a.pending) pending)")
        }
        return L("「\(job.name)」", "“\(job.name)”")
    }

    @ViewBuilder
    private var dangerZone: some View {
        if !cancellable {
            EmptyView()
        } else if !host.allowCancel {
            HStack(spacing: 6) {
                Image(systemName: "lock.fill").font(.system(size: 9.5))
                Text(L("如需在这里取消任务，请先在设置中为「\(host.displayName)」开启「允许取消任务」", "To cancel jobs here, enable “Allow Cancelling” for \(host.displayName) in Settings"))
                    .lineLimit(1)
                Button(L("打开设置", "Open Settings"), action: openSettings).buttonStyle(.link)
            }
            .font(Theme.rounded(10.5))
            .foregroundStyle(Theme.tertiary)
        } else {
            switch stage {
            case .idle:
                HStack {
                    Spacer()
                    HoldToConfirmButton(title: job.array != nil ? L("按住以取消整个数组", "Hold to cancel array")
                                            : job.source == .slurm ? L("按住以取消作业", "Hold to cancel job") : L("按住以终止进程", "Hold to stop process"),
                                        tint: Theme.coral) {
                        stage = .confirm(force: false)
                    }
                }
            case .confirm(let force):
                confirmRow(force: force)
            case .running:
                HStack(spacing: 6) {
                    Spacer()
                    ProgressView().controlSize(.mini).scaleEffect(0.7)
                    Text(L("正在执行…", "Running…")).font(Theme.rounded(11)).foregroundStyle(Theme.secondary)
                }
            case .result(let outcome, let wasTerm):
                HStack(spacing: 8) {
                    switch outcome {
                    case .done(let msg):
                        Label(msg, systemImage: "checkmark.circle.fill").foregroundStyle(Theme.mint)
                    case .aborted(let msg):
                        Label(L("没有执行：\(msg)", "Not executed: \(msg)"), systemImage: "exclamationmark.triangle.fill").foregroundStyle(Theme.amber)
                    }
                    Spacer()
                    if wasTerm, case .done = outcome, job.source == .process {
                        HoldToConfirmButton(title: L("仍未退出？按住强制结束", "Still running? Hold to force kill"), tint: Theme.coral, duration: 2) {
                            stage = .confirm(force: true)
                        }
                    }
                }
                .font(Theme.rounded(11))
            }
        }
    }

    private func confirmRow(force: Bool) -> some View {
        let cmd = force ? "kill -KILL \(job.id)" : cancelCommand
        return HStack(spacing: 10) {
            Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(Theme.coral)
            VStack(alignment: .leading, spacing: 1) {
                Text(force ? L("确定要在 \(host.displayName) 上强制结束\(cancelTarget)吗？", "Force-kill \(cancelTarget) on \(host.displayName)?")
                           : L("确定要在 \(host.displayName) 上取消\(cancelTarget)吗？", "Cancel \(cancelTarget) on \(host.displayName)?"))
                    .font(Theme.rounded(11, .semibold)).foregroundStyle(Theme.text).lineLimit(1)
                Text(L("将执行：\(cmd)　执行前会再次核对任务是否还是同一个", "Will run: \(cmd)  — the job is re-checked first")).font(Theme.mono(9.5)).foregroundStyle(Theme.tertiary)
                    .lineLimit(1)
            }
            Spacer(minLength: 6)
            PillButton(title: L("不了", "Never mind"), tint: Theme.secondary) { stage = .idle }
            Button {
                stage = .running
                Task {
                    let r = await engine.cancel(host: host, job: job, sampledAt: sampledAt, force: force)
                    stage = .result(r, wasTerm: !force)
                }
            } label: {
                Text(force ? L("确认强制结束", "Force Kill") : L("确认取消", "Cancel It"))
                    .font(Theme.rounded(10.5, .bold))
                    .foregroundStyle(.black)
                    .padding(.horizontal, 10).padding(.vertical, 4)
                    .background(Capsule().fill(Theme.coral))
            }
            .buttonStyle(.plain)
        }
    }
}

// MARK: - 历史记录

private struct HistoryItem: Identifiable {
    var host: HostConfig
    var entry: HistoryEntry
    var id: String { host.id.uuidString + "|" + entry.id }
}

// 工作台的跨机历史和单机历史共用列宽、状态和输出详情。
private func workbenchHistorySummary(_ entries: [HistoryEntry]) -> some View {
    let done = entries.filter { $0.jobState == .completed }.count
    let failed = entries.filter { [.failed, .timeout].contains($0.jobState) }.count
    let rate = done + failed == 0 ? "—" : Format.percent(Double(done) / Double(done + failed))
    let elapsed = entries.compactMap(\.elapsed)
    return HStack(spacing: 12) {
        workbenchMetric("checkmark.circle.fill", L("已完成", "Completed"), "\(done)", Theme.mint)
        workbenchMetric("xmark.circle.fill", L("失败 / 超时", "Failed / Timeout"), "\(failed)", Theme.coral)
        workbenchMetric("chart.pie.fill", L("成功率", "Success Rate"), rate, Theme.blue)
            .help(L("仅计入已完成、失败和超时的任务", "Includes completed, failed and timed-out jobs only"))
        workbenchMetric("clock.fill", L("累计用时", "Total Runtime"),
                        elapsed.isEmpty ? "—" : Format.duration(elapsed.reduce(0, +)), Theme.violet)
    }
}

private struct WorkbenchHistoryTable: View {
    let items: [HistoryItem]
    let source: String
    let currency: String
    let cost: (HistoryItem) -> Double?
    var selection: Binding<[String]>?
    @State private var expanded: Set<String> = []

    var body: some View {
        let costs = items.compactMap(cost)
        VStack(alignment: .leading, spacing: 0) {
            HStack(spacing: 10) {
                Text(L("历史记录", "History")).font(Theme.rounded(15.5, .semibold))
                Text("\(items.count)").font(Theme.rounded(13, .medium)).foregroundStyle(Theme.secondary)
                Spacer()
                if !costs.isEmpty {
                    Text(L("预估合计 ", "Est. total ") + Billing.money(costs.reduce(0, +), currency: currency))
                        .font(Theme.rounded(13, .semibold).monospacedDigit()).foregroundStyle(Theme.amber)
                        .help(L("仅汇总有计费记录的任务", "Only jobs with a recorded cost are included"))
                }
            }
            Text(source).font(Theme.rounded(12)).foregroundStyle(Theme.secondary)
                .padding(.top, 5).padding(.bottom, 12)
            HStack(spacing: 12) {
                Text(L("任务", "Job")).frame(maxWidth: .infinity, alignment: .leading)
                    .padding(.leading, selection == nil ? 0 : 28)
                Text(L("状态", "State")).frame(width: 94, alignment: .leading)
                Text(L("用时", "Runtime")).frame(width: 82, alignment: .trailing)
                if !costs.isEmpty { Text(L("预估费用", "Est. cost")).frame(width: 86, alignment: .trailing) }
                Text(L("结束时间", "Ended")).frame(width: 100, alignment: .trailing)
            }
            .font(Theme.rounded(12, .medium)).foregroundStyle(Theme.secondary).padding(.vertical, 8)
            if items.isEmpty {
                Text(L("暂无匹配的历史记录", "No matching history")).font(Theme.rounded(14))
                    .foregroundStyle(Theme.secondary).frame(maxWidth: .infinity).padding(.vertical, 44)
            }
            LazyVStack(spacing: 0) {
                ForEach(items) { item in
                    Rectangle().fill(Theme.hairline).frame(height: 1)
                    row(item, billing: !costs.isEmpty)
                }
            }
        }.workbenchPanel()
    }

    private func endTime(_ date: Date) -> String {
        let d = Calendar.current.dateComponents([.month, .day, .hour, .minute], from: date)
        return String(format: "%02d/%02d %02d:%02d", d.month ?? 0, d.day ?? 0, d.hour ?? 0, d.minute ?? 0)
    }

    private func row(_ item: HistoryItem, billing: Bool) -> some View {
        let e = item.entry
        let tint = e.state == HistoryEntry.endedUnknown ? Theme.secondary : Theme.color(for: e.jobState)
        return VStack(alignment: .leading, spacing: 5) {
            HStack(spacing: 12) {
                HStack(spacing: 8) {
                    if let selection {
                        let on = selection.wrappedValue.contains(item.id)
                        Button {
                            if on { selection.wrappedValue.removeAll { $0 == item.id } }
                            else { selection.wrappedValue = Array((selection.wrappedValue + [item.id]).suffix(2)) }
                        } label: {
                            Image(systemName: on ? "checkmark.square.fill" : "square")
                                .font(.system(size: 14)).foregroundStyle(on ? Theme.mint : Theme.tertiary)
                                .frame(width: 20, height: 24)
                        }.buttonStyle(.plain).help(L("选择两条记录对比", "Select two runs to compare"))
                    }
                    VStack(alignment: .leading, spacing: 4) {
                        Text(e.name).font(Theme.rounded(14, .semibold)).truncationMode(.middle).help(e.name)
                        HStack(spacing: 7) {
                            Text("#" + e.id).help(e.id)
                            if selection != nil {
                                Text(item.host.displayName).foregroundStyle(Theme.cyan)
                                    .truncationMode(.middle).help(item.host.displayName)
                            }
                            if let x = e.exitCode, !x.isEmpty, x != "0:0" { Text("exit " + x).foregroundStyle(Theme.coral) }
                        }.font(Theme.rounded(11.5, .medium)).foregroundStyle(Theme.secondary)
                    }
                }.frame(maxWidth: .infinity, alignment: .leading)
                Text(e.stateLabel).font(Theme.rounded(12, .medium)).foregroundStyle(tint)
                    .padding(.horizontal, 8).padding(.vertical, 4).background(tint.opacity(0.12), in: Capsule())
                    .frame(width: 94, alignment: .leading)
                Text(e.elapsed.map(Format.duration) ?? "—").frame(width: 82, alignment: .trailing)
                if billing {
                    Text(cost(item).map { Billing.money($0, currency: currency) } ?? "—")
                        .frame(width: 86, alignment: .trailing)
                }
                Text(endTime(e.endedAt))
                    .foregroundStyle(Theme.secondary).frame(width: 100, alignment: .trailing)
                    .help(e.endedAt.formatted(date: .abbreviated, time: .standard))
            }.font(Theme.rounded(12.5, .medium).monospacedDigit()).lineLimit(1)
            VStack(alignment: .leading, spacing: 5) {
                if let note = e.note { Text(note).font(Theme.rounded(12)).foregroundStyle(Theme.secondary) }
                if let result = e.result {
                    Text(result).font(Theme.rounded(12)).lineLimit(2).help(result).textSelection(.enabled)
                }
                if let dir = e.dir, !dir.isEmpty {
                    HStack(spacing: 7) {
                        Image(systemName: "folder").font(.system(size: 11))
                        Text(dir).font(Theme.mono(11.5)).lineLimit(1).truncationMode(.head).help(dir)
                        Spacer(minLength: 4)
                        CopyButton(value: dir, help: L("复制目录", "Copy directory"))
                        SmallIconButton(systemName: "terminal", help: L("在终端中打开目录", "Open directory in Terminal")) {
                            SSHRunner.openShellInTerminal(host: item.host, directory: dir)
                        }
                    }.foregroundStyle(Theme.secondary)
                }
                if let tail = e.errorTail, !tail.isEmpty {
                    HistoryErrorTailBox(tail: tail, expanded: expanded.contains(item.id),
                                        aiContext: DebugContext.format(host: item.host, entry: e)) {
                        if expanded.contains(item.id) { expanded.remove(item.id) } else { expanded.insert(item.id) }
                    }
                }
            }.padding(.leading, selection == nil ? 0 : 28)
        }.padding(.vertical, 10)
    }
}

struct HistoryPage: View {
    @Environment(\.inWorkbench) private var inWorkbench
    var host: HostConfig
    @ObservedObject var engine: MonitorEngine
    var onBack: () -> Void
    var preloaded: [HistoryEntry]?
    /// 预览渲染用：各任务的费用。
    var preloadedCosts: [String: Double]?
    @State private var entries: [HistoryEntry]?
    @State private var fromServer = false
    @State private var expandedErrors: Set<String> = []

    var body: some View {
        Group {
            if inWorkbench {
                if let entries {
                    VStack(spacing: 16) {
                        workbenchHistorySummary(entries)
                        MaybeScroll {
                            WorkbenchHistoryTable(items: entries.map { HistoryItem(host: host, entry: $0) },
                                                  source: host.displayName + " · " + sourceText,
                                                  currency: engine.store.settings.currency,
                                                  cost: { billing ? cost($0.entry) : nil })
                                .padding(.bottom, 10)
                        }
                    }
                } else {
                    ProgressView(sourceText).frame(maxWidth: .infinity, maxHeight: .infinity)
                }
            } else { compactHistory }
        }
        .onAppear { if let preloaded { entries = preloaded; fromServer = true } }
        .task {
            guard preloaded == nil else { return }
            let r = await engine.fetchHistory(host: host)
            fromServer = r.fromServer
            entries = r.entries
        }
    }

    private var compactHistory: some View {
        VStack(alignment: .leading, spacing: 10) {
            PageHeader(title: L("历史记录", "History"), subtitle: host.displayName + " · " + sourceText, onBack: onBack) {
                if let e = entries {
                    let failed = e.filter { [.failed, .timeout].contains($0.jobState) }.count
                    let done = e.filter { $0.jobState == .completed }.count
                    HStack(spacing: 8) {
                        Label("\(done)", systemImage: "checkmark").foregroundStyle(Theme.mint)
                        Label("\(failed)", systemImage: "xmark").foregroundStyle(failed > 0 ? Theme.coral : Theme.tertiary)
                        if billing {
                            let total = e.compactMap(cost).reduce(0, +)
                            Text(Billing.money(total, currency: engine.store.settings.currency))
                                .foregroundStyle(total > 0 ? Theme.amber : Theme.tertiary)
                                .help(L("列表里这些任务的估算费用合计", "Estimated total for the jobs listed"))
                        }
                    }
                    .font(Theme.rounded(11, .semibold))
                }
            }
            MaybeScroll(showsIndicators: false) {
                VStack(spacing: 4) {
                    if let entries {
                        if entries.isEmpty {
                            Text(L("还没有结束的任务", "No finished jobs yet")).font(Theme.rounded(11.5)).foregroundStyle(Theme.tertiary)
                                .frame(maxWidth: .infinity).padding(.top, 40)
                        }
                        ForEach(entries) { row($0) }
                    } else {
                        ProgressView().controlSize(.small).padding(.top, 40)
                    }
                }
            }
            .frame(maxHeight: .infinity)
        }
    }

    private var billing: Bool { engine.billingActive(host) }

    private func cost(_ e: HistoryEntry) -> Double? {
        if let preloadedCosts { return preloadedCosts[e.id] }
        return engine.costs.cost(host: host.id, id: e.id)
    }

    private var sourceText: String {
        guard entries != nil else { return L("读取中…", "Loading…") }
        return fromServer ? L("最近 24 小时来自 sacct，更早的是本机记录（保留 7 天）", "last 24 h from sacct, older from the local record (kept 7 days)")
            : L("本机记录（保留 7 天）", "local record (kept 7 days)")
    }

    private func row(_ e: HistoryEntry) -> some View {
        VStack(alignment: .leading, spacing: 3) {
            rowTop(e)
            if let result = e.result {
                Text(result).font(Theme.rounded(10).monospacedDigit()).foregroundStyle(Theme.secondary)
                    .lineLimit(2).help(result).textSelection(.enabled).padding(.leading, 29)
            }
            if let dir = e.dir, !dir.isEmpty {
                HStack(spacing: 6) {
                    Image(systemName: "folder").font(.system(size: 8.5)).foregroundStyle(Theme.tertiary)
                    Text(dir).font(Theme.mono(9.5)).foregroundStyle(Theme.tertiary)
                        .lineLimit(1).truncationMode(.head).help(dir)
                    Spacer(minLength: 6)
                    CopyButton(value: dir, help: L("复制目录", "Copy directory"))
                    SmallIconButton(systemName: "terminal", help: L("在终端中打开（ssh 到这个目录）", "Open in Terminal (ssh to this directory)")) {
                        SSHRunner.openShellInTerminal(host: host, directory: dir)
                    }
                }
                .padding(.leading, 30)
            }
            if let tail = e.errorTail, !tail.isEmpty {
                HistoryErrorTailBox(tail: tail, expanded: expandedErrors.contains(e.id),
                                    aiContext: DebugContext.format(host: host, entry: e)) {
                    withAnimation(.easeInOut(duration: 0.14)) {
                        if expandedErrors.contains(e.id) { expandedErrors.remove(e.id) }
                        else { expandedErrors.insert(e.id) }
                    }
                }
                .padding(.leading, 30)
            }
        }
        .padding(.horizontal, 10).padding(.vertical, 6)
        .background(RoundedRectangle(cornerRadius: 10, style: .continuous).fill(Theme.card))
    }

    private func rowTop(_ e: HistoryEntry) -> some View {
        let state = e.jobState
        let unknown = e.state == HistoryEntry.endedUnknown
        let c = unknown ? Theme.secondary : Theme.color(for: state)
        return HStack(spacing: 10) {
            Image(systemName: unknown ? "questionmark" : [.failed, .timeout].contains(state) ? "xmark" : state == .cancelled ? "minus" : "checkmark")
                .font(.system(size: 9, weight: .bold)).foregroundStyle(c)
                .frame(width: 20, height: 20).background(Circle().fill(c.opacity(0.15)))
            Text(e.name).font(Theme.rounded(12, .medium)).foregroundStyle(Theme.text).lineLimit(1)
            Text(e.id).font(Theme.mono(9.5)).foregroundStyle(Theme.tertiary)
            if let note = e.note { Text(note).font(Theme.rounded(9.5)).foregroundStyle(Theme.tertiary).lineLimit(1) }
            Spacer(minLength: 6)
            Text(e.stateLabel).font(Theme.rounded(10.5, .medium)).foregroundStyle(c)
            if let x = e.exitCode, !x.isEmpty, x != "0:0" {
                Text("exit \(x)").font(Theme.mono(9.5)).foregroundStyle(Theme.tertiary)
            }
            Text(e.elapsed.map(Format.duration) ?? "—").font(Theme.rounded(10.5).monospacedDigit())
                .foregroundStyle(Theme.secondary).frame(width: 64, alignment: .trailing)
            if billing {
                Text(cost(e).map { Billing.money($0, currency: engine.store.settings.currency) } ?? "—")
                    .font(Theme.rounded(10.5, .medium).monospacedDigit())
                    .foregroundStyle(cost(e) == nil ? Theme.tertiary : Theme.amber)
                    .frame(width: 62, alignment: .trailing)
                    .help(L("估算费用（按结束时的单价）", "Estimated cost (at the price when it ended)"))
            }
            Text(Format.relative(e.endedAt)).font(Theme.rounded(10.5)).foregroundStyle(Theme.tertiary)
                .frame(width: 58, alignment: .trailing)
                .help(e.endedAt.formatted(date: .abbreviated, time: .shortened))
        }
    }
}

// MARK: - 选择要监听的进程

struct ProcessPickerPage: View {
    var host: HostConfig
    @ObservedObject var engine: MonitorEngine
    @ObservedObject var store: ConfigStore
    var onBack: () -> Void
    @State private var procs: [RemoteJob]?

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            PageHeader(title: L("监听进程", "Watch a Process"), subtitle: host.displayName + L(" · 按 GPU 显存和 CPU 排序；监听的进程结束时一定会提醒", " · sorted by VRAM and CPU; watched processes always alert when they end"),
                       onBack: onBack) {
                IslandIconButton(systemName: "arrow.clockwise", help: L("重新读取", "Reload")) { Task { await load() } }
            }
            MaybeScroll(showsIndicators: false) {
                VStack(spacing: 4) {
                    if let procs {
                        if procs.isEmpty {
                            Text(L("没有找到属于你的进程", "No processes of yours found")).font(Theme.rounded(11.5)).foregroundStyle(Theme.tertiary).padding(.top, 40)
                        }
                        ForEach(procs) { row($0) }
                    } else {
                        ProgressView().controlSize(.small).padding(.top, 40)
                    }
                }
            }
            .frame(maxHeight: .infinity)
            Text(L("也可以在 设置 → \(host.displayName) → 监听的进程 里手动输入 PID。", "You can also enter a PID in Settings → \(host.displayName) → Watched Processes."))
                .font(Theme.rounded(10)).foregroundStyle(Theme.tertiary)
        }
        .task { await load() }
    }

    private func load() async {
        procs = nil
        procs = await engine.topProcesses(host: host) ?? []
    }

    private func row(_ p: RemoteJob) -> some View {
        let on = store.host(host.id)?.watched.contains { $0.pid == p.id } ?? false
        return Button {
            if on { engine.unwatch(hostID: host.id, pid: p.id) } else { engine.watch(hostID: host.id, job: p) }
        } label: {
            HStack(spacing: 10) {
                Image(systemName: on ? "eye.fill" : "eye")
                    .font(.system(size: 10, weight: .semibold))
                    .foregroundStyle(on ? Theme.mint : Theme.tertiary)
                    .frame(width: 20, height: 20)
                    .background(Circle().fill(on ? Theme.mint.opacity(0.16) : Theme.surface))
                Text(p.name).font(Theme.rounded(12, .medium)).foregroundStyle(Theme.text).lineLimit(1)
                Text("pid \(p.id)").font(Theme.mono(9.5)).foregroundStyle(Theme.tertiary)
                Spacer(minLength: 6)
                if let g = p.gpuMemoryMB { tag(L("显存 ", "VRAM ") + Format.bytes(g * 1_048_576), Theme.cyan) }
                if let c = p.cpuPercent { tag("CPU \(Int(c))%", Theme.secondary) }
                if let m = p.memoryBytes { tag(Format.bytes(m), Theme.tertiary) }
                Text(p.elapsed.map(Format.duration) ?? "").font(Theme.rounded(10.5).monospacedDigit())
                    .foregroundStyle(Theme.tertiary).frame(width: 70, alignment: .trailing)
            }
            .padding(.horizontal, 10).padding(.vertical, 6)
            .background(RoundedRectangle(cornerRadius: 10, style: .continuous)
                .fill(on ? Theme.mint.opacity(0.08) : Theme.card))
            .contentShape(Rectangle())
        }
        .buttonStyle(.plain)
        .help(p.detail)
    }

    private func tag(_ s: String, _ c: Color) -> some View {
        Text(s).font(Theme.rounded(10, .medium).monospacedDigit()).foregroundStyle(c)
    }
}

// MARK: - 数组作业概览

struct ArrayOverview: View {
    var job: RemoteJob
    var array: ArrayInfo
    var onOpen: (RemoteJob) -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            HStack(spacing: 18) {
                stat(L("总数", "Total"), array.total, Theme.text)
                stat(L("成功", "Done"), array.done, Theme.mint)
                stat(L("失败", "Failed"), array.failed, array.failed > 0 ? Theme.coral : Theme.tertiary)
                stat(L("运行中", "Running"), array.running.count, Theme.cyan)
                stat(L("排队中", "Pending"), array.pending, Theme.amber)
                Spacer()
                Text(array.accurate ? L("已结束数量来自 sacct", "Finished counts from sacct") : L("已结束数量为 ServerIsland 运行期间观察到的", "Finished counts observed by ServerIsland"))
                    .font(Theme.rounded(10)).foregroundStyle(Theme.tertiary)
            }
            ArrayBar(array: array, height: 7)
            Text(L("运行中的元素 · 点击查看日志", "Running elements · click for log"))
                .font(Theme.rounded(10.5, .semibold)).foregroundStyle(Theme.secondary)
            MaybeScroll(showsIndicators: false, workbenchGutter: false) {
                VStack(spacing: 4) {
                    if array.running.isEmpty {
                        Text(L("暂时没有正在运行的元素", "No running elements right now")).font(Theme.rounded(11)).foregroundStyle(Theme.tertiary).padding(.top, 20)
                    }
                    ForEach(array.running) { e in
                        Button { onOpen(e) } label: {
                            HStack(spacing: 10) {
                                Text("[\(e.arrayTask ?? "?")]").font(Theme.mono(11, .semibold)).foregroundStyle(Theme.cyan)
                                    .frame(width: 54, alignment: .leading)
                                Text("#\(e.id)").font(Theme.mono(10)).foregroundStyle(Theme.tertiary)
                                Text(e.detail).font(Theme.rounded(10.5)).foregroundStyle(Theme.secondary).lineLimit(1)
                                Spacer()
                                Text(e.elapsed.map(Format.duration) ?? "").font(Theme.rounded(10.5).monospacedDigit())
                                    .foregroundStyle(Theme.secondary)
                                Image(systemName: "chevron.right").font(.system(size: 9, weight: .bold)).foregroundStyle(Theme.tertiary)
                            }
                            .padding(.horizontal, 10).padding(.vertical, 6)
                            .background(RoundedRectangle(cornerRadius: 9, style: .continuous).fill(Theme.card))
                            .contentShape(Rectangle())
                        }
                        .buttonStyle(.plain)
                    }
                }
            }
            .frame(maxHeight: .infinity)
        }
        .padding(12)
        .background(RoundedRectangle(cornerRadius: 12, style: .continuous).fill(Theme.surface))
    }

    private func stat(_ label: String, _ v: Int, _ c: Color) -> some View {
        VStack(alignment: .leading, spacing: 1) {
            Text("\(v)").font(Theme.rounded(17, .semibold).monospacedDigit()).foregroundStyle(c)
            Text(label).font(Theme.rounded(10)).foregroundStyle(Theme.tertiary)
        }
    }
}

/// 数组进度条：成功（绿）+ 失败（红）+ 运行中（蓝）+ 排队（底色）。
struct ArrayBar: View {
    var array: ArrayInfo
    var height: CGFloat = 4

    var body: some View {
        GeometryReader { geo in
            let total = max(Double(array.total), 1)
            let w = geo.size.width
            HStack(spacing: 1) {
                seg(Theme.mint, Double(array.done) / total * w)
                seg(Theme.coral, Double(array.failed) / total * w)
                seg(Theme.cyan.opacity(0.55), Double(array.running.count) / total * w)
                Spacer(minLength: 0)
            }
            .background(Capsule().fill(Theme.track))
            .clipShape(Capsule())
        }
        .frame(height: height)
    }

    @ViewBuilder
    private func seg(_ c: Color, _ w: CGFloat) -> some View {
        if w > 0.5 { Rectangle().fill(c).frame(width: max(w, 2)) }
    }

    /// 悬停说明：进度条每种颜色代表什么。
    static func legend(_ a: ArrayInfo) -> String {
        L("绿色 完成 \(a.done) · 红色 失败 \(a.failed) · 蓝色 运行中 \(a.running.count) · 灰色 排队 \(a.pending)",
          "Green done \(a.done) · Red failed \(a.failed) · Blue running \(a.running.count) · Gray pending \(a.pending)")
        + (a.accurate ? "" : L("\n完成数只包括 ServerIsland 运行期间看到结束的元素（sacct 不可用），可能偏少。",
                               "\nOnly elements seen finishing while ServerIsland was running are counted (no sacct), so this may be low."))
    }
}

/// 数组状态文字，颜色和 ArrayBar 的分段一致：运行蓝、排队灰、失败红。
struct ArrayStatusText: View {
    var array: ArrayInfo

    var body: some View {
        HStack(spacing: 0) {
            ForEach(Array(parts.enumerated()), id: \.offset) { i, p in
                if i > 0 { Text(" · ").foregroundStyle(Theme.tertiary.opacity(0.6)) }
                Text(p.0).foregroundStyle(p.1)
            }
        }
        .font(Theme.rounded(10))
        .lineLimit(1)
    }

    private var parts: [(String, Color)] {
        var r: [(String, Color)] = []
        if !array.running.isEmpty { r.append((L("运行 \(array.running.count)", "\(array.running.count) running"), Theme.cyan)) }
        if array.pending > 0 { r.append((L("排队 \(array.pending)", "\(array.pending) pending"), Theme.secondary)) }
        if array.failed > 0 { r.append((L("失败 \(array.failed)", "\(array.failed) failed"), Theme.coral)) }
        return r
    }
}

// MARK: - 全部任务（跨服务器）

/// 全部任务页的筛选条件。放在 IslandViewModel 里：从这里打开详情再返回时保持不变。
struct JobsFilter: Equatable {
    enum Status: String, CaseIterable {
        case all, running, pending, array
        var label: String {
            switch self {
            case .all: return L("全部", "All")
            case .running: return L("运行中", "Running")
            case .pending: return L("排队中", "Pending")
            case .array: return L("数组", "Arrays")
            }
        }
    }
    var query = ""
    /// nil：全部服务器。
    var host: UUID?
    var status: Status = .all
    var starredOnly = false
    var solverOnly = false
    var overrunOnly = false
    var focus = false
    var timeline = false
    var calendarView = true
    var horizon = 7
    var selectedDay: Date?

    func matches(_ j: RemoteJob, starred: Bool, hostName: String) -> Bool {
        if starredOnly && !starred { return false }
        if solverOnly && j.app == nil { return false }
        if overrunOnly && j.overrunSamples < 3 { return false }
        switch status {
        case .all: break
        case .running: if j.runningUnits == 0 { return false }
        case .pending: if j.pendingUnits == 0 { return false }
        case .array: if j.array == nil { return false }
        }
        let q = query.trimmingCharacters(in: .whitespaces).lowercased()
        guard !q.isEmpty else { return true }
        return j.name.lowercased().contains(q) || j.id.lowercased().contains(q) || j.detail.lowercased().contains(q)
            || hostName.lowercased().contains(q) || (j.workdir?.lowercased().contains(q) ?? false)
    }
}

private struct HistoryErrorTailBox: View {
    @Environment(\.inWorkbench) private var inWorkbench
    var tail: String
    var expanded: Bool
    var aiContext: String? = nil
    var onToggle: () -> Void

    var body: some View {
        let lines = tail.components(separatedBy: "\n")
        let collapsible = lines.count > 2 || tail.count > 85
        HStack(alignment: .top, spacing: 6) {
            Text(tail)
                .font(Theme.mono(inWorkbench ? 11.5 : 9.5))
                .foregroundStyle(Theme.text.opacity(0.86))
                .lineLimit(expanded ? 12 : 2)
                .frame(maxWidth: .infinity, alignment: .leading)
                .textSelection(.enabled)
            HStack(spacing: 4) {
                if collapsible {
                    Button { onToggle() } label: {
                        Image(systemName: expanded ? "chevron.up" : "chevron.down")
                            .font(.system(size: 8.5, weight: .bold))
                            .foregroundStyle(Theme.coral.opacity(0.85))
                            .frame(width: 16, height: 16)
                            .contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                    .help(expanded ? L("收起错误详情", "Collapse error tail") : L("展开完整片段", "Expand error tail"))
                }
                if let aiContext {
                    CopyButton(value: aiContext,
                               help: L("复制排障上下文（任务信息与错误片段），可直接粘贴给 AI 排查",
                                       "Copy diagnostics (job info and error tail) to paste into an AI assistant"),
                               label: L("给 AI", "For AI"), icon: "sparkles")
                }
                CopyButton(value: tail, help: L("复制错误片段", "Copy error tail"))
            }
        }
        .padding(.horizontal, 7).padding(.vertical, 5)
        .background(Theme.coral.opacity(0.075), in: RoundedRectangle(cornerRadius: 6, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 6, style: .continuous).strokeBorder(Theme.coral.opacity(0.20), lineWidth: 0.75))
    }
}

/// 所有服务器的任务集中在一页：按服务器分组（顺序同设置），每组里关注的任务在前。
/// 只用轮询已经拿到的快照，不额外连接服务器。
struct AllJobsPage: View {
    @Environment(\.inWorkbench) private var inWorkbench
    @ObservedObject var engine: MonitorEngine
    @ObservedObject var store: ConfigStore
    @Binding var filter: JobsFilter
    var onBack: () -> Void
    var onOpen: (HostConfig, RemoteJob) -> Void
    var onOpenHost: ((UUID) -> Void)?
    @State private var showHistory: Bool
    @State private var compare: [String] = []
    @State private var historyOutcome: HistoryOutcome = .all
    @State private var expandedErrors: Set<String> = []
    @FocusState private var searching: Bool

    init(engine: MonitorEngine, store: ConfigStore, filter: Binding<JobsFilter>,
         onBack: @escaping () -> Void, onOpen: @escaping (HostConfig, RemoteJob) -> Void,
         initialShowHistory: Bool = false, onOpenHost: ((UUID) -> Void)? = nil) {
        self.onOpenHost = onOpenHost
        self.engine = engine
        self.store = store
        self._filter = filter
        self.onBack = onBack
        self.onOpen = onOpen
        self._showHistory = State(initialValue: initialShowHistory)
    }

    private enum HistoryOutcome: CaseIterable {
        case all, completed, failed
        var label: String {
            switch self {
            case .all: return L("全部", "All")
            case .completed: return L("已完成", "Completed")
            case .failed: return L("失败 / 超时", "Failed")
            }
        }
    }

    private struct Group: Identifiable {
        var host: HostConfig
        var snap: HostSnapshot
        var jobs: [RemoteJob]
        var id: UUID { host.id }
    }

    var body: some View {
        let hosts = engine.orderedHosts
        let groups: [Group] = hosts.compactMap { host, snap in
            if let h = filter.host, h != host.id { return nil }
            let jobs = engine.displayJobs(host.id, snap.jobs)
                .filter { filter.matches($0, starred: engine.isStarred(host.id, $0.id), hostName: host.displayName) }
            return jobs.isEmpty ? nil : Group(host: host, snap: snap, jobs: jobs)
        }
        let historyItems = showHistory ? matchedHistory(hosts: hosts.map(\.0)) : []
        let compact = filter.focus || filter.timeline
        let workbenchJobs = inWorkbench && !compact && !showHistory
        let workbenchHistory = inWorkbench && !compact && showHistory
        let workbenchFocus = inWorkbench && filter.focus
        let focus = (compact ? engine.focusItems(timeline: filter.timeline) : []).filter { item in
            (filter.host == nil || item.host.id == filter.host) && (filter.query.isEmpty ||
                [item.host.displayName, item.job?.name ?? "", item.job?.id ?? "", item.job?.workdir ?? "", item.text]
                    .joined(separator: " ").localizedCaseInsensitiveContains(filter.query))
        }
        let today = Calendar.current.startOfDay(for: Date())
        let days = (0..<filter.horizon).compactMap { Calendar.current.date(byAdding: .day, value: $0, to: today) }
        let byDay = Dictionary(grouping: focus) { Calendar.current.startOfDay(for: $0.finish ?? today) }
        let selected = filter.selectedDay.flatMap { days.contains($0) ? $0 : nil }
        let visible = filter.timeline ? focus.filter { item in
            guard let date = item.finish else { return false }
            let day = Calendar.current.startOfDay(for: date)
            return filter.horizon == 0 || (days.contains(day) && (selected == nil || day == selected))
        } : focus
        let count = compact ? visible.count : showHistory ? historyItems.count : groups.reduce(0) { $0 + $1.jobs.count }
        let starredCount = store.settings.starredJobs.filter { s in hosts.contains { $0.0.id == s.hostID } }.count
        let subtitle = showHistory
            ? L("\(hosts.count) 台服务器 · 近 7 天本机记录 \(historyItems.count) 条",
                "\(hosts.count) servers · \(historyItems.count) local records (7d)")
            : L("\(hosts.count) 台服务器 · 运行 \(engine.totalRunning) · 排队 \(engine.totalPending)",
                "\(hosts.count) servers · \(engine.totalRunning) running · \(engine.totalPending) pending")
        VStack(alignment: .leading, spacing: 10) {
            if workbenchJobs {
                WorkbenchJobFilters(hosts: hosts.filter { filter.host == nil || filter.host == $0.0.id },
                                    engine: engine, query: filter.query,
                                    status: $filter.status, starredOnly: $filter.starredOnly)
                    .padding(.bottom, 4)
            } else if workbenchHistory {
                workbenchHistorySummary(historyItems.map(\.entry)).padding(.bottom, 4)
            } else if workbenchFocus {
                let tasks = visible.filter { $0.job != nil }.count
                HStack(spacing: 12) {
                    workbenchMetric("exclamationmark.triangle.fill", L("需要关注", "Alerts"), "\(visible.count)", Theme.amber)
                    workbenchMetric("list.bullet.rectangle", L("任务提醒", "Job Alerts"), "\(tasks)", Theme.coral)
                    workbenchMetric("internaldrive.fill", L("磁盘提醒", "Disk Alerts"), "\(visible.count - tasks)", Theme.violet)
                    workbenchMetric("server.rack", L("涉及服务器", "Servers"), "\(Set(visible.map(\.host.id)).count)", Theme.blue)
                }.padding(.bottom, 4)
            } else {
                PageHeader(title: L("全部任务", "All Jobs"), subtitle: filter.timeline ? L("预计完成时间 · 本地时间", "Estimated finish · Local time") : subtitle, onBack: onBack) { searchField }
            }
            HStack(spacing: 6) {
                if !workbenchFocus {
                    modeToggle
                    Rectangle().fill(Theme.hairline).frame(width: 1, height: 14).padding(.horizontal, 1)
                }
                if filter.timeline {
                    chip(filter.calendarView ? L("日历", "Calendar") : L("日程", "Agenda"), icon: filter.calendarView ? "calendar" : "list.bullet", selected: true, tint: Theme.cyan) {
                        filter.calendarView.toggle()
                        filter.selectedDay = nil
                        if filter.calendarView && filter.horizon == 0 { filter.horizon = 7 }
                    }.help(L("切换日历与日程", "Switch calendar / agenda"))
                    ForEach([7, 14, 28, 0], id: \.self) { length in
                        chip(length == 0 ? L("全部", "All") : L("\(length)天", "\(length)d"), selected: filter.horizon == length) {
                            filter.horizon = length
                            filter.selectedDay = nil
                            if length == 0 { filter.calendarView = false }
                        }
                    }
                } else if compact {
                    Text(workbenchFocus ? L("当前提醒", "Current Alerts") : L("需要关注", "Needs attention"))
                        .font(Theme.rounded(workbenchFocus ? 15 : 10.5, .semibold))
                        .foregroundStyle(workbenchFocus ? Theme.text : Theme.secondary)
                } else if showHistory {
                    ForEach(HistoryOutcome.allCases, id: \.self) { f in
                        chip(f.label, selected: historyOutcome == f, tint: f == .failed ? Theme.coral : Theme.text) {
                            historyOutcome = f
                        }
                    }
                } else if workbenchJobs {
                    Text(L("\(count) 条", "\(count) rows"))
                        .font(Theme.rounded(12, .medium).monospacedDigit()).foregroundStyle(Theme.secondary)
                } else {
                    ForEach(JobsFilter.Status.allCases, id: \.self) { f in
                        chip(f.label, selected: filter.status == f) { filter.status = f }
                    }
                    Rectangle().fill(Theme.hairline).frame(width: 1, height: 14).padding(.horizontal, 1)
                    chip(L("关注", "Starred") + (starredCount > 0 ? " \(starredCount)" : ""), icon: filter.starredOnly ? "star.fill" : "star",
                         selected: filter.starredOnly, tint: Theme.amber) { filter.starredOnly.toggle() }
                        .help(L("只看关注的任务", "Show starred jobs only"))
                }
                Spacer(minLength: 4)
                HostFilterMenu(hosts: hosts.map(\.0), selected: $filter.host)
                if workbenchJobs || workbenchHistory || workbenchFocus {
                    searchField
                } else {
                    Text(L("\(count) 项", "\(count) items")).font(Theme.rounded(10.5).monospacedDigit()).foregroundStyle(Theme.tertiary)
                        .fixedSize()
                }
            }
            if workbenchJobs {
                let anyActive = filter.status != .all || filter.starredOnly || filter.solverOnly || filter.overrunOnly
                HStack(spacing: 6) {
                    chip(L("全部", "All"), selected: !anyActive) {
                        filter.status = .all
                        filter.starredOnly = false
                        filter.solverOnly = false
                        filter.overrunOnly = false
                    }
                    chip(L("计算软件", "Solvers"), icon: "cpu", selected: filter.solverOnly, tint: Theme.cyan) {
                        filter.solverOnly.toggle()
                    }
                    .help(L("仅显示已识别进度的计算软件任务（VASP / GPUMD / NEP / LAMMPS 等）",
                            "Show only jobs with recognized solver progress (VASP / GPUMD / NEP / LAMMPS, etc.)"))
                    chip(L("即将超时", "Overrun"), icon: "exclamationmark.triangle", selected: filter.overrunOnly, tint: Theme.amber) {
                        filter.overrunOnly.toggle()
                    }
                    .help(L("按当前速度预计无法在时限内完成的任务", "Jobs projected to exceed their time limit at the current rate"))
                    chip(L("已失败", "Failed"), icon: "xmark.circle", selected: false, tint: Theme.coral) {
                        showHistory = true
                        historyOutcome = .failed
                    }
                    .help(L("查看近 7 天失败或超时的任务", "Jump to failed or timed-out jobs in the last 7 days"))
                    if anyActive {
                        chip(L("清除筛选", "Reset"), icon: "xmark.circle", selected: true) {
                            filter.status = .all
                            filter.starredOnly = false
                            filter.solverOnly = false
                            filter.overrunOnly = false
                        }
                    }
                    Spacer(minLength: 0)
                }
            }
            if workbenchFocus {
                attentionList(visible)
            } else if workbenchHistory {
                MaybeScroll {
                    VStack(spacing: 14) {
                        let chosen = historyItems.filter { compare.contains($0.id) }
                        if chosen.count == 2 { comparison(chosen) }
                        WorkbenchHistoryTable(items: historyItems, source: L("近 7 天 · 本机记录", "Last 7 days · Local records"),
                                              currency: store.settings.currency, cost: { item in
                            engine.billingActive(item.host) ? engine.costs.cost(host: item.host.id, id: item.entry.id) : nil
                        }, selection: $compare)
                    }.padding(.bottom, 10)
                }
            } else if compact {
                if filter.timeline && filter.calendarView {
                    finishCalendar(days, byDay, selected)
                }
                MaybeScroll(showsIndicators: false) {
                    VStack(spacing: 5) {
                        if visible.isEmpty {
                            Text(!filter.timeline ? L("暂无需要关注的项目", "Nothing needs attention") :
                                focus.isEmpty ? L("暂无可靠的完成时间", "No reliable estimates") :
                                L("所选日期没有预计完成的任务", "No jobs due on these dates"))
                                .font(Theme.rounded(12)).foregroundStyle(Theme.secondary).padding(.top, 44)
                        }
                        ForEach(visible) { item in focusRow(item) }
                        if filter.timeline && selected == nil && focus.count > visible.count {
                            Button(L("还有 \(focus.count - visible.count) 项更晚结束 · 查看全部", "\(focus.count - visible.count) later · Show all")) {
                                filter.calendarView = false
                                filter.horizon = 0
                                filter.selectedDay = nil
                            }.buttonStyle(.plain).font(Theme.rounded(11)).foregroundStyle(Theme.cyan)
                        }
                    }
                }
            } else if showHistory {
                if !historyItems.isEmpty {
                    historySummaryBar(historyItems)
                }
                MaybeScroll(showsIndicators: false) {
                    VStack(spacing: 4) {
                        if historyItems.isEmpty { emptyHistory }
                        let selected = historyItems.filter { compare.contains($0.id) }
                        if selected.count == 2 { comparison(selected) }
                        ForEach(historyItems) { historyRow($0) }
                    }
                    .padding(.horizontal, 6)
                }
                .frame(maxHeight: .infinity, alignment: .top)
            } else if inWorkbench {
                MaybeScroll {
                    LazyVStack(spacing: 14) {
                        if groups.isEmpty { empty }
                        ForEach(groups) { group in workbenchGroup(group) }
                    }
                    .padding(.bottom, 10)
                }
            } else {
                TimelineView(.periodic(from: .now, by: 1)) { ctx in
                    MaybeScroll(showsIndicators: false) {
                        VStack(alignment: .leading, spacing: IslandLayout.jobGap) {
                            if groups.isEmpty { empty }
                            ForEach(groups) { g in
                                groupHeader(g)
                                ForEach(g.jobs) { job in
                                    let starred = engine.isStarred(g.host.id, job.id)
                                    JobRowButton(job: job, kind: g.host.kind, now: ctx.date, sampledAt: g.host.paused || g.snap.health.isProblem ? nil : g.snap.lastUpdate,
                                                 starred: starred, onStar: { engine.toggleStar(hostID: g.host.id, job: job) }) {
                                        onOpen(g.host, job)
                                    }
                                    .frame(height: IslandLayout.jobRow)
                                    .opacity(g.host.paused ? 0.45 : 1)
                                }
                            }
                        }
                        .padding(.horizontal, 6)
                    }
                }
                .frame(maxHeight: .infinity)
                .clipped()
            }
        }
    }

    private func workbenchGroup(_ group: Group) -> some View {
        var snapshot = group.snap
        snapshot.jobs = group.jobs
        let host = group.host
        let starred = Set(store.settings.starredJobs.filter { $0.hostID == host.id }.map(\.jobID))
        return VStack(spacing: 6) {
            groupHeader(Group(host: host, snap: snapshot, jobs: group.jobs))
            TimelineView(.periodic(from: .now, by: 1)) { time in
                WorkbenchJobs(host: host, snap: snapshot, now: time.date, starred: starred,
                              onStar: { engine.toggleStar(hostID: host.id, job: $0) },
                              onOpen: { onOpen(host, $0) })
            }
        }
        .workbenchPanel()
    }

    private func selectMode(history: Bool = false, timeline: Bool = false) {
        showHistory = history
        filter.focus = false
        filter.timeline = timeline
    }

    private func finishCalendar(_ days: [Date], _ groups: [Date: [MonitorEngine.FocusItem]], _ selected: Date?) -> some View {
        VStack(spacing: 4) {
            HStack(spacing: 4) {
                ForEach(days.prefix(7), id: \.self) { day in
                    Text(day == days.first ? L("今天", "Today") : day.formatted(.dateTime.weekday(.abbreviated).locale(Locale(identifier: L("zh_CN", "en_US")))))
                        .foregroundStyle(day == days.first ? Theme.mint : Theme.secondary)
                        .frame(maxWidth: .infinity)
                }
            }.font(Theme.rounded(10, .medium))
            LazyVGrid(columns: Array(repeating: GridItem(.flexible(), spacing: 4), count: 7), spacing: 4) {
                ForEach(days, id: \.self) { day in
                    let count = groups[day]?.count ?? 0
                    let active = selected == day
                    Button {
                        filter.selectedDay = active ? nil : day
                    } label: {
                        HStack(spacing: 4) {
                            Text(String(format: "%02d/%02d", Calendar.current.component(.month, from: day), Calendar.current.component(.day, from: day)))
                                .foregroundStyle(count > 0 ? Theme.text : Theme.tertiary)
                            if count > 0 {
                                Text("\(count)").foregroundStyle(Theme.mint).padding(.horizontal, 4)
                                    .background(Theme.mint.opacity(0.15), in: Capsule())
                            }
                        }.font(Theme.rounded(10.5, .semibold).monospacedDigit())
                            .frame(maxWidth: .infinity).frame(height: days.count == 7 ? 38 : 25)
                            .background(active ? Theme.mint.opacity(0.22) : Theme.card, in: RoundedRectangle(cornerRadius: 7))
                            .overlay(RoundedRectangle(cornerRadius: 7).stroke(active ? Theme.mint : Color.clear))
                    }.buttonStyle(.plain)
                }
            }
        }
    }

    private func attentionList(_ items: [MonitorEngine.FocusItem]) -> some View {
        let filtered = filter.host != nil || !filter.query.isEmpty
        return MaybeScroll {
            VStack(spacing: 16) {
                if items.isEmpty {
                    VStack(spacing: 10) {
                        PetView(mood: .idle, size: 38)
                        Text(filtered ? L("没有匹配的提醒", "No matching alerts") : L("暂无需要关注的项目", "Nothing needs attention"))
                            .font(Theme.rounded(15, .semibold))
                        if filtered {
                            Button(L("清除筛选", "Clear Filters")) { filter.host = nil; filter.query = "" }
                                .buttonStyle(.plain).foregroundStyle(Theme.cyan)
                        } else {
                            Text(L("任务长时间无输出、预计超时或磁盘使用率过高时，提醒会显示在这里。",
                                   "Alerts appear here for stalled jobs, likely time overruns and high disk usage."))
                                .font(Theme.rounded(12.5)).foregroundStyle(Theme.secondary)
                        }
                    }.frame(maxWidth: .infinity).padding(.vertical, 52).workbenchPanel()
                }
                ForEach([false, true], id: \.self) { disk in
                    let rows = items.filter { ($0.job == nil) == disk }
                    if !rows.isEmpty {
                        VStack(alignment: .leading, spacing: 0) {
                            HStack(spacing: 8) {
                                Text(disk ? L("磁盘使用率", "Disk Usage") : L("任务进度与时限", "Job Progress and Time Limits"))
                                    .font(Theme.rounded(15, .semibold))
                                Text("\(rows.count)").foregroundStyle(Theme.secondary)
                                Spacer()
                                if disk {
                                    Text(L("提醒阈值 ", "Alert threshold ") + Format.percent(store.settings.diskWarnThreshold))
                                        .font(Theme.rounded(12)).foregroundStyle(Theme.secondary)
                                }
                            }.padding(.bottom, 12)
                            ForEach(rows) { item in
                                Rectangle().fill(Theme.hairline).frame(height: 1)
                                attentionRow(item)
                            }
                        }.workbenchPanel()
                    }
                }
            }.padding(.bottom, 10)
        }
    }

    private func attentionRow(_ item: MonitorEngine.FocusItem) -> some View {
        let disk = item.job == nil
        let color = disk ? Theme.violet : Theme.amber
        return Button {
            if let job = item.job { onOpen(item.host, job) }
            else { onOpenHost?(item.host.id) }
        } label: {
            HStack(spacing: 12) {
                Image(systemName: disk ? "internaldrive.fill" : "exclamationmark.triangle.fill")
                    .font(.system(size: 14)).foregroundStyle(color).frame(width: 32, height: 32)
                    .background(color.opacity(0.12), in: Circle())
                VStack(alignment: .leading, spacing: 5) {
                    Text(item.job?.name ?? item.host.displayName).font(Theme.rounded(14, .semibold)).help(item.job?.name ?? item.host.displayName)
                        .lineLimit(1).truncationMode(.middle)
                    if let job = item.job {
                        Text(item.host.displayName + " · #" + job.id).lineLimit(1).truncationMode(.middle)
                            .font(Theme.rounded(12)).foregroundStyle(Theme.secondary)
                    } else if let date = engine.snapshots[item.host.id]?.lastUpdate {
                        Text(L("更新于 ", "Updated ") + Format.relative(date)).font(Theme.rounded(12)).foregroundStyle(Theme.secondary)
                    }
                }.frame(maxWidth: .infinity, alignment: .leading)
                Text(item.text).font(Theme.rounded(13, .semibold).monospacedDigit()).foregroundStyle(Theme.amber)
                    .lineLimit(1).truncationMode(.middle).help(item.text)
                    .padding(.horizontal, 10).padding(.vertical, 5).background(Theme.amber.opacity(0.1), in: Capsule())
                Image(systemName: "chevron.right").font(.system(size: 11)).foregroundStyle(Theme.tertiary)
            }.padding(.vertical, 13).contentShape(Rectangle())
        }.buttonStyle(.plain)
    }

    private func focusRow(_ item: MonitorEngine.FocusItem) -> some View {
        Button {
            if let job = item.job { onOpen(item.host, job) }
            else { filter.host = item.host.id; selectMode() }
        } label: {
            HStack(spacing: 9) {
                if let date = item.finish {
                    let parts = Calendar.current.dateComponents([.month, .day, .hour, .minute], from: date)
                    Text(String(format: "%02d/%02d %02d:%02d", parts.month ?? 0, parts.day ?? 0, parts.hour ?? 0, parts.minute ?? 0)).foregroundStyle(Theme.mint)
                }
                Text(item.job?.name ?? L("磁盘", "Disk")).foregroundStyle(Theme.text).lineLimit(1)
                Text(item.host.displayName).foregroundStyle(Theme.secondary)
                Spacer()
                if let finish = item.finish {
                    Text(L("还需 ", "In ") + Format.shortDuration(max(0, finish.timeIntervalSinceNow))).foregroundStyle(Theme.secondary)
                } else { Text(item.text).foregroundStyle(Theme.amber) }
                Image(systemName: "chevron.right").foregroundStyle(Theme.tertiary)
            }.font(Theme.rounded(11, .medium).monospacedDigit()).padding(10)
                .background(Theme.card, in: RoundedRectangle(cornerRadius: 10))
        }.buttonStyle(.plain)
    }

    private func comparison(_ items: [HistoryItem]) -> some View {
        HStack(alignment: .top, spacing: 12) {
            ForEach(items) { item in
                VStack(alignment: .leading, spacing: 4) {
                    Text(item.entry.name).foregroundStyle(Theme.mint).lineLimit(1)
                    Text(item.host.displayName + " · " + (item.entry.elapsed.map(Format.duration) ?? "—"))
                    if engine.billingActive(item.host), let cost = engine.costs.cost(host: item.host.id, id: item.entry.id) {
                        Text(Billing.money(cost, currency: store.settings.currency))
                    }
                    if let speed = item.entry.speed { Text(L("末次速度 ", "Last speed ") + speed) }
                    if let gpus = item.entry.gpus { Text("GPU × \(gpus)") }
                    Text(item.entry.result ?? item.entry.stateLabel).fixedSize(horizontal: false, vertical: true)
                }.frame(maxWidth: .infinity, alignment: .leading)
            }
        }.font(Theme.rounded(inWorkbench ? 13 : 11).monospacedDigit()).foregroundStyle(Theme.secondary)
            .padding(inWorkbench ? 16 : 10).background(Theme.card, in: RoundedRectangle(cornerRadius: inWorkbench ? 16 : 10))
    }

    private var modeToggle: some View {
        HStack(spacing: 2) {
            modePill(L("进行中", "Active"), selected: !showHistory && !filter.focus && !filter.timeline) { selectMode() }
            modePill(L("历史", "History"), selected: showHistory && !filter.focus && !filter.timeline) { selectMode(history: true) }
            modePill(L("时间线", "ETA"), selected: filter.timeline) { selectMode(timeline: true) }
        }
        .padding(2)
        .background(Theme.surface, in: Capsule())
    }

    private func modePill(_ title: String, selected: Bool, action: @escaping () -> Void) -> some View {
        Button { withAnimation(.easeInOut(duration: 0.14)) { action() } } label: {
            Text(title)
                .font(Theme.rounded(inWorkbench ? 12 : 10.5, selected ? .semibold : .medium))
                .foregroundStyle(selected ? Theme.text : Theme.tertiary)
                .padding(.horizontal, 8).padding(.vertical, 3)
                .background(selected ? Theme.surfaceStrong : Color.clear, in: Capsule())
                .fixedSize()
        }
        .buttonStyle(.plain)
    }

    private func historySummaryBar(_ items: [HistoryItem]) -> some View {
        let doneCount = items.filter { $0.entry.jobState == .completed }.count
        let failedCount = items.filter { [.failed, .timeout].contains($0.entry.jobState) }.count
        let known = doneCount + failedCount
        let passRate = known > 0 ? Int((Double(doneCount) / Double(known) * 100).rounded()) : nil
        let totalElapsed = items.reduce(0.0) { $0 + ($1.entry.elapsed ?? 0) }
        var totalCost = 0.0
        var hasCost = false
        for item in items where engine.billingActive(item.host) {
            if let c = engine.costs.cost(host: item.host.id, id: item.entry.id) {
                totalCost += c
                hasCost = true
            }
        }
        return HStack(spacing: 10) {
            HStack(spacing: 4) {
                Image(systemName: "checkmark").font(.system(size: 8.5, weight: .bold))
                Text("\(doneCount)")
            }.foregroundStyle(Theme.mint)
            HStack(spacing: 4) {
                Image(systemName: "xmark").font(.system(size: 8.5, weight: .bold))
                Text("\(failedCount)")
            }.foregroundStyle(failedCount > 0 ? Theme.coral : Theme.tertiary)
            if let passRate {
                Text(L("通过率 \(passRate)%", "Pass \(passRate)%")).foregroundStyle(Theme.cyan)
            }
            Spacer(minLength: 4)
            if totalElapsed > 0 {
                HStack(spacing: 3.5) {
                    Image(systemName: "clock").font(.system(size: 8.5))
                    Text(Format.duration(totalElapsed))
                }.foregroundStyle(Theme.secondary)
            }
            if hasCost {
                Text(Billing.money(totalCost, currency: store.settings.currency))
                    .font(Theme.rounded(10.5, .semibold).monospacedDigit())
                    .foregroundStyle(Theme.amber)
            }
        }
        .font(Theme.rounded(10.5, .medium).monospacedDigit())
        .padding(.horizontal, 10).padding(.vertical, 5)
        .background(RoundedRectangle(cornerRadius: 9, style: .continuous).fill(Theme.card))
        .padding(.horizontal, 6)
    }

    private func matchedHistory(hosts: [HostConfig]) -> [HistoryItem] {
        let q = filter.query.trimmingCharacters(in: .whitespaces).lowercased()
        var out: [HistoryItem] = []
        for h in hosts {
            if let sel = filter.host, sel != h.id { continue }
            for e in engine.history.entries(for: h.id) {
                switch historyOutcome {
                case .all: break
                case .completed: if e.jobState != .completed { continue }
                case .failed: if ![JobState.failed, .timeout].contains(e.jobState) { continue }
                }
                if !q.isEmpty {
                    let ok = e.name.lowercased().contains(q) || e.id.lowercased().contains(q)
                        || h.displayName.lowercased().contains(q)
                        || (e.dir?.lowercased().contains(q) ?? false)
                        || (e.note?.lowercased().contains(q) ?? false)
                        || (e.errorTail?.lowercased().contains(q) ?? false)
                    if !ok { continue }
                }
                out.append(HistoryItem(host: h, entry: e))
            }
        }
        return out.sorted { $0.entry.endedAt > $1.entry.endedAt }
    }

    private func historyRow(_ item: HistoryItem) -> some View {
        let host = item.host, e = item.entry
        let state = e.jobState
        let unknown = e.state == HistoryEntry.endedUnknown
        let c = unknown ? Theme.secondary : Theme.color(for: state)
        let cost = engine.billingActive(host) ? engine.costs.cost(host: host.id, id: e.id) : nil
        return VStack(alignment: .leading, spacing: 3) {
            HStack(spacing: 8) {
                Image(systemName: unknown ? "questionmark" : [.failed, .timeout].contains(state) ? "xmark" : state == .cancelled ? "minus" : "checkmark")
                    .font(.system(size: 9, weight: .bold)).foregroundStyle(c)
                    .frame(width: 20, height: 20).background(Circle().fill(c.opacity(0.15)))
                Text(e.name).font(Theme.rounded(12, .medium)).foregroundStyle(Theme.text).lineLimit(1)
                Text(e.id).font(Theme.mono(9.5)).foregroundStyle(Theme.tertiary)
                Button {
                    if compare.contains(item.id) { compare.removeAll { $0 == item.id } }
                    else { compare = Array((compare + [item.id]).suffix(2)) }
                } label: {
                    Image(systemName: compare.contains(item.id) ? "checkmark.square.fill" : "square")
                        .foregroundStyle(compare.contains(item.id) ? Theme.mint : Theme.tertiary)
                }.buttonStyle(.plain).help(L("选择两条记录对比", "Select two runs to compare"))
                Text(host.displayName)
                    .font(Theme.rounded(9.5, .semibold))
                    .foregroundStyle(Theme.cyan)
                    .padding(.horizontal, 5.5).padding(.vertical, 1)
                    .background(Theme.cyan.opacity(0.14), in: Capsule())
                    .lineLimit(1)
                Spacer(minLength: 4)
                Text(e.stateLabel).font(Theme.rounded(10.5, .medium)).foregroundStyle(c)
                Text(e.elapsed.map(Format.duration) ?? "—").font(Theme.rounded(10.5).monospacedDigit())
                    .foregroundStyle(Theme.secondary).frame(width: 60, alignment: .trailing)
                if let cost {
                    Text(Billing.money(cost, currency: engine.store.settings.currency))
                        .font(Theme.rounded(10.5, .medium).monospacedDigit())
                        .foregroundStyle(Theme.amber).frame(width: 54, alignment: .trailing)
                }
                Text(Format.relative(e.endedAt)).font(Theme.rounded(10.5)).foregroundStyle(Theme.tertiary)
                    .frame(width: 56, alignment: .trailing)
                    .help(e.endedAt.formatted(date: .abbreviated, time: .shortened))
            }
            if let result = e.result {
                Text(result).font(Theme.rounded(10).monospacedDigit()).foregroundStyle(Theme.secondary)
                    .lineLimit(2).help(result).textSelection(.enabled).padding(.leading, 29)
            }
            if let dir = e.dir, !dir.isEmpty {
                HStack(spacing: 6) {
                    Image(systemName: "folder").font(.system(size: 8.5)).foregroundStyle(Theme.tertiary)
                    Text(dir).font(Theme.mono(9.5)).foregroundStyle(Theme.tertiary)
                        .lineLimit(1).truncationMode(.head).help(dir)
                    Spacer(minLength: 6)
                    CopyButton(value: dir, help: L("复制目录", "Copy directory"))
                    SmallIconButton(systemName: "terminal", help: L("在终端中打开（ssh 到这个目录）", "Open in Terminal (ssh to this directory)")) {
                        SSHRunner.openShellInTerminal(host: host, directory: dir)
                    }
                }
                .padding(.leading, 28)
            }
            if let tail = e.errorTail, !tail.isEmpty {
                HistoryErrorTailBox(tail: tail, expanded: expandedErrors.contains(item.id),
                                    aiContext: DebugContext.format(host: host, entry: e)) {
                    withAnimation(.easeInOut(duration: 0.14)) {
                        if expandedErrors.contains(item.id) { expandedErrors.remove(item.id) }
                        else { expandedErrors.insert(item.id) }
                    }
                }
                .padding(.leading, 28)
            }
        }
        .padding(.horizontal, 10).padding(.vertical, 6)
        .background(RoundedRectangle(cornerRadius: 10, style: .continuous).fill(Theme.card))
    }

    private var emptyHistory: some View {
        VStack(spacing: 8) {
            PetView(mood: .idle, size: 26)
            Text(L("近 7 天还没有匹配的历史记录", "No matching 7-day history"))
                .font(Theme.rounded(12, .semibold)).foregroundStyle(Theme.secondary)
        }
        .frame(maxWidth: .infinity)
        .padding(.top, 50)
    }

    private var searchField: some View {
        HStack(spacing: 6) {
            Image(systemName: "magnifyingglass").font(.system(size: 10)).foregroundStyle(Theme.tertiary)
            if IslandPreview.active {
                // 离屏渲染画不出文本框
                Text(filter.query.isEmpty ? L("搜索名称 / 作业号 / 目录", "Search name / ID / folder") : filter.query)
                    .font(Theme.rounded(11.5)).foregroundStyle(filter.query.isEmpty ? Theme.tertiary : Theme.text)
                    .frame(width: 170, alignment: .leading)
            } else {
                TextField(inWorkbench ? (filter.focus ? L("搜索提醒", "Search alerts") : L("搜索任务", "Search jobs")) : L("搜索名称 / 作业号 / 目录", "Search name / ID / folder"), text: $filter.query)
                    .textFieldStyle(.plain)
                    .font(Theme.rounded(11.5))
                    .foregroundStyle(Theme.text)
                    .focused($searching)
                    .frame(minWidth: inWorkbench ? 80 : 170, idealWidth: 170, maxWidth: 170)
            }
            if !filter.query.isEmpty {
                Button { filter.query = "" } label: {
                    Image(systemName: "xmark.circle.fill").font(.system(size: 10)).foregroundStyle(Theme.tertiary)
                }.buttonStyle(.plain)
                .help(L("清除搜索", "Clear search"))
            }
        }
        .padding(.horizontal, 10).padding(.vertical, 5)
        .background(Capsule().fill(searching ? Theme.surfaceStrong : Theme.surface))
    }

    private func chip(_ title: String, icon: String? = nil, selected: Bool, tint: Color = Theme.text, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            HStack(spacing: 4) {
                if let icon { Image(systemName: icon).font(.system(size: 9, weight: .bold)) }
                Text(title).font(Theme.rounded(inWorkbench ? 12 : 10.5, .semibold).monospacedDigit())
            }
            .foregroundStyle(selected ? tint : Theme.tertiary)
            .padding(.horizontal, 10).padding(.vertical, 3.5)
            .background(Capsule().fill(selected ? (tint == Theme.text ? Theme.surfaceStrong : tint.opacity(0.18)) : Theme.surface))
            .fixedSize()
        }
        .buttonStyle(.plain)
    }

    /// 分组标题：服务器名、类型、这台的运行 / 排队数。
    private func groupHeader(_ g: Group) -> some View {
        HStack(spacing: 7) {
            StatusDot(color: g.host.paused ? Theme.tertiary : Theme.color(for: g.snap.health), size: 5.5)
            Text(g.host.displayName).font(Theme.rounded(inWorkbench ? 15 : 11, .semibold))
                .foregroundStyle(inWorkbench ? Theme.text : Theme.secondary).lineLimit(1)
            KindBadge(kind: g.host.kind)
            if g.snap.runningCount + g.snap.pendingCount > 0 {
                JobCountChips(running: g.snap.runningCount, pending: g.snap.pendingCount, dimmed: g.host.paused || g.snap.health.isProblem)
            }
            Spacer(minLength: 6)
            if let t = g.snap.lastUpdate {
                Text(Format.relative(t)).font(Theme.rounded(10).monospacedDigit()).foregroundStyle(Theme.tertiary)
            }
        }
        .frame(height: 20)
        .padding(.top, 2)
    }

    private var empty: some View {
        VStack(spacing: 8) {
            PetView(mood: .idle, size: 26)
            if filter.starredOnly && filter.query.isEmpty && filter.status == .all {
                Text(L("还没有关注的任务", "No starred jobs yet")).font(Theme.rounded(12, .semibold)).foregroundStyle(Theme.secondary)
                Text(L("鼠标移到任务行上，点名称旁边的 ☆ 就能关注", "Hover over a job and click the ☆ next to its name"))
                    .font(Theme.rounded(10.5)).foregroundStyle(Theme.tertiary)
            } else {
                Text(L("没有匹配的任务", "No matching jobs")).font(Theme.rounded(12, .semibold)).foregroundStyle(Theme.secondary)
                if filter != JobsFilter() {
                    Button { filter = JobsFilter() } label: {
                        Text(L("清除筛选", "Clear Filters")).font(Theme.rounded(10.5, .semibold))
                            .padding(.horizontal, 10).padding(.vertical, 3.5)
                            .background(Capsule().fill(Theme.cyan.opacity(0.16)))
                            .foregroundStyle(Theme.cyan)
                    }
                    .buttonStyle(.plain)
                }
            }
        }
        .frame(maxWidth: .infinity)
        .padding(.top, 50)
    }
}

/// 全部任务页右上的服务器筛选菜单。
struct HostFilterMenu: View {
    @Environment(\.inWorkbench) private var inWorkbench
    var hosts: [HostConfig]
    @Binding var selected: UUID?

    var body: some View {
        if IslandPreview.active { label } else { menu }
    }

    private var menu: some View {
        Menu {
            Button { selected = nil } label: {
                Label(L("全部服务器", "All Servers"), systemImage: selected == nil ? "checkmark" : "")
            }
            Divider()
            ForEach(hosts) { h in
                Button { selected = h.id } label: {
                    Label(h.displayName, systemImage: selected == h.id ? "checkmark" : "")
                }
            }
        } label: { label }
        .menuStyle(.borderlessButton)
        .menuIndicator(.hidden)
        .fixedSize()
        .help(L("按服务器筛选", "Filter by server"))
    }

    private var label: some View {
        HStack(spacing: 4) {
            Image(systemName: "server.rack").font(.system(size: 9, weight: .semibold))
            Text(hosts.first { $0.id == selected }?.displayName ?? L("全部服务器", "All Servers"))
                .font(Theme.rounded(inWorkbench ? 12 : 10.5, .semibold)).lineLimit(1).truncationMode(.middle)
                .frame(maxWidth: 120)
            Image(systemName: "chevron.down").font(.system(size: 7.5, weight: .bold))
        }
        .foregroundStyle(selected == nil ? Theme.tertiary : Theme.cyan)
        .padding(.horizontal, 9).frame(height: 21)
        .background(Capsule().fill(selected == nil ? Theme.surface : Theme.cyan.opacity(0.16)))
        .fixedSize()
    }
}

// MARK: - Slurm 分区空闲资源

struct PartitionsPage: View {
    var host: HostConfig
    @ObservedObject var engine: MonitorEngine
    var onBack: () -> Void
    var preloaded: [PartitionStat]?
    @State private var stats: [PartitionStat]?
    @State private var at = Date()
    @State private var error: String?
    @State private var loading = false
    @State private var sortByCPU = false
    @State private var freeOnly = false

    private var hasGPU: Bool { (stats ?? []).contains { $0.gpuTotal > 0 } }

    private var displayedStats: [PartitionStat] {
        guard let stats else { return [] }
        let filtered = freeOnly ? stats.filter { $0.available && ($0.gpuIdle > 0 || $0.cpuIdle > 0) } : stats
        return filtered.sorted { a, b in
            if sortByCPU {
                if a.cpuIdle != b.cpuIdle { return a.cpuIdle > b.cpuIdle }
                if a.gpuIdle != b.gpuIdle { return a.gpuIdle > b.gpuIdle }
            } else {
                if a.gpuIdle != b.gpuIdle { return a.gpuIdle > b.gpuIdle }
                if a.cpuIdle != b.cpuIdle { return a.cpuIdle > b.cpuIdle }
            }
            return a.name < b.name
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 10) {
            PageHeader(title: L("分区空闲资源", "Free Partition Resources"), subtitle: host.displayName + " · " + subtitle, onBack: onBack) {
                HStack(spacing: 6) {
                    if stats != nil {
                        if hasGPU {
                            HStack(spacing: 2) {
                                sortPill(gpuLabel, selected: !sortByCPU) { sortByCPU = false }
                                sortPill("CPU", selected: sortByCPU) { sortByCPU = true }
                            }
                            .padding(2)
                            .background(Theme.surface, in: Capsule())
                            .overlay(Capsule().strokeBorder(Theme.hairline, lineWidth: 0.75))
                            .help(L("切换排序依据：按空闲 \(gpuLabel) 或空闲 CPU", "Sort by idle \(gpuLabel)s or idle CPUs"))
                        }
                        Button {
                            withAnimation(.easeInOut(duration: 0.14)) { freeOnly.toggle() }
                        } label: {
                            Text(L("仅看有空闲", "Free Only"))
                                .font(Theme.rounded(10, freeOnly ? .semibold : .medium))
                                .foregroundStyle(freeOnly ? Theme.mint : Theme.secondary)
                                .padding(.horizontal, 8).padding(.vertical, 3.5)
                                .background(freeOnly ? Theme.mint.opacity(0.18) : Theme.surface, in: Capsule())
                                .overlay(Capsule().strokeBorder(freeOnly ? Theme.mint.opacity(0.45) : Theme.hairline, lineWidth: 0.75))
                                .contentShape(Capsule())
                        }
                        .buttonStyle(.plain)
                        .help(L("只显示当前可用且有空闲资源的分区", "Show only available partitions with idle resources"))
                    }
                    IslandIconButton(systemName: "arrow.clockwise", help: L("重新查询（sinfo）", "Query again (sinfo)"), spinning: loading) {
                        Task { await load(force: true) }
                    }
                }
            }
            if let stats {
                let gIdle = stats.reduce(0) { $0 + $1.gpuIdle }, gTotal = stats.reduce(0) { $0 + $1.gpuTotal }
                HStack(spacing: 16) {
                    total(L("空闲 \(gpuLabel)", "Idle \(gpuLabel)"), gIdle, gTotal, Theme.cyan)
                    total(L("空闲 CPU", "Idle CPU"), stats.reduce(0) { $0 + $1.cpuIdle }, stats.reduce(0) { $0 + $1.cpuTotal }, Theme.mint)
                    Spacer()
                    Text(L("同一节点可能属于多个分区，合计会重复计算", "Nodes in several partitions are counted more than once")).font(Theme.rounded(9.5)).foregroundStyle(Theme.tertiary)
                }
            }
            MaybeScroll(showsIndicators: false) {
                VStack(spacing: 5) {
                    if let error {
                        Label(error, systemImage: "exclamationmark.triangle.fill")
                            .font(Theme.rounded(11)).foregroundStyle(Theme.amber).padding(.top, 30)
                    } else if stats != nil {
                        let shown = displayedStats
                        if shown.isEmpty {
                            VStack(spacing: 8) {
                                Text(freeOnly ? L("当前没有空闲分区", "No partitions with free resources") : L("没有分区数据", "No partitions"))
                                    .font(Theme.rounded(11.5)).foregroundStyle(Theme.secondary)
                                if freeOnly {
                                    Button {
                                        withAnimation(.easeInOut(duration: 0.14)) { freeOnly = false }
                                    } label: {
                                        Text(L("显示全部分区", "Show All Partitions"))
                                            .font(Theme.rounded(10.5, .semibold))
                                            .foregroundStyle(Theme.cyan)
                                            .padding(.horizontal, 10).padding(.vertical, 3.5)
                                            .background(Theme.cyan.opacity(0.15), in: Capsule())
                                    }
                                    .buttonStyle(.plain)
                                }
                            }
                            .frame(maxWidth: .infinity)
                            .padding(.top, 36)
                        } else {
                            ForEach(shown) { row($0) }
                        }
                    } else {
                        ProgressView().controlSize(.small).padding(.top, 40)
                    }
                }
            }
            .frame(maxHeight: .infinity)
        }
        .onAppear { if let preloaded { stats = preloaded } }
        .task { if preloaded == nil { await load(force: false) } }
    }

    private func sortPill(_ title: String, selected: Bool, action: @escaping () -> Void) -> some View {
        Button {
            withAnimation(.easeInOut(duration: 0.14)) { action() }
        } label: {
            Text(title)
                .font(Theme.rounded(10, selected ? .semibold : .medium))
                .foregroundStyle(selected ? Theme.text : Theme.secondary)
                .padding(.horizontal, 7).padding(.vertical, 2.5)
                .background(selected ? Theme.surfaceStrong : Color.clear, in: Capsule())
                .contentShape(Capsule())
        }
        .buttonStyle(.plain)
    }

    private var subtitle: String {
        if loading && stats == nil { return L("查询中…", "Querying…") }
        let sortKey = (sortByCPU || !hasGPU) ? "CPU" : gpuLabel
        return stats == nil ? L("按需查询，不参与轮询", "On demand, not polled")
            : L("查询于 \(Format.relative(at)) · 按空闲 \(sortKey) 排序", "queried \(Format.relative(at)) · sorted by idle \(sortKey)")
    }

    /// 整个集群的加速卡名字（GPU / DCU / GPU/DCU）。
    private var gpuLabel: String { PartitionStat.label((stats ?? []).reduce(into: Set<String>()) { $0.formUnion($1.gpuKinds) }) }

    private func load(force: Bool) async {
        loading = true
        let r = await engine.fetchPartitions(host: host, force: force)
        stats = r.stats; at = r.at; error = r.error
        loading = false
    }

    private func total(_ label: String, _ idle: Int, _ all: Int, _ c: Color) -> some View {
        HStack(spacing: 5) {
            Text(label).font(Theme.rounded(10.5)).foregroundStyle(Theme.tertiary)
            Text("\(idle)").font(Theme.rounded(14, .semibold).monospacedDigit()).foregroundStyle(idle > 0 ? c : Theme.tertiary)
            Text("/ \(all)").font(Theme.rounded(10.5).monospacedDigit()).foregroundStyle(Theme.tertiary)
        }
    }

    private func row(_ p: PartitionStat) -> some View {
        VStack(alignment: .leading, spacing: 6) {
            HStack(spacing: 6) {
                Text(p.name).font(Theme.rounded(12.5, .semibold)).foregroundStyle(p.available ? Theme.text : Theme.tertiary)
                if p.isDefault {
                    Text(L("默认", "default")).font(Theme.rounded(8.5, .bold)).foregroundStyle(Theme.violet)
                        .padding(.horizontal, 5).padding(.vertical, 1.5).background(Capsule().fill(Theme.violet.opacity(0.15)))
                }
                if !p.available {
                    Text(L("已关闭", "down")).font(Theme.rounded(8.5, .bold)).foregroundStyle(Theme.coral)
                        .padding(.horizontal, 5).padding(.vertical, 1.5).background(Capsule().fill(Theme.coral.opacity(0.15)))
                }
                if !p.gpuModels.isEmpty {
                    Text(p.gpuModels.sorted().joined(separator: ", ")).font(Theme.mono(9.5)).foregroundStyle(Theme.tertiary)
                }
                Spacer()
                Text(nodeText(p)).font(Theme.rounded(10).monospacedDigit()).foregroundStyle(Theme.tertiary)
                if !p.timeLimit.isEmpty {
                    Text(L("上限 ", "limit ") + (p.timeLimit == "infinite" ? L("不限", "none") : p.timeLimit)).font(Theme.rounded(10).monospacedDigit())
                        .foregroundStyle(Theme.tertiary)
                }
            }
            HStack(spacing: 14) {
                if p.gpuTotal > 0 { meter(p.gpuLabel, p.gpuIdle, p.gpuTotal, Theme.cyan) }
                meter("CPU", p.cpuIdle, p.cpuTotal, Theme.mint)
            }
        }
        .padding(.horizontal, 12).padding(.vertical, 8)
        .background(RoundedRectangle(cornerRadius: 10, style: .continuous).fill(Theme.card))
        .opacity(p.available ? 1 : 0.6)
    }

    private func nodeText(_ p: PartitionStat) -> String {
        var s = L("节点 空闲 \(p.idleNodes) · 部分 \(p.mixNodes) · 满 \(p.allocNodes)", "nodes idle \(p.idleNodes) · mixed \(p.mixNodes) · full \(p.allocNodes)")
        if p.downNodes > 0 { s += L(" · 不可用 \(p.downNodes)", " · down \(p.downNodes)") }
        return s
    }

    private func meter(_ label: String, _ idle: Int, _ total: Int, _ c: Color) -> some View {
        HStack(spacing: 6) {
            Text(label).font(Theme.rounded(9.5, .semibold)).foregroundStyle(Theme.tertiary).fixedSize().frame(minWidth: 26, alignment: .leading)
            SlimBar(fraction: total > 0 ? Double(idle) / Double(total) : 0, fill: AnyShapeStyle(c), height: 5)
            Text(L("空闲 \(idle)/\(total)", "idle \(idle)/\(total)")).font(Theme.rounded(10.5, .medium).monospacedDigit())
                .foregroundStyle(idle > 0 ? Theme.secondary : Theme.tertiary)
                .frame(width: 92, alignment: .trailing)
        }
    }
}
