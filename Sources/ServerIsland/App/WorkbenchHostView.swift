import AppKit
import SwiftUI

/// 工作台单台服务器大屏详情页：完整操作栏、逐卡 GPU 与系统资源监控、状态筛选与全量任务表。
/// 全部复用 MonitorEngine 已采集的快照，不额外发起 SSH 请求。
struct WorkbenchHostView: View {
    let host: HostConfig
    let snap: HostSnapshot
    @ObservedObject var engine: MonitorEngine
    @ObservedObject var store: ConfigStore
    @ObservedObject var vm: IslandViewModel
    let query: String
    @State private var status = JobsFilter.Status.all
    @State private var starredOnly = false

    private var starredSet: Set<String> {
        Set(store.settings.starredJobs.filter { $0.hostID == host.id }.map(\.jobID))
    }

    private var filteredJobs: [RemoteJob] {
        let filter = JobsFilter(query: query, status: status, starredOnly: starredOnly)
        let starred = starredSet
        return MonitorEngine.starredFirst(snap.jobs) { starred.contains($0.id) }
            .filter { filter.matches($0, starred: starred.contains($0.id), hostName: host.displayName) }
    }

    var body: some View {
        VStack(spacing: 16) {
            if host.watchJobs && snap.lastUpdate != nil {
                WorkbenchJobFilters(hosts: [(host, snap)], engine: engine, query: query,
                                    status: $status, starredOnly: $starredOnly)
                    .opacity(host.paused || snap.health.isProblem ? 0.65 : 1)
            }
            ScrollViewReader { proxy in
                MaybeScroll {
                    VStack(alignment: .leading, spacing: 16) {
                        actionBar
                        if host.paused || snap.health.isProblem || !snap.warnings.isEmpty {
                            noticeBanner
                        }
                        if snap.lastUpdate != nil {
                            telemetrySection
                        }
                        jobsCard.id("jobs")
                    }
                    .padding(.bottom, 12)
                }
                .onChange(of: status) { _, value in
                    if value != .all { proxy.scrollTo("jobs", anchor: .top) }
                }
                .onChange(of: starredOnly) { _, value in
                    if value { proxy.scrollTo("jobs", anchor: .top) }
                }
            }
        }
    }

    // MARK: - 顶部状态与专属操作栏

    private var actionBar: some View {
        HStack(spacing: 10) {
            StatusDot(color: host.paused ? Theme.tertiary : Theme.color(for: snap.health), size: 8)
            KindBadge(kind: host.kind)
            HStack(spacing: 8) {
                if let latency = snap.latency {
                    Text("\(Int(latency * 1000)) ms").foregroundStyle(Theme.secondary)
                }
                if let updated = snap.lastUpdate {
                    if snap.latency != nil { Text("·").foregroundStyle(Theme.tertiary) }
                    TimelineView(.periodic(from: .now, by: 10)) { time in
                        Text((host.paused || snap.health.isProblem ? L("上次数据 ", "Last sample ") : L("更新于 ", "Updated ")) + Format.relative(updated, now: time.date))
                            .foregroundStyle(Theme.secondary)
                    }
                }
            }
            .font(Theme.rounded(12, .medium).monospacedDigit())
            .lineLimit(1)

            Spacer(minLength: 8)

            HStack(spacing: 6) {
                if case .needsLogin = snap.health {
                    if engine.loggingIn.contains(host.id) {
                        ProgressView().controlSize(.small)
                    } else {
                        actionPill(L("登录…", "Log In…"), icon: "key.fill", tint: Theme.amber, prominent: true) {
                            Task { _ = await engine.login(host) }
                        }
                    }
                }
                actionPill(L("终端", "Terminal"), icon: "terminal") {
                    SSHRunner.openShellInTerminal(host: host)
                }
                if host.kind == .slurm {
                    actionPill(L("分区", "Partitions"), icon: "square.grid.3x3.fill") {
                        vm.returnPage = nil
                        vm.page = .partitions(host: host.id)
                    }
                } else if host.kind == .direct {
                    actionPill(L("监听进程", "Watch"), icon: "eye") {
                        vm.returnPage = nil
                        vm.page = .picker(host: host.id)
                    }
                }
                actionPill(L("历史", "History"), icon: "clock.arrow.circlepath") {
                    vm.returnPage = nil
                    vm.page = .history(host: host.id)
                }
                hostIntervalMenu
                IslandIconButton(systemName: host.paused ? "play.fill" : "pause.fill",
                                 help: host.paused ? L("恢复自动刷新", "Resume Auto Refresh") : L("暂停自动刷新", "Pause Auto Refresh"),
                                 active: host.paused, activeTint: Theme.amber) {
                    engine.setPaused(host.id, !host.paused)
                }
                IslandIconButton(systemName: host.muted ? "bell.slash.fill" : "bell.fill",
                                 help: host.muted ? L("取消静音", "Unmute") : L("静音这台服务器", "Mute this server"),
                                 active: host.muted, activeTint: Theme.amber) {
                    engine.toggleMute(host.id)
                }
            }
        }
        .padding(.horizontal, 16).padding(.vertical, 12)
        .background(Theme.card, in: RoundedRectangle(cornerRadius: 14, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 14, style: .continuous).strokeBorder(Theme.cardBorder, lineWidth: 1))
        .shadow(color: Theme.cardShadow, radius: 6, y: 2)
    }

    private func actionPill(_ title: String, icon: String, tint: Color = Theme.text,
                            prominent: Bool = false, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            HStack(spacing: 5) {
                Image(systemName: icon).font(.system(size: 11, weight: .semibold))
                Text(title).font(Theme.rounded(11.5, .medium))
            }
            .foregroundStyle(prominent ? tint : Theme.text)
            .padding(.horizontal, 10).frame(height: 27)
            .background(prominent ? tint.opacity(0.16) : Theme.surface, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous)
                .strokeBorder(prominent ? tint.opacity(0.35) : Theme.hairline, lineWidth: 0.75))
            .contentShape(RoundedRectangle(cornerRadius: 8, style: .continuous))
        }
        .buttonStyle(.plain)
    }

    private var hostIntervalText: String {
        if host.paused { return L("暂停", "Paused") }
        let s = host.interval ?? store.settings.defaultInterval
        if host.interval == nil && !store.settings.autoRefresh { return L("手动", "Manual") }
        return s < 60 ? "\(s)s" : (s % 60 == 0 ? "\(s / 60)m" : "\(s)s")
    }

    private var hostIntervalMenu: some View {
        Menu {
            Button { engine.setHostInterval(host.id, nil) } label: {
                Label(L("跟随全局", "Global") + "（" + (store.settings.autoRefresh ? IntervalPicker.label(store.settings.defaultInterval) : L("仅手动", "manual")) + "）",
                      systemImage: host.interval == nil ? "checkmark" : "")
            }
            Divider()
            ForEach(IntervalMenu.presets, id: \.self) { s in
                Button { engine.setHostInterval(host.id, s) } label: {
                    Label(L("每 \(IntervalPicker.label(s))", "Every \(IntervalPicker.label(s))"), systemImage: host.interval == s ? "checkmark" : "")
                }
            }
        } label: {
            HStack(spacing: 4) {
                Image(systemName: host.paused ? "pause.fill" : "timer").font(.system(size: 10.5, weight: .semibold))
                Text(hostIntervalText).font(Theme.rounded(11.5, .medium).monospacedDigit())
            }
            .foregroundStyle(host.paused ? Theme.amber : Theme.text)
            .padding(.horizontal, 9).frame(height: 27)
            .background(host.paused ? Theme.amber.opacity(0.14) : Theme.surface, in: RoundedRectangle(cornerRadius: 8, style: .continuous))
            .overlay(RoundedRectangle(cornerRadius: 8, style: .continuous)
                .strokeBorder(host.paused ? Theme.amber.opacity(0.32) : Theme.hairline, lineWidth: 0.75))
        }
        .menuStyle(.button)
        .buttonStyle(.plain)
        .menuIndicator(.hidden)
        .fixedSize()
        .help(L("这台服务器的轮询间隔", "Refresh interval for this server"))
    }

    // MARK: - 异常 / 暂停 / 警告提示

    private var noticeBanner: some View {
        VStack(alignment: .leading, spacing: 8) {
            if host.paused {
                HStack(spacing: 10) {
                    Image(systemName: "pause.circle.fill").foregroundStyle(Theme.amber)
                    Text(L("已暂停这台服务器的自动刷新，可随时手动刷新或恢复。", "Auto refresh is paused for this server. Refresh manually or resume anytime."))
                        .font(Theme.rounded(12)).foregroundStyle(Theme.secondary)
                    Spacer()
                    actionPill(L("恢复刷新", "Resume"), icon: "play.fill", tint: Theme.mint, prominent: true) {
                        engine.setPaused(host.id, false)
                    }
                }
                .padding(.horizontal, 14).padding(.vertical, 10)
                .background(Theme.amber.opacity(0.08), in: RoundedRectangle(cornerRadius: 12))
                .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(Theme.amber.opacity(0.24), lineWidth: 1))
            }
            if snap.health.isProblem {
                let (msg, isLogin): (String, Bool) = {
                    switch snap.health {
                    case .needsLogin(let m): return (m, true)
                    case .error(let m): return (m, false)
                    default: return ("", false)
                    }
                }()
                let tint = isLogin ? Theme.amber : Theme.coral
                HStack(spacing: 10) {
                    Image(systemName: isLogin ? "key.fill" : "wifi.exclamationmark").foregroundStyle(tint)
                    Text(msg).font(Theme.rounded(12, .medium)).foregroundStyle(tint).lineLimit(2)
                    Spacer()
                    if isLogin {
                        actionPill(L("登录…", "Log In…"), icon: "key.fill", tint: Theme.amber, prominent: true) {
                            Task { _ = await engine.login(host) }
                        }
                    } else {
                        actionPill(L("重试连接", "Retry"), icon: "arrow.clockwise", tint: Theme.coral, prominent: true) {
                            engine.refresh(host.id)
                        }
                    }
                }
                .padding(.horizontal, 14).padding(.vertical, 10)
                .background(tint.opacity(0.09), in: RoundedRectangle(cornerRadius: 12))
                .overlay(RoundedRectangle(cornerRadius: 12).strokeBorder(tint.opacity(0.26), lineWidth: 1))
            }
            ForEach(snap.warnings, id: \.self) { warning in
                HStack(spacing: 8) {
                    Image(systemName: "exclamationmark.triangle.fill").foregroundStyle(Theme.amber)
                    Text(warning).font(Theme.rounded(11.5)).foregroundStyle(Theme.secondary).lineLimit(2)
                    Spacer()
                }
                .padding(.horizontal, 14).padding(.vertical, 8)
                .background(Theme.amber.opacity(0.07), in: RoundedRectangle(cornerRadius: 10))
            }
        }
    }

    // MARK: - 资源面板（系统 + 逐卡 GPU）

    @ViewBuilder
    private var telemetrySection: some View {
        let m = snap.metrics
        let hasSystem = (host.showCPU && m.cpuPercent != nil)
            || (host.showMemory && m.memoryFraction != nil)
            || (host.showDisk && !snap.disks.isEmpty)
        let hasGPU = host.showGPU && !snap.gpus.isEmpty
        if hasSystem || hasGPU {
            ViewThatFits(in: .horizontal) {
                HStack(alignment: .top, spacing: 14) {
                    if hasSystem {
                        systemCard
                            .frame(maxWidth: hasGPU ? 340 : .infinity, maxHeight: .infinity, alignment: .topLeading)
                    }
                    if hasGPU {
                        gpuCard
                            .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
                    }
                }
                .fixedSize(horizontal: false, vertical: true)
                VStack(spacing: 14) {
                    if hasSystem { systemCard }
                    if hasGPU { gpuCard }
                }
            }
        }
    }

    private var systemCard: some View {
        let m = snap.metrics
        return VStack(alignment: .leading, spacing: 14) {
            HStack {
                Text(L("系统资源", "System Resources")).font(Theme.rounded(14, .semibold))
                Spacer()
                if let cores = m.cores {
                    Text(L("\(cores) 核", "\(cores) cores"))
                        .font(Theme.rounded(11, .medium).monospacedDigit())
                        .foregroundStyle(Theme.secondary)
                }
                if let load = m.load1 {
                    Text(String(format: L("负载 %.2f", "Load %.2f"), load))
                        .font(Theme.rounded(11, .medium).monospacedDigit())
                        .foregroundStyle(Theme.secondary)
                }
            }
            if host.showCPU, let cpu = m.cpuPercent {
                resourceRow("CPU", fraction: cpu / 100, primary: "\(Int(cpu.rounded()))%",
                            detail: m.cores.map { L("\($0) 核", "\($0) cores") } ?? "",
                            tint: Theme.load(cpu / 100))
            }
            if host.showMemory, let mem = m.memoryFraction {
                let detail = "\(Format.bytes(m.memoryUsed ?? 0)) / \(Format.bytes(m.memoryTotal ?? 0))"
                resourceRow(L("内存", "Memory"), fraction: mem, primary: Format.percent(mem),
                            detail: detail, tint: Theme.load(mem))
            }
            if host.showDisk, !snap.disks.isEmpty {
                Rectangle().fill(Theme.hairline).frame(height: 1)
                VStack(alignment: .leading, spacing: 8) {
                    ForEach(snap.disks) { disk in
                        let free = Format.bytes(max(0, disk.totalKB - disk.usedKB) * 1024)
                        resourceRow(disk.mount, fraction: disk.fraction, primary: Format.percent(disk.fraction),
                                    detail: L("剩 ", "free ") + free,
                                    tint: disk.fraction >= store.settings.diskWarnThreshold ? Theme.coral : (disk.fraction >= 0.8 ? Theme.amber : Theme.blue),
                                    monoLabel: true)
                    }
                }
            }
        }
        .padding(16)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .background(Theme.card, in: RoundedRectangle(cornerRadius: 16, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 16, style: .continuous).strokeBorder(Theme.cardBorder, lineWidth: 1))
        .shadow(color: Theme.cardShadow, radius: 8, y: 2)
    }

    private func resourceRow(_ label: String, fraction: Double, primary: String, detail: String,
                             tint: Color, monoLabel: Bool = false) -> some View {
        VStack(alignment: .leading, spacing: 5) {
            HStack(alignment: .firstTextBaseline, spacing: 8) {
                Text(label)
                    .font(monoLabel ? Theme.mono(11.5, .medium) : Theme.rounded(12, .medium))
                    .foregroundStyle(Theme.secondary)
                    .lineLimit(1).truncationMode(.head)
                Spacer(minLength: 4)
                if !detail.isEmpty {
                    Text(detail).font(Theme.rounded(11).monospacedDigit()).foregroundStyle(Theme.tertiary)
                }
                Text(primary).font(Theme.rounded(13, .semibold).monospacedDigit()).foregroundStyle(Theme.text)
            }
            SlimBar(fraction: min(1, max(0, fraction)), fill: AnyShapeStyle(tint), height: 5)
        }
    }

    private var gpuCard: some View {
        let busyCount = snap.gpus.filter { $0.utilization > 5 || $0.memoryFraction > 0.1 }.count
        return VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text(L("GPU 状态", "GPUs")).font(Theme.rounded(14, .semibold))
                Text(L("\(busyCount)/\(snap.gpus.count) 使用中", "\(busyCount)/\(snap.gpus.count) busy"))
                    .font(Theme.rounded(11.5, .medium).monospacedDigit())
                    .foregroundStyle(busyCount == snap.gpus.count ? Theme.amber : Theme.mint)
                    .padding(.horizontal, 7).padding(.vertical, 2)
                    .background((busyCount == snap.gpus.count ? Theme.amber : Theme.mint).opacity(0.12), in: Capsule())
                Spacer()
                if let first = snap.gpus.first {
                    Text(GPUStat.shortName(first.name))
                        .font(Theme.rounded(11.5, .medium)).foregroundStyle(Theme.secondary).lineLimit(1)
                }
            }
            let columns = Array(repeating: GridItem(.flexible(), spacing: 10), count: snap.gpus.count > 1 ? 2 : 1)
            LazyVGrid(columns: columns, spacing: 10) {
                ForEach(snap.gpus) { gpu in
                    gpuItem(gpu)
                }
            }
        }
        .padding(16)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .background(Theme.card, in: RoundedRectangle(cornerRadius: 16, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 16, style: .continuous).strokeBorder(Theme.cardBorder, lineWidth: 1))
        .shadow(color: Theme.cardShadow, radius: 8, y: 2)
    }

    private func gpuItem(_ gpu: GPUStat) -> some View {
        let util = min(1, max(0, gpu.utilization / 100))
        let vram = min(1, max(0, gpu.memoryFraction))
        return VStack(alignment: .leading, spacing: 7) {
            HStack(spacing: 6) {
                Text("GPU \(gpu.index)").font(Theme.mono(11, .semibold)).foregroundStyle(Theme.text)
                if snap.gpus.count == 1 || gpu.name != snap.gpus.first?.name {
                    Text(GPUStat.shortName(gpu.name)).font(Theme.rounded(10.5)).foregroundStyle(Theme.tertiary).lineLimit(1)
                }
                Spacer(minLength: 4)
                if let temp = gpu.temperature {
                    Text("\(Int(temp))°C")
                        .font(Theme.rounded(10.5, .medium).monospacedDigit())
                        .foregroundStyle(temp >= 80 ? Theme.coral : Theme.secondary)
                }
            }
            HStack(spacing: 8) {
                Text(L("算力", "Util")).font(Theme.rounded(10.5)).foregroundStyle(Theme.tertiary)
                    .lineLimit(1).frame(width: 40, alignment: .leading)
                SlimBar(fraction: util, fill: AnyShapeStyle(Theme.progress), height: 5)
                Text("\(Int(gpu.utilization.rounded()))%").font(Theme.rounded(11, .semibold).monospacedDigit())
                    .foregroundStyle(Theme.text).frame(width: 36, alignment: .trailing)
            }
            HStack(spacing: 8) {
                Text(L("显存", "VRAM")).font(Theme.rounded(10.5)).foregroundStyle(Theme.tertiary)
                    .lineLimit(1).frame(width: 40, alignment: .leading)
                SlimBar(fraction: vram, fill: AnyShapeStyle(vram > 0.9 ? Theme.amber : Theme.violet), height: 5)
                Text(String(format: "%.1f/%.0fG", gpu.memoryUsedMB / 1024, gpu.memoryTotalMB / 1024))
                    .font(Theme.rounded(10.5, .medium).monospacedDigit())
                    .foregroundStyle(vram > 0.9 ? Theme.amber : Theme.secondary)
                    .frame(minWidth: 56, alignment: .trailing)
            }
        }
        .padding(11)
        .background(Theme.surface, in: RoundedRectangle(cornerRadius: 11, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 11, style: .continuous).strokeBorder(Theme.hairline, lineWidth: 0.75))
    }

    // MARK: - 任务表

    private var emptyMessage: String {
        if !host.watchJobs { return L("未开启任务监控", "Job monitoring is off") }
        if !snap.jobs.isEmpty { return L("没有匹配的任务", "No matching jobs") }
        if host.paused || snap.health.isProblem { return L("暂无最新任务数据", "No current job data") }
        if snap.lastUpdate == nil { return L("正在连接…", "Connecting…") }
        return L("当前没有运行或排队的任务", "No active or pending jobs")
    }

    private var jobsCard: some View {
        let rows = filteredJobs
        let stale = host.paused || snap.health.isProblem
        return VStack(spacing: 0) {
            HStack(spacing: 10) {
                Text(L("任务列表", "Jobs")).font(Theme.rounded(15, .semibold))
                Text(L("\(rows.count) 条", "\(rows.count) rows"))
                    .font(Theme.rounded(12.5, .medium).monospacedDigit()).foregroundStyle(Theme.secondary)
                Spacer()
                if status != .all || starredOnly {
                    actionPill(L("清除筛选", "Clear Filters"), icon: "xmark.circle") {
                        status = .all
                        starredOnly = false
                    }
                }
            }
            .padding(.bottom, 10)

            WorkbenchJobs.header

            if rows.isEmpty {
                VStack(spacing: 8) {
                    PetView(mood: .idle, size: 28)
                    Text(emptyMessage)
                        .font(Theme.rounded(12.5)).foregroundStyle(Theme.secondary)
                }
                .frame(maxWidth: .infinity).padding(.vertical, 32)
            } else {
                TimelineView(.periodic(from: .now, by: 1)) { time in
                    LazyVStack(spacing: 0) {
                        ForEach(rows) { job in
                            Rectangle().fill(Theme.hairline).frame(height: 1)
                            JobRowButton(job: job, kind: host.kind, now: time.date,
                                         sampledAt: stale ? nil : snap.lastUpdate,
                                         starred: starredSet.contains(job.id),
                                         onStar: { engine.toggleStar(hostID: host.id, job: job) },
                                         workbench: true) {
                                vm.pinnedJob = job
                                vm.returnPage = nil
                                vm.page = .job(host: host.id, job: job.id)
                            }
                            .frame(height: 50)
                            .opacity(stale ? 0.55 : 1)
                        }
                    }
                }
            }
        }
        .padding(18)
        .background(Theme.card, in: RoundedRectangle(cornerRadius: 16, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 16, style: .continuous).strokeBorder(Theme.cardBorder, lineWidth: 1))
        .shadow(color: Theme.cardShadow, radius: 8, y: 2)
    }
}
