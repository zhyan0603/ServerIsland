import AppKit
import Combine
import QuartzCore
import SwiftUI
import UserNotifications

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, NSMenuDelegate, NSWindowDelegate {
    private let demo: Bool
    private var store: ConfigStore!
    private var engine: MonitorEngine!
    private var logPruneTimer: Timer?
    private var updateTimer: Timer?
    private var island: IslandController!
    private var settings: SettingsWindowController!
    private var workbench: WorkbenchWindow?
    private var statusItem: NSStatusItem!
    private var cancellables: Set<AnyCancellable> = []
    private var dayObserver: NSObjectProtocol?
    private var statusWindowTimer: Timer?
    private var pulseLayer: CALayer?
    private var pulsePhase = 0   // 0: 正常, 1: "+N 完成" 播报, 2: 新数字薄荷绿高亮
    private var pulseDelta = 0
    private var pulsePhase1Work: DispatchWorkItem?
    private var pulseEndWork: DispatchWorkItem?
    private var statusBarCleared = false

    init(demo: Bool) {
        self.demo = demo
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        _ = AppLogo.shared
        // ⓘ 和按钮的悬停说明：系统默认要停一秒多才出来，改成 0.25 秒（只影响本 App）
        UserDefaults.standard.register(defaults: ["NSInitialToolTipDelay": 250])
        // 菜单栏 App 默认没有主菜单：没有"编辑"菜单时，输入框里的 ⌘V / ⌘C / ⌘A 都不起作用。
        NSApp.mainMenu = Self.makeMainMenu()
        store = ConfigStore(persist: !demo)
        if demo { store.settings = DemoData.settings() }
        NSScreen.islandPreference = store.settings.islandScreen
        engine = MonitorEngine(store: store, demo: demo)
        settings = SettingsWindowController(store: store, engine: engine)
        island = IslandController(engine: engine, store: store) { [weak self] in self?.settings.show() }
        island.vm.openWorkbench = { [weak self] in
            guard let self else { return }
            let agent = self.store.settings.agentIslandEnabled && self.island.vm.isAgentMode
            self.island.closeForWorkbench()
            self.showWorkbench(agent: agent)
        }
        engine.onEvent = { [weak self] e in self?.postNotification(e) }
        engine.displayLink = DisplayLink(engine: engine, store: store)
        engine.displayLink?.setAgentIslandActive(store.settings.agentIslandEnabled)
        store.$settings.map(\.agentIslandEnabled).removeDuplicates().dropFirst()
            .receive(on: DispatchQueue.main)
            .sink { [weak self] enabled in
                MainActor.assumeIsolated {
                    guard let self else { return }
                    self.engine.displayLink?.setAgentIslandActive(enabled)
                    self.engine.syncAgentSummaryLoop()
                    if !enabled {
                        self.island.disableAgentMode()
                        self.workbench?.disableAgentMode()
                    }
                }
            }
            .store(in: &cancellables)
        // 按设置的天数清理诊断日志：启动时一次，之后每 6 小时一次。
        DebugLog.prune(days: store.settings.logRetentionDays)
        logPruneTimer = Timer.scheduledTimer(withTimeInterval: 6 * 3600, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { if let self { DebugLog.prune(days: self.store.settings.logRetentionDays) } }
        }
        // 自动检查更新：启动 20 秒后一次，之后每 24 小时一次（演示模式不检查）。
        if !demo {
            DispatchQueue.main.asyncAfter(deadline: .now() + 20) { [weak self] in self?.autoCheckForUpdates() }
            updateTimer = Timer.scheduledTimer(withTimeInterval: 24 * 3600, repeats: true) { [weak self] _ in
                MainActor.assumeIsolated { self?.autoCheckForUpdates() }
            }
        }

        setupStatusItem()
        island.show()
        engine.start()
        engine.displayLink?.start()
        LocalExtensions.type?.start(engine: engine, store: store)

        if store.settings.systemNotifications && !demo {
            UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound]) { _, _ in }
        }
        // 第一次启动：直接打开设置，引导添加服务器。
        if store.settings.hosts.isEmpty && !demo {
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.6) { self.settings.show() }
        }
        // 配置文件损坏：在刘海里说明一次（原文件已备份）。
        if let problem = store.loadProblem {
            DebugLog.log(problem)
            DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { [weak self] in
                self?.engine.emit(.init(kind: .warning, title: L("设置文件读取失败", "Couldn't read settings"),
                                        subtitle: problem, hostName: "ServerIsland"))
            }
        }
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }

    // 设置和工作台可以并排打开。两个窗口都关了才回到纯菜单栏模式。
    func windowWillClose(_ notification: Notification) {
        guard let closing = notification.object as? NSWindow else { return }
        if closing === workbench {
            closing.contentView = nil
            workbench = nil
        }
        if !NSApp.windows.contains(where: { $0 !== closing && $0.delegate === self && ($0.isVisible || $0.isMiniaturized) }) {
            NSApp.setActivationPolicy(.accessory)
        }
    }

    func applicationWillTerminate(_ notification: Notification) {
        store.saveNow()
        DebugLog.flush()
    }

    // MARK: - 主菜单（设置窗口打开时显示在屏幕顶部）

    static func makeMainMenu() -> NSMenu {
        let main = NSMenu()
        func item(_ title: String, _ action: Selector?, _ key: String = "", _ mods: NSEvent.ModifierFlags = .command) -> NSMenuItem {
            let i = NSMenuItem(title: title, action: action, keyEquivalent: key)
            i.keyEquivalentModifierMask = mods
            return i
        }
        // 应用菜单：不给"退出"配 ⌘Q，免得想关设置窗口时把整个 App 退出了（刘海也会跟着消失）。
        let appMenu = NSMenu()
        appMenu.addItem(item(L("隐藏 ServerIsland", "Hide ServerIsland"), #selector(NSApplication.hide(_:)), "h"))
        appMenu.addItem(.separator())
        appMenu.addItem(item(L("退出 ServerIsland", "Quit ServerIsland"), #selector(NSApplication.terminate(_:))))
        let appItem = NSMenuItem()
        appItem.submenu = appMenu
        main.addItem(appItem)

        let edit = NSMenu(title: L("编辑", "Edit"))
        edit.addItem(item(L("撤销", "Undo"), Selector(("undo:")), "z"))
        edit.addItem(item(L("重做", "Redo"), Selector(("redo:")), "z", [.command, .shift]))
        edit.addItem(.separator())
        edit.addItem(item(L("剪切", "Cut"), #selector(NSText.cut(_:)), "x"))
        edit.addItem(item(L("复制", "Copy"), #selector(NSText.copy(_:)), "c"))
        edit.addItem(item(L("粘贴", "Paste"), #selector(NSText.paste(_:)), "v"))
        edit.addItem(item(L("全选", "Select All"), #selector(NSText.selectAll(_:)), "a"))
        let editItem = NSMenuItem(title: L("编辑", "Edit"), action: nil, keyEquivalent: "")
        editItem.submenu = edit
        main.addItem(editItem)

        let window = NSMenu(title: L("窗口", "Window"))
        window.addItem(item(L("关闭", "Close"), #selector(NSWindow.performClose(_:)), "w"))
        window.addItem(item(L("最小化", "Minimize"), #selector(NSWindow.performMiniaturize(_:)), "m"))
        let windowItem = NSMenuItem(title: L("窗口", "Window"), action: nil, keyEquivalent: "")
        windowItem.submenu = window
        main.addItem(windowItem)
        return main
    }

    // MARK: - 菜单栏图标

    private func setupStatusItem() {
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        if let button = statusItem.button {
            if let image = Bundle.main.image(forResource: "menubar") {
                image.isTemplate = true
                image.size = NSSize(width: 18, height: 18)
                button.image = image
            } else {
                button.image = NSImage(systemSymbolName: "server.rack", accessibilityDescription: "ServerIsland")
            }
        }
        let menu = NSMenu()
        menu.delegate = self
        statusItem.menu = menu

        updateStatusItem()
        syncStatusWindowTimer()
        store.$settings
            .map { ($0.displayMode, $0.statusBarItems, $0.statusBarWindow, $0.language, $0.hosts.map { ($0.id, $0.enabled) }) }
            .receive(on: DispatchQueue.main)
            .sink { [weak self] _ in
                MainActor.assumeIsolated {
                    self?.syncStatusWindowTimer()
                    self?.updateStatusItem()
                }
            }
            .store(in: &cancellables)
        engine.$snapshots
            .receive(on: DispatchQueue.main)
            .sink { [weak self] _ in
                MainActor.assumeIsolated { self?.updateStatusItem() }
            }
            .store(in: &cancellables)
        engine.$historyVersion
            .receive(on: DispatchQueue.main)
            .sink { [weak self] _ in
                MainActor.assumeIsolated { self?.updateStatusItem() }
            }
            .store(in: &cancellables)
        engine.$completionPulse
            .compactMap { $0 }
            .receive(on: DispatchQueue.main)
            .sink { [weak self] pulse in
                MainActor.assumeIsolated { self?.playStatusBarCompletionAnimation(delta: pulse.count) }
            }
            .store(in: &cancellables)
        dayObserver = NotificationCenter.default.addObserver(forName: .NSCalendarDayChanged, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.updateStatusItem() }
        }
    }

    private func syncStatusWindowTimer() {
        let needsTimer = store.settings.displayMode == .statusBar && store.settings.statusBarItems.contains(.completed)
        if needsTimer {
            if statusWindowTimer == nil {
                statusWindowTimer = Timer.scheduledTimer(withTimeInterval: 60, repeats: true) { [weak self] _ in
                    MainActor.assumeIsolated { self?.updateStatusItem() }
                }
            }
        } else {
            statusWindowTimer?.invalidate()
            statusWindowTimer = nil
        }
    }

    nonisolated static func statusBarTitle(items: [StatusBarItem],
                                           completed: Int, running: Int, pending: Int,
                                           hasProblem: Bool) -> String {
        let parts = items.map { item -> String in
            switch item {
            case .completed: return "✓\(completed)"
            case .running:   return "▸\(running)"
            case .pending:   return "◷\(pending)"
            }
        }
        guard !parts.isEmpty else { return hasProblem ? " !" : "" }
        let prefix = hasProblem ? " ! " : " "
        return prefix + parts.joined(separator: "  ")
    }

    nonisolated static func statusBarSummary(window: StatusBarWindow, completed: Int, running: Int, pending: Int) -> String {
        let donePart = window == .today
            ? L("今日已完成 \(completed)", "\(completed) done today")
            : L("\(window.shortLabel)已完成 \(completed)", "\(completed) done (\(window.shortLabel))")
        return L("\(donePart) · 运行 \(running) · 排队 \(pending)",
                 "\(donePart) · \(running) running · \(pending) pending")
    }

    nonisolated static func statusBarTooltip(window: StatusBarWindow, completed: Int, running: Int, pending: Int) -> String {
        "ServerIsland — " + statusBarSummary(window: window, completed: completed, running: running, pending: pending)
    }

    private static let mintStatusColor = NSColor(name: nil) { appearance in
        let dark = appearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua
        return dark
            ? NSColor(red: 0.20, green: 0.85, blue: 0.60, alpha: 1)
            : NSColor(red: 0.02, green: 0.50, blue: 0.34, alpha: 1)
    }

    private func playStatusBarCompletionAnimation(delta: Int) {
        guard store.settings.displayMode == .statusBar else { return }
        pulseDelta = pulsePhase == 1 ? pulseDelta + delta : delta
        pulsePhase = 1
        pulsePhase1Work?.cancel()
        pulseEndWork?.cancel()
        updateStatusItem()

        // 在状态栏按钮底层加一层柔和的薄荷绿呼吸胶囊光晕
        if let button = statusItem?.button {
            button.wantsLayer = true
            let layer = pulseLayer ?? {
                let l = CALayer()
                l.cornerRadius = 5
                l.opacity = 0
                button.layer?.insertSublayer(l, at: 0)
                pulseLayer = l
                return l
            }()
            layer.frame = button.bounds.insetBy(dx: 1, dy: 2)
            layer.backgroundColor = Self.mintStatusColor.cgColor
            layer.removeAnimation(forKey: "siPulse")
            let anim = CAKeyframeAnimation(keyPath: "opacity")
            anim.values = [0.0, 0.34, 0.14, 0.28, 0.0]
            anim.keyTimes = [0.0, 0.18, 0.45, 0.72, 1.0]
            anim.duration = 2.2
            anim.isRemovedOnCompletion = true
            layer.add(anim, forKey: "siPulse")
        }

        let phase1 = DispatchWorkItem { [weak self] in
            guard let self else { return }
            self.pulsePhase = 2
            self.updateStatusItem()
            if let button = self.statusItem?.button {
                self.pulseLayer?.frame = button.bounds.insetBy(dx: 1, dy: 2)
            }
        }
        pulsePhase1Work = phase1
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.3, execute: phase1)

        let end = DispatchWorkItem { [weak self] in
            guard let self else { return }
            self.pulsePhase = 0
            self.pulseDelta = 0
            self.pulseLayer?.removeAnimation(forKey: "siPulse")
            self.updateStatusItem()
        }
        pulseEndWork = end
        DispatchQueue.main.asyncAfter(deadline: .now() + 2.2, execute: end)
    }

    private func clearStatusBarPulse() {
        pulsePhase1Work?.cancel(); pulsePhase1Work = nil
        pulseEndWork?.cancel(); pulseEndWork = nil
        pulsePhase = 0
        pulseDelta = 0
        pulseLayer?.removeAnimation(forKey: "siPulse")
    }

    private func updateStatusItem() {
        guard let button = statusItem?.button else { return }
        guard store.settings.displayMode == .statusBar else {
            if !statusBarCleared || pulsePhase != 0 {
                clearStatusBarPulse()
                button.attributedTitle = NSAttributedString()
                button.title = ""
                button.imagePosition = .imageOnly
                button.toolTip = nil
                statusBarCleared = true
            }
            return
        }
        statusBarCleared = false
        let window = store.settings.statusBarWindow
        let completed = engine.completedCount(in: window)
        let running = engine.totalRunning
        let pending = engine.totalPending
        button.imagePosition = .imageLeading
        if pulsePhase == 1 {
            let font = NSFont.monospacedDigitSystemFont(ofSize: 12, weight: .semibold)
            let text = L(" ✓+\(pulseDelta) 完成", " ✓+\(pulseDelta) done")
            button.attributedTitle = NSAttributedString(string: text, attributes: [
                .font: font,
                .foregroundColor: Self.mintStatusColor,
            ])
        } else {
            let text = Self.statusBarTitle(items: store.settings.statusBarItems,
                                           completed: completed, running: running, pending: pending,
                                           hasProblem: engine.hasProblem)
            if text.isEmpty {
                button.attributedTitle = NSAttributedString()
                button.title = ""
                button.imagePosition = .imageOnly
            } else {
                let font = NSFont.monospacedDigitSystemFont(ofSize: 12, weight: pulsePhase == 2 ? .semibold : .medium)
                var attrs: [NSAttributedString.Key: Any] = [.font: font]
                if pulsePhase == 2 { attrs[.foregroundColor] = Self.mintStatusColor }
                button.attributedTitle = NSAttributedString(string: text, attributes: attrs)
            }
        }
        if pulsePhase != 0 {
            pulseLayer?.frame = button.bounds.insetBy(dx: 1, dy: 2)
        }
        button.toolTip = Self.statusBarTooltip(window: window, completed: completed, running: running, pending: pending)
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        menu.addItem(item(L("打开工作台", "Open Workbench"), #selector(openWorkbench), ""))
        menu.addItem(.separator())
        if store.settings.displayMode == .statusBar {
            let window = store.settings.statusBarWindow
            let completed = engine.completedCount(in: window)
            let running = engine.totalRunning
            let pending = engine.totalPending
            let summary = "✓ " + Self.statusBarSummary(window: window, completed: completed, running: running, pending: pending)
            menu.addItem(NSMenuItem(title: summary, action: nil, keyEquivalent: ""))
            menu.addItem(.separator())
        }
        let hosts = engine.orderedHosts
        if hosts.isEmpty {
            menu.addItem(withTitle: L("还没有添加服务器", "No servers yet"), action: nil, keyEquivalent: "")
        }
        for (host, snap) in hosts {
            let status: String
            switch snap.health {
            case .ok: status = L("运行 \(snap.runningCount) · 排队 \(snap.pendingCount)", "\(snap.runningCount) running · \(snap.pendingCount) pending")
            case .needsLogin(let m): status = m
            case .error(let m): status = m
            case .unknown: status = L("连接中…", "Connecting…")
            }
            let dot: String = {
                switch snap.health {
                case .ok: return "🟢"
                case .needsLogin: return "🟡"
                case .error: return "🔴"
                case .unknown: return "⚪️"
                }
            }()
            let item = NSMenuItem(title: "\(dot)  \(host.displayName) — \(status)", action: nil, keyEquivalent: "")
            menu.addItem(item)
        }
        if store.settings.agentIslandEnabled {
            let sessions = AgentIslandPage.sessions(for: engine)
            let working = sessions.filter { $0.state == .working }.count
            let waiting = sessions.filter { $0.state == .attention }.count
            let errors = sessions.filter { $0.state == .error }.count
            let cachedTok = engine.cachedTodayAgentTokens
            if !sessions.isEmpty || (cachedTok ?? 0) > 0 {
                let dot = waiting > 0 ? "🟡" : (errors > 0 ? "🔴" : (working > 0 ? "🟢" : "⚪️"))
                var parts: [String] = []
                if working > 0 { parts.append(L("运行 \(working)", "\(working) running")) }
                if waiting > 0 { parts.append(L("待确认 \(waiting)", "\(waiting) needs you")) }
                if errors > 0 { parts.append(L("出错 \(errors)", "\(errors) error")) }
                if parts.isEmpty { parts.append(L("空闲", "idle")) }
                if let tok = cachedTok, tok > 0 {
                    parts.append(L("今日 \(Format.tokens(tok))", "\(Format.tokens(tok)) today"))
                }
                menu.addItem(NSMenuItem(title: "\(dot)  Agent — \(parts.joined(separator: " · "))", action: nil, keyEquivalent: ""))
            }
        }
        menu.addItem(.separator())
        if case .available(let r) = UpdateChecker.shared.state {
            menu.addItem(item(L("更新到 v\(r.version)…", "Update to v\(r.version)…"), #selector(downloadUpdate), ""))
            menu.addItem(.separator())
        }
        menu.addItem(item(L("立即刷新", "Refresh Now"), #selector(refresh), "r"))
        let modeItem = NSMenuItem(title: L("显示方式", "Display Mode"), action: nil, keyEquivalent: "")
        let modeMenu = NSMenu()
        for dm in DisplayMode.allCases {
            let i = NSMenuItem(title: dm.label, action: #selector(setDisplayMode(_:)), keyEquivalent: "")
            i.target = self
            i.representedObject = dm
            i.state = store.settings.displayMode == dm ? .on : .off
            modeMenu.addItem(i)
        }
        modeItem.submenu = modeMenu
        menu.addItem(modeItem)
        if store.settings.agentIslandEnabled {
            menu.addItem(item(L("打开 AgentIsland", "Open AgentIsland"), #selector(openAgentIsland), ""))
            menu.addItem(item(L("Agent 设置…", "Agent Settings…"), #selector(openAgents), ""))
        }
        menu.addItem(item(L("设置…", "Settings…"), #selector(openSettings), ","))
        menu.addItem(.separator())
        menu.addItem(item(L("退出 ServerIsland", "Quit ServerIsland"), #selector(quit), "q"))
    }

    private func item(_ title: String, _ action: Selector, _ key: String) -> NSMenuItem {
        let i = NSMenuItem(title: title, action: action, keyEquivalent: key)
        i.target = self
        return i
    }

    @objc private func refresh() { engine.refreshAll() }
    /// 菜单里的"更新到 v…"：打开设置的通用页显示进度，同时开始自动更新。
    @objc private func downloadUpdate() {
        guard case .available(let r) = UpdateChecker.shared.state else { return }
        openSettings()
        Task { await UpdateChecker.shared.install(r) }
    }

    /// 后台检查更新：有新版本时在刘海里提醒一次（同一个版本只提醒一次），菜单里多一项"下载新版本"。
    private func autoCheckForUpdates() {
        guard store.settings.autoCheckUpdates else { return }
        Task { @MainActor in
            guard let r = await UpdateChecker.shared.check() else { return }
            let key = "notifiedUpdateVersion"
            guard UserDefaults.standard.string(forKey: key) != r.version else { return }
            UserDefaults.standard.set(r.version, forKey: key)
            engine.emit(.init(kind: .info, title: L("ServerIsland 有新版本 v\(r.version)", "ServerIsland v\(r.version) is available"),
                              subtitle: L("在菜单栏图标或 设置 → 通用 里一键更新", "Update from the menu bar icon or Settings → General"),
                              hostName: "ServerIsland"))
        }
    }
    @objc private func openSettings() { settings.show() }
    @objc private func openWorkbench() { showWorkbench(agent: nil) }

    private func showWorkbench(agent: Bool?) {
        if workbench == nil {
            let window = WorkbenchWindow(engine: engine, store: store)
            window.vm.openSettings = { [weak self] in self?.settings.show() }
            window.delegate = self
            workbench = window
        }
        workbench?.show(agent: agent)
    }
    @objc private func setDisplayMode(_ sender: NSMenuItem) {
        guard let mode = sender.representedObject as? DisplayMode else { return }
        store.settings.displayMode = mode
    }
    @objc private func openAgentIsland() {
        guard store.settings.agentIslandEnabled else { return }
        island.openAgentMode()
    }
    @objc private func openAgents() { SettingsView.open(.agents) { settings.show() } }
    @objc private func quit() { NSApp.terminate(nil) }

    // MARK: - 系统通知

    private func postNotification(_ event: IslandEvent) {
        guard store.settings.systemNotifications, !demo, event.kind != .started else { return }
        let content = UNMutableNotificationContent()
        content.title = event.title
        content.subtitle = event.hostName
        content.body = event.subtitle
        // 已经播放了自己的提示音时，系统通知就不再响；勿扰时段里也不响。
        content.sound = store.settings.soundEnabled || store.settings.isQuiet() ? nil : (event.kind == .failed ? .defaultCritical : .default)
        let req = UNNotificationRequest(identifier: event.id.uuidString, content: content, trigger: nil)
        UNUserNotificationCenter.current().add(req) { _ in }
    }
}
