import AppKit
import SwiftUI

/// `--render-preview <dir>`：用演示数据把各状态渲染成 PNG，便于检查视觉效果。
@MainActor
enum PreviewRenderer {
    static func render(to dir: String, language: AppLanguage = .zh) {
        let url = URL(fileURLWithPath: (dir as NSString).expandingTildeInPath, isDirectory: true)
        try? FileManager.default.createDirectory(at: url, withIntermediateDirectories: true)
        IslandPreview.active = true
        // SI_BARE=1：所有刘海和页面截图都不画桌面（README 截图用，见 scripts/readme_assets.sh）
        let bareAll = ProcessInfo.processInfo.environment["SI_BARE"] == "1"

        let store = ConfigStore(persist: false)
        store.settings.language = language
        store.settings = DemoData.settings()
        store.settings.language = language
        let engine = MonitorEngine(store: store, demo: true)
        for host in store.settings.hosts {
            engine.setPreviewSnapshot(DemoData.snapshot(for: host, tick: 3, previous: HostSnapshot()), for: host.id)
        }
        // 演示关注：每台有任务的服务器关注一个排在后面的任务（关注的任务排到前面）
        for host in store.settings.hosts {
            if let j = engine.snapshots[host.id]?.jobs.dropFirst().first(where: { $0.arrayJobID == nil || $0.array != nil }) {
                engine.toggleStar(hostID: host.id, job: j)
            }
        }
        // 第二台机器演示"需要登录"的状态。
        var login = HostConfig(alias: "lab-old", displayName: "旧集群", kind: .slurm)
        login.auth = .interactive
        let geometry = NotchGeometry(notchWidth: 185, notchHeight: 32, hasNotch: true,
                                     screenFrame: NSRect(x: 0, y: 0, width: 1512, height: 982))

        /// bare：不画桌面，只留黑色的岛（透明背景），README 截图用，之后裁掉透明边。
        func shot(_ name: String, hovering: Bool, width: CGFloat = 820, height: CGFloat,
                  bare: Bool = false, floating: Bool = false, agentMode: Bool = false,
                  agentTab: AgentIslandPage.Tab = .usage, wingsOnLeft: Bool = false) {
            let vm = IslandViewModel()
            vm.geometry = floating
                ? NotchGeometry(notchWidth: 0, notchHeight: 32, hasNotch: false, screenFrame: geometry.screenFrame)
                : geometry
            vm.geometry.wingsOnLeft = wingsOnLeft
            vm.floating = floating
            vm.hovering = hovering
            vm.isAgentMode = agentMode
            vm.agentTab = agentTab
            let view = ZStack {
                if !(bare || bareAll) {
                    Desktop(notchWidth: floating ? 0 : geometry.notchWidth, notchHeight: geometry.notchHeight)
                }
                VStack(spacing: 4) {
                    if floating && hovering { Spacer().frame(height: 45) }
                    if !floating || hovering || engine.currentEvent != nil {
                        IslandRootView(vm: vm, engine: engine, store: store)
                    }
                    if floating {
                        DesktopPetView(engine: engine, store: store, motion: DesktopPetMotion(), agentOverride: agentMode ? true : false)
                    }
                    if floating && hovering { Spacer().frame(height: 24) }
                }
            }
            .frame(width: width, height: height)
            .transaction { $0.disablesAnimations = true }
            let renderer = ImageRenderer(content: view)
            renderer.scale = 2
            if let img = renderer.nsImage, let tiff = img.tiffRepresentation,
               let png = NSBitmapImageRep(data: tiff)?.representation(using: .png, properties: [:]) {
                try? png.write(to: url.appendingPathComponent(name + ".png"))
                print("wrote \(name).png")
            }
        }

        // 宠物表情一览（像素 + 薄荷软糖，保留既有预览文件名）
        let pets = HStack(spacing: 28) {
            ForEach([PetMood.idle, .working, .waiting, .happy, .sad, .worried, .sprint, .wave, .training, .sparkle, .bubble, .sprout, .flower, .music, .coffee, .moon], id: \.self) { m in
                VStack(spacing: 10) {
                    PetView(mood: m, size: 56, animated: false)
                    Text("\(String(describing: m))").font(.system(size: 12, design: .monospaced)).foregroundStyle(.white.opacity(0.6))
                }
            }
        }
        .padding(30).background(Color.black)
        let pr = ImageRenderer(content: pets); pr.scale = 2
        if let img = pr.nsImage, let tiff = img.tiffRepresentation,
           let png = NSBitmapImageRep(data: tiff)?.representation(using: .png, properties: [:]) {
            try? png.write(to: url.appendingPathComponent("pets.png"))
        }

        let moods3D: [(PetMood, PetRole, String, Double)] = [
            (.idle, .server, "idle", -0.24),
            (.working, .server, "working", -0.22),
            (.happy, .server, "happy", 0.24),
            (.sad, .server, "sad", -0.18),
            (.sprint, .server, "sprint", -0.30),
            (.wave, .server, "wave", -0.20),
            (.coffee, .server, "coffee", -0.24),
            (.music, .server, "music", 0.22),
            (.flower, .server, "flower", -0.22),
            (.sprout, .server, "sprout", 0.20),
            (.moon, .server, "moon", -0.22),
            (.working, .agent, "agent", 0.28),
        ]
        let scenes3D: [(PetMood, Tako3DScene, String)] = [
            (.working, .serverRack, "rack"),
            (.waiting, .hourglass, "hourglass"),
            (.happy, .printer, "printer"),
            (.sad, .rackCrash, "crash"),
        ]
        let pets3D = VStack(spacing: 18) {
            HStack(spacing: 20) {
                ForEach(0..<6, id: \.self) { i in
                    let item = moods3D[i]
                    VStack(spacing: 8) {
                        Tako3DView(mood: item.0, role: item.1, size: 76, tick: 3, yaw: item.3, pitch: 0.26)
                        Text(item.2).font(.system(size: 12, design: .monospaced)).foregroundStyle(.white.opacity(0.7))
                    }
                }
            }
            HStack(spacing: 20) {
                ForEach(6..<12, id: \.self) { i in
                    let item = moods3D[i]
                    VStack(spacing: 8) {
                        Tako3DView(mood: item.0, role: item.1, size: 76, tick: 3, yaw: item.3, pitch: 0.26)
                        Text(item.2).font(.system(size: 12, design: .monospaced)).foregroundStyle(.white.opacity(0.7))
                    }
                }
            }
            HStack(spacing: 20) {
                ForEach(0..<scenes3D.count, id: \.self) { i in
                    let item = scenes3D[i]
                    VStack(spacing: 8) {
                        Tako3DView(mood: item.0, role: .server, scene: item.1, size: 76, tick: 3, yaw: -0.16, pitch: 0.13)
                        Text(item.2).font(.system(size: 12, design: .monospaced)).foregroundStyle(.white.opacity(0.7))
                    }
                }
            }
        }
        .padding(28).background(Color(red: 0.08, green: 0.09, blue: 0.13))
        let pr3d = ImageRenderer(content: pets3D); pr3d.scale = 2
        if let img = pr3d.nsImage, let tiff = img.tiffRepresentation,
           let png = NSBitmapImageRep(data: tiff)?.representation(using: .png, properties: [:]) {
            try? png.write(to: url.appendingPathComponent("pets-3d.png"))
        }

        // 软糖桌宠、徽章、贴右边偷看与浅色桌面
        let petDemo = VStack(spacing: 16) {
            HStack(spacing: 24) {
                DesktopPetView(engine: engine, store: store, motion: DesktopPetMotion(), agentOverride: false,
                               previewBubble: PetBubble(icon: "checkmark", text: L("完成", "Done"), tint: Theme.mint, expiresAt: .distantFuture))
                DesktopPetView(engine: engine, store: store, motion: DesktopPetMotion(), agentOverride: true,
                               previewBubble: PetBubble(icon: "heart.fill", text: "", tint: Color(red: 1, green: 0.48, blue: 0.65), expiresAt: .distantFuture))
                DesktopPetView(engine: engine, store: store, motion: DesktopPetMotion(), agentOverride: false, previewPeek: .right)
                    .overlay(Rectangle().fill(Color.white.opacity(0.25)).frame(width: 1), alignment: .trailing)
            }
            .padding(20).background(Color(red: 0.10, green: 0.12, blue: 0.18), in: RoundedRectangle(cornerRadius: 14))

            HStack(spacing: 24) {
                DesktopPetView(engine: engine, store: store, motion: DesktopPetMotion(), agentOverride: false)
                DesktopPetView(engine: engine, store: store, motion: DesktopPetMotion(), agentOverride: false, previewPeek: .right)
                    .overlay(Rectangle().fill(Color.black.opacity(0.18)).frame(width: 1), alignment: .trailing)
                PetView(mood: .idle, size: 52, animated: false, showGlow: false)
                    .frame(width: 78, height: 78)
            }
            .padding(20).background(Color.white, in: RoundedRectangle(cornerRadius: 14))
        }
        .padding(20).background(Color(red: 0.08, green: 0.09, blue: 0.13))
        let pdr = ImageRenderer(content: petDemo); pdr.scale = 2
        if let img = pdr.nsImage, let tiff = img.tiffRepresentation,
           let png = NSBitmapImageRep(data: tiff)?.representation(using: .png, properties: [:]) {
            try? png.write(to: url.appendingPathComponent("desktop-pet-3d.png"))
        }

        shot("collapsed", hovering: false, height: 120)
        shot("collapsed-left", hovering: false, width: 1080, height: 120, wingsOnLeft: true)
        shot("agents-collapsed-left", hovering: false, width: 1080, height: 120, agentMode: true, wingsOnLeft: true)
        engine.currentEvent = IslandEvent(kind: .finished, title: L("NEP 训练完成", "NEP training finished"),
                                          subtitle: L("20,000 代 · nep-train", "20,000 gen · nep-train"),
                                          hostName: L("4090 工作站", "4090 Workstation"))
        shot("toast", hovering: false, height: 150)
        engine.currentEvent = IslandEvent(kind: .failed, title: L("aimd_LGPS_1200K 超时", "aimd_LGPS_1200K timed out"),
                                          subtitle: L("Timeout · 用时 48:00:00", "Timeout · took 48:00:00"),
                                          hostName: L("HPC 集群", "HPC Cluster"))
        shot("toast-failed", hovering: false, height: 150)
        engine.currentEvent = nil
        shot("expanded", hovering: true, height: 560)
        let petDim = store.settings.petSize.windowSize
        shot("desktop-pet", hovering: false, width: petDim, height: petDim, bare: true, floating: true)
        shot("desktop-pet-panel", hovering: true, height: 700, floating: true)

        // README 动图用的三帧：同一尺寸的 收起 → 完成提示 → 展开（scripts/readme_gif.sh 拼成 GIF）
        shot("gif-1-collapsed", hovering: false, height: 560)
        engine.currentEvent = IslandEvent(kind: .finished, title: L("NEP 训练完成", "NEP training finished"),
                                          subtitle: L("20,000 代 · nep-train", "20,000 gen · nep-train"),
                                          hostName: L("4090 工作站", "4090 Workstation"))
        shot("gif-2-toast", hovering: false, height: 560)
        engine.currentEvent = nil
        shot("gif-3-expanded", hovering: true, height: 560)

        // 二级页面
        func page(_ name: String, _ content: some View, bare: Bool = false, height: CGFloat = IslandLayout.pageHeight) {
            let g = geometry
            let w = IslandLayout.spec(mode: .expanded, geometry: g, contentHeight: height).size.width
            let v = ZStack(alignment: .top) {
                if !(bare || bareAll) { Desktop(notchWidth: g.notchWidth, notchHeight: g.notchHeight) }
                VStack(spacing: 0) {
                    Color.clear.frame(height: g.notchHeight + IslandLayout.topGap)
                    content.frame(height: height, alignment: .top).clipped()
                    Color.clear.frame(height: IslandLayout.bottomPad)
                }
                .padding(.horizontal, IslandLayout.sidePad + 14)
                .frame(width: w)
                .background(NotchShape(topRadius: 14, bottomRadius: 26).fill(Color.black))
            }
            .frame(width: 820, height: g.notchHeight + height + 60)
            .environment(\.colorScheme, .dark)
            let r = ImageRenderer(content: v); r.scale = 2
            if let img = r.nsImage, let tiff = img.tiffRepresentation,
               let png = NSBitmapImageRep(data: tiff)?.representation(using: .png, properties: [:]) {
                try? png.write(to: url.appendingPathComponent(name + ".png"))
            }
        }
        var slurmHost = store.settings.hosts[0]; slurmHost.allowCancel = true
        let job = engine.snapshots[slurmHost.id]!.jobs[0]
        var detail = JobDetail()
        let dir = DemoData.home + "/Li3PS4/aimd-900K"
        detail.fields = [(L("状态", "State"), "RUNNING"), (L("已运行", "Elapsed"), "10:07:00"), (L("时间上限", "Time limit"), "2-00:00:00"),
                         (L("分区", "Partition"), "cpu"), (L("节点", "Nodes"), "cn[012-013]"),
                         (L("资源", "Resources"), "cpu=128,mem=480G,node=2"), (L("工作目录", "Directory"), dir)]
        detail.stdout.path = dir + "/slurm-8812044.out"
        var vaspLog: [String] = []
        for step in 1238...1240 {
            vaspLog += ["       N       E                     dE             d eps       ncg     rms          rms(c)",
                        "RMM:   1    -0.51234\(step % 7)E+03   -0.21E-02   -0.34E-03  1520   0.62E-01",
                        "RMM:   2    -0.51235\(step % 5)E+03   -0.32E-04   -0.12E-04   980   0.11E-01    0.45E-02",
                        "RMM:   3    -0.51235\(step % 9)E+03   -0.48E-06   -0.21E-06   960   0.17E-02",
                        String(format: "%5d T=  %4d. E= -.4987%04dE+03 F= -.5123%04dE+03 E0= -.5123%04dE+03  EK= 0.13358E+02 SP= 0.00E+00 SK= 0.00E+00",
                               step, 890 + step % 23, step % 9973, step % 9871, step % 9871),
                        "bond charge predicted"]
        }
        detail.stdout.lines = Array(vaspLog.suffix(8))
        detail.stderr = .init(path: dir + "/slurm-8812044.err", lines: [])
        page("detail", JobDetailPage(host: slurmHost, job: job, sampledAt: Date(), stillListed: true, engine: engine,
                                     onBack: {}, openSettings: {}, preloaded: detail))
        page("detail-confirm", JobDetailPage(host: slurmHost, job: job, sampledAt: Date(), stillListed: true, engine: engine,
                                             onBack: {}, openSettings: {}, preloaded: detail, previewStage: .confirm(force: false)))
        let now = Date()
        let demoHistoryEntries = [
            HistoryEntry(id: "8811990", name: "relax_Li3PS4_pbe", state: "COMPLETED", elapsed: 7_412, endedAt: now.addingTimeInterval(-1_800), exitCode: "0:0",
                         dir: "/home/demo/projects/Li3PS4/relax"),
            HistoryEntry(id: "8811987", name: "phonon_LiCoO2_222", state: "OUT_OF_MEMORY", elapsed: 2_538, endedAt: now.addingTimeInterval(-5_400), exitCode: "0:125",
                         dir: "/home/demo/projects/LiCoO2/phonon_222",
                         errorTail: "slurmstepd: error: Detected 1 oom_kill event in StepId=8811987.batch.\nMemory cgroup out of memory: Killed process 41208 (vasp_std)"),
            HistoryEntry(id: "8811950", name: "scf_LiCoO2_kmesh", state: "COMPLETED", elapsed: 3_301, endedAt: now.addingTimeInterval(-14_000), exitCode: "0:0"),
            HistoryEntry(id: "8811901", name: "neb_Li_vacancy", state: "CANCELLED by 1000", elapsed: 412, endedAt: now.addingTimeInterval(-30_000), exitCode: "0:15"),
            HistoryEntry(id: "8811877", name: "aimd_LGPS_1200K", state: "TIMEOUT", elapsed: 172_800, endedAt: now.addingTimeInterval(-60_000), exitCode: "0:0",
                         errorTail: "slurmstepd: error: *** JOB 8811877 ON cn014 CANCELLED AT 2026-12-08T04:12:00 DUE TO TIME LIMIT ***"),
            HistoryEntry(id: "8810412", name: "nep_train_LiF", state: HistoryEntry.endedUnknown, elapsed: 86_400, endedAt: now.addingTimeInterval(-3 * 86_400),
                         note: L("ServerIsland 未运行时结束", "ended while ServerIsland wasn't running"), dir: "/home/demo/nep/LiF"),
        ]
        page("history", HistoryPage(host: slurmHost, engine: engine, onBack: {}, preloaded: demoHistoryEntries))
        for e in demoHistoryEntries.reversed() { engine.history.record(slurmHost.id, e) }
        engine.history.record(store.settings.hosts[1].id,
                              HistoryEntry(id: "31009", name: "nep_train_LLZO", state: "COMPLETED", elapsed: 18_400,
                                           endedAt: now.addingTimeInterval(-900), dir: "/home/demo/Li3PS4/nep-train"))

        // 工作台用离屏窗口，检查深浅双主题下的卡片、单机大屏、预计完成时间轴/日历和 Agent 页面。
        IslandPreview.active = false
        let workbench = WorkbenchWindow(engine: engine, store: store)
        workbench.setFrameOrigin(NSPoint(x: -5000, y: -5000))
        workbench.orderFrontRegardless()
        func wbShot(_ name: String, theme: WorkbenchTheme, width: CGFloat = 1160, height: CGFloat = 790,
                    configure: () -> Void) {
            store.settings.workbenchTheme = theme
            workbench.appearance = theme.nsAppearance
            workbench.setContentSize(NSSize(width: width, height: height))
            configure()
            for _ in 0..<10 { RunLoop.main.run(until: Date().addingTimeInterval(0.05)) }
            if let view = workbench.contentView, let rep = view.bitmapImageRepForCachingDisplay(in: view.bounds) {
                view.cacheDisplay(in: view.bounds, to: rep)
                try? rep.representation(using: .png, properties: [:])?.write(
                    to: url.appendingPathComponent(name + ".png"))
            }
        }
        let gpuHostID = store.settings.hosts.count > 1 ? store.settings.hosts[1].id : store.settings.hosts[0].id
        for (suffix, theme) in [("", WorkbenchTheme.dark), ("-light", WorkbenchTheme.light)] {
            wbShot("workbench-server" + suffix, theme: theme) {
                workbench.vm.isAgentMode = false
                workbench.vm.workbenchHost = nil
                workbench.vm.page = .list
            }
            wbShot("workbench-host" + suffix, theme: theme) {
                workbench.vm.isAgentMode = false
                workbench.vm.workbenchHost = gpuHostID
                workbench.vm.page = .list
            }
            wbShot("workbench-jobs" + suffix, theme: theme) {
                workbench.vm.workbenchHost = nil
                workbench.vm.jobsFilter = JobsFilter()
                workbench.vm.page = .jobs
            }
            wbShot("workbench-schedule" + suffix, theme: theme) {
                workbench.vm.isAgentMode = false
                workbench.vm.workbenchHost = nil
                workbench.vm.jobsFilter = JobsFilter(timeline: true)
                workbench.vm.workbenchScheduleMode = .timeline
                workbench.vm.page = .jobs
            }
            wbShot("workbench-schedule-cal" + suffix, theme: theme) {
                workbench.vm.isAgentMode = false
                workbench.vm.workbenchHost = nil
                workbench.vm.jobsFilter = JobsFilter(timeline: true)
                workbench.vm.workbenchScheduleMode = .calendar
                workbench.vm.page = .jobs
            }
            wbShot("workbench-agent" + suffix, theme: theme) {
                workbench.vm.isAgentMode = true
                workbench.vm.workbenchHost = nil
                workbench.vm.page = .list
            }
        }
        wbShot("workbench-server-narrow", theme: .light, width: 900, height: 600) {
            workbench.vm.isAgentMode = false
            workbench.vm.workbenchHost = nil
            workbench.vm.page = .list
        }
        wbShot("workbench-jobs-narrow", theme: .light, width: 900, height: 600) {
            workbench.vm.jobsFilter = JobsFilter(status: .pending)
            workbench.vm.page = .jobs
        }
        wbShot("workbench-agent-narrow", theme: .dark, width: 900, height: 600) {
            workbench.vm.isAgentMode = true
            workbench.vm.workbenchHost = nil
            workbench.vm.page = .list
        }
        let originalCosts = engine.costs.entries
        let billingEnabled = store.settings.billingEnabled
        store.settings.billingEnabled = true
        engine.costs.replaceAll(DemoData.costEntries(host: slurmHost.id))
        wbShot("workbench-costs", theme: .dark) {
            workbench.vm.isAgentMode = false
            workbench.vm.page = .costs
        }
        wbShot("workbench-history", theme: .dark) {
            workbench.vm.jobsInitialHistory = true
            workbench.vm.jobsFilter = JobsFilter()
            workbench.vm.page = .jobs
        }
        if let original = engine.snapshots[slurmHost.id] {
            var sample = original
            sample.disks.append(DiskStat(mount: "/scratch", usedKB: 98, totalKB: 100))
            if let index = sample.jobs.firstIndex(where: { $0.app != nil }) {
                sample.jobs[index].app?.updatedAt = now.addingTimeInterval(-86_400)
            }
            engine.setPreviewSnapshot(sample, for: slurmHost.id)
            wbShot("workbench-attention", theme: .light) {
                workbench.vm.jobsInitialHistory = false
                workbench.vm.jobsFilter = JobsFilter(focus: true)
            }
            engine.setPreviewSnapshot(original, for: slurmHost.id)
        }
        engine.costs.replaceAll(originalCosts)
        store.settings.billingEnabled = billingEnabled
        store.settings.workbenchTheme = .system
        workbench.close()
        IslandPreview.active = true
        page("jobs", AllJobsPage(engine: engine, store: store, filter: .constant(JobsFilter()), onBack: {}, onOpen: { _, _ in }))
        page("jobs-calendar-28", AllJobsPage(engine: engine, store: store, filter: .constant(JobsFilter(timeline: true, horizon: 28)), onBack: {}, onOpen: { _, _ in }))
        page("jobs-timeline", AllJobsPage(engine: engine, store: store, filter: .constant(JobsFilter(timeline: true)), onBack: {}, onOpen: { _, _ in }))
        page("jobs-history", AllJobsPage(engine: engine, store: store, filter: .constant(JobsFilter()), onBack: {}, onOpen: { _, _ in }, initialShowHistory: true))
        page("jobs-starred", AllJobsPage(engine: engine, store: store, filter: .constant(JobsFilter(status: .running, starredOnly: true)),
                                         onBack: {}, onOpen: { _, _ in }))
        page("jobs-empty", AllJobsPage(engine: engine, store: store, filter: .constant(JobsFilter(query: "zzz", host: slurmHost.id)),
                                       onBack: {}, onOpen: { _, _ in }))
        shot("agents", hovering: true, height: 560, agentMode: true)
        page("agents-perf", AgentIslandPage(engine: engine, initialShowPerf: true), height: IslandLayout.agentHeight)
        shot("agents-sessions", hovering: true, height: 560, agentMode: true, agentTab: .sessions)
        shot("agents-collapsed", hovering: false, height: 120, agentMode: true)
        shot("agents-pet", hovering: true, height: 620, floating: true, agentMode: true)
        if let starredJob = engine.snapshots[slurmHost.id]?.jobs.first(where: { engine.isStarred(slurmHost.id, $0.id) }) {
            page("detail-starred", JobDetailPage(host: slurmHost, job: starredJob, sampledAt: Date(), stillListed: true, engine: engine,
                                                 onBack: {}, openSettings: {}, preloaded: detail))
        }

        // 设置窗口（离屏窗口 + cacheDisplay，不需要屏幕录制权限）
        func settingsShot(_ name: String, _ page: SettingsPage, dark: Bool, height: CGFloat = 640, campusOnly: Bool = false) {
            let w = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 880, height: height), styleMask: [.titled, .fullSizeContentView],
                             backing: .buffered, defer: false)
            w.appearance = NSAppearance(named: dark ? .darkAqua : .aqua)
            w.titlebarAppearsTransparent = true
            let hv = NSHostingView(rootView: Group {
                if campusOnly {
                    Form { CampusNetworkSection(link: DisplayLink(engine: engine, store: store)) }.formStyle(.grouped)
                } else {
                    SettingsView(store: store, engine: engine, initial: page)
                }
            })
            w.contentView = hv
            w.setFrameOrigin(NSPoint(x: -5000, y: -5000))
            w.orderFrontRegardless()
            for _ in 0..<30 { RunLoop.main.run(until: Date().addingTimeInterval(0.05)) }
            hv.layoutSubtreeIfNeeded()
            if let rep = hv.bitmapImageRepForCachingDisplay(in: hv.bounds) {
                hv.cacheDisplay(in: hv.bounds, to: rep)
                try? rep.representation(using: .png, properties: [:])?.write(to: url.appendingPathComponent(name + ".png"))
            }
            w.orderOut(nil)
        }
        store.settings.hosts[0].auth = .interactive
        settingsShot("settings-general", .general, dark: true)
        // 自动更新的几种状态（自查用）
        let demoRelease = UpdateChecker.Release(version: "0.3.0", pageURL: AppLinks.repo, downloadURL: AppLinks.repo,
                                                notes: "- 一键更新\n- 服务器排序", digest: "0", size: 5_213_343)
        for (name, st) in [("available", UpdateChecker.State.available(demoRelease)), ("downloading", .downloading(demoRelease)),
                           ("failed", .installFailed(demoRelease, L("请先把 ServerIsland 拖到“应用程序”文件夹再更新", "Move ServerIsland to the Applications folder first")))] {
            UpdateChecker.shared.setPreviewState(st)
            settingsShot("settings-update-" + name, .general, dark: true, height: 420)
        }
        UpdateChecker.shared.setPreviewState(.idle)
        settingsShot("settings-host", .host(store.settings.hosts[0].id), dark: true)
        // 整页（自查用：页面下方的目录过滤、日志保留、状态栏自定义等）
        store.settings.displayMode = .statusBar
        store.settings.quietHours = true
        store.settings.alertStalled = true
        settingsShot("settings-general-full", .general, dark: true, height: 2250)
        store.settings.displayMode = .island
        store.settings.alertStalled = false
        store.settings.quietHours = false
        // 副屏页（打开"外接副屏"后才出现；没有连接时板子设置那组不显示）
        store.settings.usbDisplay = true
        engine.displayLink = DisplayLink(engine: engine, store: store)
        settingsShot("settings-display", .display, dark: true, height: 2600)
        settingsShot("settings-campus", .display, dark: true, height: 1000, campusOnly: true)
        store.settings.usbDisplay = false
        store.settings.agentDesktopAlerts = true
        settingsShot("settings-agents", .agents, dark: true, height: 830)
        store.settings.agentDesktopAlerts = false
        store.settings.hosts[0].pathFilter = "~/projects/LiCoO2"
        settingsShot("settings-host-full", .host(store.settings.hosts[0].id), dark: true, height: 3600)
        store.settings.hosts[0].pathFilter = ""
        settingsShot("settings-host-light", .host(store.settings.hosts[1].id), dark: false)
        store.settings.language = .en
        settingsShot("settings-host-en", .host(store.settings.hosts[1].id), dark: true)
        shot("expanded-en", hovering: true, height: 560)
        store.settings.language = language

        page("partitions", PartitionsPage(host: slurmHost, engine: engine, onBack: {}, preloaded: [
            PartitionStat(name: "cpu", isDefault: true, available: true, timeLimit: "7-00:00:00", nodes: 120, idleNodes: 18, mixNodes: 22,
                          allocNodes: 78, downNodes: 2, cpuIdle: 2_960, cpuTotal: 15_360),
            PartitionStat(name: "gpu-v100", available: true, timeLimit: "3-00:00:00", nodes: 24, idleNodes: 2, mixNodes: 6, allocNodes: 16,
                          cpuIdle: 210, cpuTotal: 1_152, gpuIdle: 19, gpuTotal: 96, gpuModels: ["V100-SXM2"]),
            PartitionStat(name: "gpu-a100", available: true, timeLimit: "2-00:00:00", nodes: 8, mixNodes: 3, allocNodes: 5,
                          cpuIdle: 64, cpuTotal: 512, gpuIdle: 5, gpuTotal: 64, gpuModels: ["A100-SXM4"]),
            PartitionStat(name: "bigmem", available: true, timeLimit: "7-00:00:00", nodes: 4, idleNodes: 3, allocNodes: 1,
                          cpuIdle: 384, cpuTotal: 512),
            PartitionStat(name: "debug", available: true, timeLimit: "00:30:00", nodes: 2, idleNodes: 2, cpuIdle: 128, cpuTotal: 128),
        ]))
        page("partitions-dcu", PartitionsPage(host: slurmHost, engine: engine, onBack: {}, preloaded: [
            PartitionStat(name: "dcu", isDefault: true, available: true, timeLimit: "7-00:00:00", nodes: 64, idleNodes: 4, mixNodes: 10,
                          allocNodes: 50, cpuIdle: 420, cpuTotal: 2_048, gpuIdle: 38, gpuTotal: 256, gpuModels: ["Hygon"], gpuKinds: ["dcu"]),
            PartitionStat(name: "cpu", available: true, timeLimit: "7-00:00:00", nodes: 40, idleNodes: 6, mixNodes: 8, allocNodes: 26,
                          cpuIdle: 310, cpuTotal: 1_280),
        ]))
        // 打开"允许取消"：否则底部的"去设置"链接按钮在离屏渲染里画不出来（显示成黄色方块）
        var nepHost = store.settings.hosts[1]; nepHost.allowCancel = true
        if let nepJob = engine.snapshots[nepHost.id]?.jobs.first {
            // 模拟一条下降的 loss 曲线（带一点波动）
            // 只画到当前的 7,800 代，末尾的值和上方的 Loss 字段一致
            let rows: [[Double]] = (1...78).map { k in
                let g = Double(k * 100), d = exp(-Double(k) / 14)
                let wob = 1 + 0.03 * sin(Double(k) * 0.9) * (1 - Double(k) / 90)
                return [g, (0.1808 + 0.8 * d) * wob, 0, 0, (0.00071 + 0.02 * d) * wob, (0.0705 + 0.35 * d) * wob, (0.01112 + 0.05 * d) * wob]
            }
            // NEP 的屏幕输出（每 100 代一行）
            var nepDetail = JobDetail()
            nepDetail.stdout.path = DemoData.home + "/Li3PS4/nep-train/nep.log"
            nepDetail.stdout.lines = ["Step     Total-Loss  L1Reg-Loss  L2Reg-Loss  RMSE-E-Train  RMSE-F-Train  RMSE-V-Train"]
                + (0..<5).map { k -> String in
                    let gen = 7_400 + k * 100, d = Double(4 - k) * 0.0006
                    return String(format: "%-8d %10.5f  %10.5f  %10.5f  %12.5f  %12.5f  %12.5f",
                                  gen, 0.1815 + d, 0.0451 + d / 9, 0.0647 + d / 7, 0.00074 + d / 60, 0.07098 + d / 2, 0.01131 + d / 8)
                }
            page("detail-nep", JobDetailPage(host: nepHost, job: nepJob, sampledAt: Date(), stillListed: true, engine: engine,
                                             onBack: {}, openSettings: {}, preloaded: nepDetail,
                                             preloadedCurves: [AppCurves.curve(.loss(path: "", kind: .nep), rows: rows)].compactMap { $0 }))
            var relaxApp = AppProgress(kind: .vasp, dir: DemoData.home + "/LiCoO2/relax-hse"); relaxApp.vaspMode = .relax; relaxApp.current = 23
            var relaxJob = RemoteJob(id: "31022", name: "vasp_std", state: .running, source: .process)
            relaxJob.app = relaxApp; relaxJob.message = relaxApp.title + " · " + relaxApp.summary
            let eRows: [[Double]] = (1...23).map { k -> [Double] in
                let x = Double(k)
                return [x, -432.1 - 3.2 * (1.0 - exp(-x / 5.0))]
            }
            let fRows: [[Double]] = (1...23).map { k -> [Double] in
                let x = Double(k)
                let f: Double = 1.8 * exp(-x / 4.5) + 0.012 + 0.004 * sin(x)
                return [0, f]
            }
            let relaxCurves: [AppCurve] = [AppCurves.curve(.vaspEnergy(path: ""), rows: eRows),
                                           AppCurves.curve(.vaspForce(path: ""), rows: fRows, extra: ["ediffg": "-0.02"])].compactMap { $0 }
            page("detail-vasp", JobDetailPage(host: nepHost, job: relaxJob, sampledAt: Date(), stillListed: true, engine: engine,
                                              onBack: {}, openSettings: {}, preloaded: JobDetail(),
                                              preloadedCurves: relaxCurves))
            // 共轭梯度（IBRION=2）的真实走势：最大力上下跳，按能量收敛（EDIFFG 默认 0.001）。数值来自一个真实的分子优化。
            let cgF: [Double] = [2.90587, 5.55486, 1.01194, 2.59552, 0.612749, 0.941168, 0.464911, 0.686184, 0.828412, 0.327084, 0.471256, 0.275648, 0.295926, 0.166203, 0.459653, 0.253956, 0.328663, 0.225154, 0.4237, 0.527276, 0.213997, 0.160526, 0.190614, 0.125337, 0.25902, 0.124044, 0.136184, 0.133553, 0.367229, 0.294823, 0.165715, 0.144307, 0.105007, 0.0775564, 0.147446]
            let cgE: [Double] = [-89.7657, -89.0658, -89.9134, -89.8975, -89.953, -89.9662, -89.9771, -90, -90.0004, -90.0144, -90.0161, -90.0237, -90.0303, -90.0359, -90.0381, -90.0421, -90.0444, -90.0496, -90.0535, -90.0557, -90.0572, -90.0594, -90.0597, -90.0616, -90.0624, -90.0638, -90.064, -90.0658, -90.0679, -90.0688, -90.0701, -90.0709, -90.0719, -90.0725, -90.0728]
            let cgCurves: [AppCurve] = [AppCurves.curve(.vaspEnergy(path: ""), rows: cgE.enumerated().map { [Double($0.offset + 1), $0.element] }),
                                        AppCurves.curve(.vaspForce(path: ""), rows: cgF.map { [0, $0] }, extra: ["ediffg": "0.1E-02"])].compactMap { $0 }
            // NEB：能垒图（曲线 + 每个像点的力柱 + EDIFFG 虚线）和能垒随离子步的变化。数值来自一个真实的 3 像点 NEB。
            var nebRows: [[Double]] = [[0, 0, -387.56731101], [0, -1, 0.009691], [4, 0, -387.58911885], [4, -1, 0.008842],
                                       [1, -1, 0.006768], [2, -1, 0.004724], [3, -1, 0.006717]]
            let nebFinal: [Double] = [-387.25458648, -386.85825059, -387.26974483]
            for st in 1...30 {
                let k = exp(-Double(st) / 4.5)
                for (j, e) in nebFinal.enumerated() { nebRows.append([Double(j + 1), Double(st), e + (j == 1 ? 1.13 : 0.4) * k]) }
            }
            let nebCurves = AppCurves.curves(.neb(dir: ""), rows: nebRows, extra: ["ediffg": "-0.01", "images": "3"])
            var nebApp = AppProgress(kind: .vasp, dir: DemoData.home + "/AuCu/neb"); nebApp.vaspMode = .neb; nebApp.current = 30
            nebApp.nebBarrier = 0.709; nebApp.nebForce = 0.006768
            var nebJob = RemoteJob(id: "31077", name: "vasp_std", state: .running, source: .process)
            nebJob.app = nebApp; nebJob.message = nebApp.title + " · " + nebApp.summary
            var nebDetail = JobDetail()
            nebDetail.stdout.path = DemoData.home + "/AuCu/neb/vasp.out"
            nebDetail.stdout.lines = [
                "   28 F= -.38686214E+03 E0= -.38686214E+03  d E =-.121044E-02",
                "   29 F= -.38685932E+03 E0= -.38685932E+03  d E =-.842100E-03",
                "   30 F= -.38685825E+03 E0= -.38685825E+03  d E =-.314200E-03",
                "CHAIN: Force on image 2 = 0.004724 eV/A (EDIFFG = -0.01)",
            ]
            page("detail-neb", JobDetailPage(host: nepHost, job: nebJob, sampledAt: Date(), stillListed: true, engine: engine,
                                             onBack: {}, openSettings: {}, preloaded: nebDetail, preloadedCurves: nebCurves))
            page("detail-vasp-cg", JobDetailPage(host: nepHost, job: relaxJob, sampledAt: Date(), stillListed: true, engine: engine,
                                                 onBack: {}, openSettings: {}, preloaded: JobDetail(), preloadedCurves: cgCurves))
            var hyffApp = AppProgress(kind: .hyff, dir: DemoData.home + "/HyFF/mat-pro")
            hyffApp.current = 60.3; hyffApp.batch = "1000/3284"; hyffApp.rate = 1 / 220.0; hyffApp.total = 100; hyffApp.updatedAt = Date()
            hyffApp.losses = [.init(label: "Train", value: 0.9098), .init(label: "Val", value: 0.7369),
                              .init(label: "MAE E", value: 1.9211), .init(label: "MAE F", value: 39.7242), .init(label: "MAE S", value: 0.0693)]
            var hyffJob = RemoteJob(id: "8812400", name: "hyff_train", state: .running, source: .slurm)
            hyffJob.app = hyffApp; hyffJob.progress = hyffApp.fraction; hyffJob.elapsed = 13_792; hyffJob.detail = "gpu07 · gpu-v100"
            let hyffRows: [[Double]] = (1...60).map { k in
                let x = Double(k), d = exp(-x / 12.0)
                return [x, 0.85 + 45.0 * d, 0.68 + 37.0 * d, 1.8 + 175.0 * d, 38.0 + 850.0 * d, 0.065 + 3.35 * d]
            }
            var hyffDetail = JobDetail()
            hyffDetail.fields = [(L("状态", "State"), "RUNNING"), (L("已运行", "Elapsed"), "3:49:52"), (L("分区", "Partition"), "gpu"), (L("节点", "Nodes"), "gpu01")]
            hyffDetail.stdout.path = DemoData.home + "/HyFF/mat-pro/log"
            hyffDetail.stdout.lines = [
                "[Epoch  60/100] train_loss=0.9412 | E_MAE=1.921 (RMSE=3.828) meV/at | F_MAE=39.72 (RMSE=81.12) meV/A | S_MAE=0.433 meV/A^3 (0.069 GPa)",
                "  ep  61/100 [  800/3284] loss=0.9525 (e=0.0029 f=0.0626 s=0.00013) lr=1.26e-04 g=119.74 | 64.0ms/st 92505at/s 6.98GB eta=2.6m",
                "  ep  61/100 [ 1000/3284] loss=0.9098 (e=0.0026 f=0.0606 s=0.00011) lr=1.21e-04 g=107.87 | 64.7ms/st 91124at/s 6.98GB eta=2.5m",
            ]
            page("detail-hyff-expanded", JobDetailPage(host: nepHost, job: hyffJob, sampledAt: Date(), stillListed: true, engine: engine,
                                              onBack: {}, openSettings: {}, preloaded: hyffDetail,
                                              preloadedCurves: AppCurves.hyffCurves(rows: hyffRows), previewExpandedChart: 0))
            page("detail-hyff", JobDetailPage(host: nepHost, job: hyffJob, sampledAt: Date(), stillListed: true, engine: engine,
                                              onBack: {}, openSettings: {}, preloaded: hyffDetail,
                                              preloadedCurves: AppCurves.hyffCurves(rows: hyffRows)))
        }

        store.settings.hosts[1].muted = true
        store.settings.hosts[1].paused = true
        store.settings.hosts.append(login)
        engine.setPreviewSnapshot(HostSnapshot(health: .needsLogin("需要登录（点“登录…”输入密码 / 动态口令）")), for: login.id)
        shot("expanded-login", hovering: true, height: 640)

        // 合并空闲的服务器：两台没有任务的机器折叠成一行
        store.settings.hosts.removeAll { $0.id == login.id }
        store.settings.hosts[1].muted = false
        store.settings.hosts[1].paused = false
        for (alias, name, cpu) in [("idle-a", "老服务器", 3.0), ("idle-b", "3090 工作站", 1.0)] {
            let h = HostConfig(alias: alias, displayName: name, kind: .direct)
            store.settings.hosts.append(h)
            var s = HostSnapshot(health: .ok, lastUpdate: Date())
            s.metrics.cpuPercent = cpu
            engine.setPreviewSnapshot(s, for: h.id)
        }
        shot("expanded-idle", hovering: true, height: 640)

        // VASP / LAMMPS 识别结果
        let gpuBox = store.settings.hosts[1]
        if var snap = engine.snapshots[gpuBox.id] {
            func appJob(_ id: String, _ name: String, _ app: AppProgress, elapsed: Double) -> RemoteJob {
                var j = RemoteJob(id: id, name: name, state: .running, source: .process)
                j.app = app; j.progress = app.fraction; j.eta = app.eta; j.elapsed = elapsed
                j.message = app.title + " · " + app.summary
                return j
            }
            var relax = AppProgress(kind: .vasp, dir: DemoData.home + "/LiCoO2/relax-hse"); relax.vaspMode = .relax; relax.current = 23
            var vmd = AppProgress(kind: .vasp, dir: DemoData.home + "/Li3PS4/aimd-900K"); vmd.vaspMode = .md; vmd.current = 1_200; vmd.total = 5_000; vmd.hasTarget = true
            var lmp = AppProgress(kind: .lammps, dir: DemoData.home + "/HEA/npt-1200K"); lmp.current = 380_000; lmp.total = 1_000_000; lmp.rate = 830
            var custom = AppProgress(kind: .custom, dir: DemoData.home + "/MACE/run-02"); custom.customName = L("训练", "Training")
            custom.customUnit = "epoch"; custom.current = 37; custom.total = 100
            snap.jobs = [appJob("31022", "vasp_std", relax, elapsed: 5_400), appJob("31877", "vasp_std", vmd, elapsed: 9_000),
                         appJob("32001", "lmp", lmp, elapsed: 2_300), appJob("32456", "python train.py", custom, elapsed: 7_200)]
            engine.setPreviewSnapshot(snap, for: gpuBox.id)
            shot("expanded-apps", hovering: true, height: 640)
        }

        // 进度识别设置页 + 规则编辑
        var r1 = ProgressRule(); r1.name = "PyTorch"; r1.file = "*.log"; r1.pattern = "epoch"; r1.unit = "epoch"
        var r2 = ProgressRule(); r2.name = "MySolver"; r2.file = "out/*.txt"; r2.match = .regex; r2.pattern = "iter=("; r2.enabled = false
        // 手动填写 + 跳板机 + 密钥加密码（虚构地址）
        var bastion = HostConfig(alias: "demo@gate.example.edu", displayName: L("学校跳板机", "Campus Gateway"), kind: .direct)
        bastion.hostName = "gate.example.edu"; bastion.user = "demo"; bastion.auth = .password; bastion.rememberPassword = true
        bastion.enabled = false
        var inner = HostConfig(alias: "demo@10.20.0.5", displayName: L("内网集群", "Internal Cluster"), kind: .slurm)
        inner.hostName = "10.20.0.5"; inner.user = "demo"; inner.port = 2222; inner.identityFile = "~/.ssh/id_ed25519"
        inner.auth = .keyPassword; inner.rememberPassword = true; inner.jumpHostID = bastion.id
        store.settings.hosts += [bastion, inner]
        engine.setPreviewSnapshot(HostSnapshot(health: .needsLogin(L("需要登录", "Login required"))), for: inner.id)
        settingsShot("settings-host-manual", .host(inner.id), dark: true)
        store.settings.language = .en
        settingsShot("settings-host-manual-en", .host(inner.id), dark: false)
        store.settings.language = language
        do {
            let sheet = AddHostSheet(existing: store.settings.hosts, startManual: true) { _ in }
                .background(Color(nsColor: .windowBackgroundColor))
            let w = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 520, height: 600), styleMask: [.titled], backing: .buffered, defer: false)
            w.appearance = NSAppearance(named: .darkAqua)
            let hv = NSHostingView(rootView: sheet)
            w.contentView = hv
            w.setFrameOrigin(NSPoint(x: -5000, y: -5000))
            w.orderFrontRegardless()
            for _ in 0..<30 { RunLoop.main.run(until: Date().addingTimeInterval(0.05)) }
            if let rep = hv.bitmapImageRepForCachingDisplay(in: hv.bounds) {
                hv.cacheDisplay(in: hv.bounds, to: rep)
                try? rep.representation(using: .png, properties: [:])?.write(to: url.appendingPathComponent("settings-add-manual.png"))
            }
            w.orderOut(nil)
        }
        store.settings.hosts.removeAll { $0.id == bastion.id || $0.id == inner.id }

        store.settings.progressRules = [r1, r2]
        settingsShot("settings-rules", .rules, dark: true)

        // 计费：打开后头部多一个钱币按钮；费用页、详情页和历史页显示估算费用；设置里的计费页。其他截图保持关闭。
        store.settings.billingEnabled = true
        let costHost = store.settings.hosts[0]
        engine.costs.replaceAll(DemoData.costEntries(host: costHost.id))
        page("costs", CostPage(engine: engine, store: store, onBack: {}, onOpenSettings: {}))
        if let md = engine.snapshots[costHost.id]?.jobs.first(where: { $0.id == "8812044" }) {
            page("detail-cost", JobDetailPage(host: costHost, job: md, sampledAt: Date(), stillListed: true, engine: engine,
                                              onBack: {}, openSettings: {}, preloaded: detail))
        }
        if let eosJob = engine.snapshots[costHost.id]?.jobs.first(where: { $0.array != nil }) {
            page("detail-cost-array", JobDetailPage(host: costHost, job: eosJob, sampledAt: Date(), stillListed: true, engine: engine,
                                                    onBack: {}, openSettings: {}))
        }
        page("history-cost", HistoryPage(host: costHost, engine: engine, onBack: {}, preloaded: [
            HistoryEntry(id: "8811911", name: "relax_Li3PS4_pbe", state: "COMPLETED", elapsed: 7_560, endedAt: now.addingTimeInterval(-1_800), exitCode: "0:0"),
            HistoryEntry(id: "8811912", name: "phonon_LiCoO2_222", state: "OUT_OF_MEMORY", elapsed: 2_520, endedAt: now.addingTimeInterval(-5_400), exitCode: "0:125",
                         errorTail: "slurmstepd: error: Detected 1 oom_kill event in StepId=8811912.batch.\nMemory cgroup out of memory: Killed process 41208 (vasp_std)"),
            HistoryEntry(id: "8811914", name: "gpumd_kappa_250K", state: "COMPLETED", elapsed: 41_400, endedAt: now.addingTimeInterval(-90_000), exitCode: "0:0"),
            HistoryEntry(id: "8811901", name: "neb_Li_vacancy", state: "CANCELLED by 1000", elapsed: 412, endedAt: now.addingTimeInterval(-30_000), exitCode: "0:15"),
        ], preloadedCosts: ["8811911": 10.08, "8811912": 1.79, "8811914": 28.75]))
        shot("expanded-billing", hovering: true, height: 560)
        settingsShot("settings-billing", .billing, dark: true, height: 900)
        settingsShot("settings-billing-light", .billing, dark: false, height: 900)
        store.settings.billingEnabled = false
        settingsShot("settings-billing-off", .billing, dark: true, height: 420)
        // 手机推送：没填 key / 已开启（Agent 打开）/ 浅色
        settingsShot("settings-push-empty", .push, dark: true, height: 900)
        engine.phonePush.previewState(key: "a1b2c3d4-0000-1111-2222-33334444f00d",
                                      status: .init(date: Date().addingTimeInterval(-120), ok: true, message: L("测试消息已发送", "Test message sent")))
        store.settings.phonePush.enabled = true
        store.settings.phonePush.agents = true
        store.settings.quietHours = true
        settingsShot("settings-push", .push, dark: true, height: 1100)
        store.settings.phonePush.agents = false
        settingsShot("settings-push-light", .push, dark: false, height: 900)
        store.settings.quietHours = false
        let sheet = RuleEditorSheetPreview(rule: r1, hosts: store.settings.hosts, engine: engine)
        let w = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 620, height: 640), styleMask: [.titled], backing: .buffered, defer: false)
        w.appearance = NSAppearance(named: .darkAqua)
        let hv = NSHostingView(rootView: sheet)
        w.contentView = hv
        w.setFrameOrigin(NSPoint(x: -5000, y: -5000))
        w.orderFrontRegardless()
        for _ in 0..<30 { RunLoop.main.run(until: Date().addingTimeInterval(0.05)) }
        if let rep = hv.bitmapImageRepForCachingDisplay(in: hv.bounds) {
            hv.cacheDisplay(in: hv.bounds, to: rep)
            try? rep.representation(using: .png, properties: [:])?.write(to: url.appendingPathComponent("settings-rule-editor.png"))
        }
        w.orderOut(nil)
        store.settings.progressRules = []
    }

    /// 规则编辑窗口的预览：带一个"测试成功"的结果。
    struct RuleEditorSheetPreview: View {
        var rule: ProgressRule
        var hosts: [HostConfig]
        var engine: MonitorEngine
        var body: some View {
            RuleEditorSheet(rule: rule, isNew: false, hosts: hosts, engine: engine, onSave: { _ in }, onDelete: {},
                            previewResult: RuleTestResult(ok: true, headline: L("当前值 37 · 目标值 100（37%）", "Current 37 · target 100 (37%)"),
                                                          notes: [L("文件：train.log", "File: train.log")]))
        }
    }

    /// 模拟桌面 + 菜单栏 + 硬件刘海。
    struct Desktop: View {
        var notchWidth: CGFloat
        var notchHeight: CGFloat

        var body: some View {
            ZStack(alignment: .top) {
                LinearGradient(colors: [Color(red: 0.36, green: 0.42, blue: 0.62), Color(red: 0.80, green: 0.62, blue: 0.62),
                                        Color(red: 0.95, green: 0.80, blue: 0.62)],
                               startPoint: .top, endPoint: .bottom)
                Rectangle().fill(.ultraThinMaterial).frame(height: notchHeight)
                    .overlay(alignment: .leading) {
                        HStack(spacing: 18) {
                            Image(systemName: "apple.logo")
                            Text("Finder").bold(); Text(L("文件", "File")); Text(L("编辑", "Edit")); Text(L("显示", "View"))
                        }
                        .font(.system(size: 13)).foregroundStyle(.white).padding(.leading, 16)
                    }
                UnevenRoundedRectangle(bottomLeadingRadius: 9, bottomTrailingRadius: 9)
                    .fill(.black).frame(width: notchWidth, height: notchHeight)
            }
        }
    }
}

extension MonitorEngine {
    func setPreviewSnapshot(_ snap: HostSnapshot, for id: UUID) {
        setSnapshot(snap, for: id)
    }
}
