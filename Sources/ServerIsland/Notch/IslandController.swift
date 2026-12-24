import AppKit
import Combine
import SwiftUI

/// 第一次点击就能触发按钮（面板不会成为 key window）。
final class IslandHostingView<Content: View>: NSHostingView<Content> {
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
}

final class IslandPanel: NSPanel {
    /// 只有在需要输入文字（任务列表的搜索框）时才允许成为 key window，平时不抢键盘焦点。
    var allowsKey: () -> Bool = { false }
    override var canBecomeKey: Bool { allowsKey() }
    override var canBecomeMain: Bool { false }
}

/// 管理刘海面板：定位、悬停展开 / 收起、屏幕变化。
@MainActor
final class IslandController {
    let vm = IslandViewModel()
    private let engine: MonitorEngine
    private let store: ConfigStore
    private var panel: IslandPanel?
    private var pet: IslandPanel?
    private var petView: DesktopPetHostingView? { pet?.contentView as? DesktopPetHostingView }
    private var monitors: [Any] = []
    private var observers: [NSObjectProtocol] = []
    private var expandWork: DispatchWorkItem?
    private var collapseWork: DispatchWorkItem?
    private var cancellables: Set<AnyCancellable> = []
    private var menuTracking = false
    /// 状态栏模式下因异常临时弹出灵动岛面板。
    private var statusBarPopupActive = false
    private var knownProblemHosts: Set<UUID> = []

    init(engine: MonitorEngine, store: ConfigStore, openSettings: @escaping () -> Void) {
        self.engine = engine
        self.store = store
        vm.onUnpin = { [weak self] in self?.unpinned() }
        vm.openSettings = { [weak self] in
            self?.setHovering(false)
            openSettings()
        }
    }

    func show() {
        let panel = IslandPanel(contentRect: .zero, styleMask: [.borderless, .nonactivatingPanel],
                                backing: .buffered, defer: false)
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = false
        panel.level = .statusBar + 8   // 盖过菜单栏
        panel.collectionBehavior = [.canJoinAllSpaces, .stationary, .fullScreenAuxiliary, .ignoresCycle]
        panel.isMovable = false
        panel.ignoresMouseEvents = true
        panel.acceptsMouseMovedEvents = true
        panel.contentView = IslandHostingView(rootView: IslandRootView(vm: vm, engine: engine, store: store))
        panel.allowsKey = { [weak self] in
            if case .jobs = self?.vm.page { return true }
            return false
        }
        self.panel = panel
        applyDisplayMode(store.settings.displayMode)

        // 状态栏图标会随其他应用的开关和内容变化而移动，避免在每次鼠标移动时查询窗口列表。
        Timer.publish(every: 3, on: .main, in: .common).autoconnect().sink { [weak self] _ in
            self?.updateWingPlacement()
        }.store(in: &cancellables)

        monitors.append(NSEvent.addGlobalMonitorForEvents(matching: [.mouseMoved, .leftMouseDragged]) { [weak self] _ in
            MainActor.assumeIsolated { self?.handleMouse() }
        } as Any)
        monitors.append(NSEvent.addLocalMonitorForEvents(matching: [.mouseMoved, .leftMouseDragged, .mouseExited]) { [weak self] e in
            self?.handleMouse()
            return e
        } as Any)

        observers.append(NotificationCenter.default.addObserver(
            forName: NSApplication.didChangeScreenParametersNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self, self.store.settings.displayMode != .statusBar || self.statusBarPopupActive else { return }
                if self.vm.floating { self.placePet() }
                self.reposition()
            }
        })
        observers.append(NSWorkspace.shared.notificationCenter.addObserver(
            forName: NSWorkspace.activeSpaceDidChangeNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self, self.store.settings.displayMode != .statusBar || self.statusBarPopupActive else { return }
                self.panel?.orderFrontRegardless()
                if self.vm.floating { self.pet?.orderFrontRegardless() }
            }
        })
        // 菜单（轮询间隔等）打开期间，鼠标会移到形状外，此时不要收起面板。
        observers.append(NotificationCenter.default.addObserver(forName: NSMenu.didBeginTrackingNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.menuTracking = true; self?.collapseWork?.cancel(); self?.collapseWork = nil }
        })
        observers.append(NotificationCenter.default.addObserver(forName: NSMenu.didEndTrackingNotification, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated {
                self?.menuTracking = false
                DispatchQueue.main.asyncAfter(deadline: .now() + 0.2) { self?.handleMouse() }
            }
        })
        // 设置里换了显示的屏幕
        store.$settings.map(\.islandScreen).removeDuplicates().dropFirst().receive(on: DispatchQueue.main).sink { [weak self] v in
            MainActor.assumeIsolated {
                NSScreen.islandPreference = v
                self?.reposition()
            }
        }.store(in: &cancellables)
        store.$settings.map(\.displayMode).removeDuplicates().dropFirst().receive(on: DispatchQueue.main).sink { [weak self] mode in
            MainActor.assumeIsolated { self?.applyDisplayMode(mode) }
        }.store(in: &cancellables)
        // 事件提示出现时，刘海区域变大，也要能悬停展开；状态栏模式下异常事件可自动弹出。
        engine.$currentEvent.sink { [weak self] event in
            DispatchQueue.main.async {
                guard let self else { return }
                self.handleStatusBarEvent(event)
                self.handleMouse()
            }
        }.store(in: &cancellables)
        engine.$snapshots.receive(on: DispatchQueue.main).sink { [weak self] _ in
            MainActor.assumeIsolated { self?.handleStatusBarProblems() }
        }.store(in: &cancellables)
    }

    /// 取消固定后，如果鼠标已经不在面板上就收起。
    func unpinned() { handleMouse() }

    private func currentProblemHosts() -> Set<UUID> {
        Set(engine.orderedHosts.filter { $0.1.health.isProblem }.map { $0.0.id })
    }

    private func hideStatusBarPopup() {
        statusBarPopupActive = false
        panel?.ignoresMouseEvents = true
        panel?.orderOut(nil)
    }

    private func handleStatusBarEvent(_ event: IslandEvent?) {
        guard store.settings.displayMode == .statusBar else { return }
        if let event, store.settings.statusBarPopupOnError, event.kind == .failed || event.kind == .warning {
            statusBarPopupActive = true
            reposition()
            panel?.orderFrontRegardless()
        } else if event == nil, statusBarPopupActive, !vm.hovering {
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.35) { [weak self] in
                guard let self, self.store.settings.displayMode == .statusBar,
                      self.statusBarPopupActive, !self.vm.hovering, self.engine.currentEvent == nil else { return }
                self.hideStatusBarPopup()
            }
        }
    }

    private func handleStatusBarProblems() {
        let now = currentProblemHosts()
        let added = now.subtracting(knownProblemHosts)
        knownProblemHosts = now
        guard !added.isEmpty, store.settings.displayMode == .statusBar, store.settings.statusBarPopupOnError else { return }
        statusBarPopupActive = true
        reposition()
        panel?.orderFrontRegardless()
        vm.pinned = true
        setHovering(true)
    }

    private func applyDisplayMode(_ mode: DisplayMode) {
        setHovering(false)
        vm.statusBarMode = mode == .statusBar
        statusBarPopupActive = false
        knownProblemHosts = currentProblemHosts()
        if mode == .statusBar {
            vm.floating = false
            pet?.orderOut(nil)
            pet = nil
            panel?.ignoresMouseEvents = true
            panel?.orderOut(nil)
            return
        }
        vm.floating = mode == .pet
        panel?.level = vm.floating ? .floating : .statusBar + 8
        if vm.floating {
            if pet == nil { makePet() }
            placePet()
        } else {
            pet?.orderOut(nil)
            pet = nil
        }
        reposition()
        panel?.orderFrontRegardless()
        if vm.floating { pet?.orderFrontRegardless() }
        handleMouse()
    }

    private func makePet() {
        let size = DesktopPetView.size
        let pet = IslandPanel(contentRect: NSRect(x: 0, y: 0, width: size, height: size),
                              styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        pet.isOpaque = false
        pet.backgroundColor = .clear
        pet.hasShadow = false
        pet.level = .floating + 1
        pet.collectionBehavior = [.canJoinAllSpaces, .stationary, .fullScreenAuxiliary, .ignoresCycle]
        pet.isMovable = false
        pet.acceptsMouseMovedEvents = true
        let view = DesktopPetHostingView(rootView: DesktopPetView(engine: engine, store: store))
        view.toolTip = L("拖动可以移动；点一下固定面板", "Drag to move; click to pin the panel")
        view.onClick = { [weak self] in
            guard let self else { return }
            if self.vm.pinned {
                self.setHovering(false)
            } else {
                self.setHovering(true)
                self.vm.pinned = true
            }
        }
        view.onMove = { [weak self] in
            self?.setHovering(false)
            self?.reposition()
        }
        view.onDrop = { [weak self] in
            guard let self, let pet = self.pet else { return }
            self.placePet(near: pet.frame.origin)
            self.store.settings.macPetPosition = pet.frame.origin
            self.reposition()
        }
        pet.contentView = view
        self.pet = pet
    }

    private func placePet(near position: NSPoint? = nil) {
        guard let pet, let primary = NSScreen.screens.first else { return }
        let size = DesktopPetView.size
        let saved = position ?? store.settings.macPetPosition
        let screen = saved.flatMap { origin in
            NSScreen.screens.first { $0.frame.contains(NSPoint(x: origin.x + size / 2, y: origin.y + size / 2)) }
        }
        let work = (screen ?? primary).visibleFrame
        let origin = screen != nil ? (saved ?? .zero) : NSPoint(x: work.maxX - size - 36, y: work.minY + 36)
        pet.setFrameOrigin(NSPoint(x: min(max(origin.x, work.minX), work.maxX - size),
                                   y: min(max(origin.y, work.minY), work.maxY - size)))
    }

    func reposition() {
        guard let panel else { return }
        if vm.floating, let pet, let screen = pet.screen ?? NSScreen.screens.first {
            let work = screen.visibleFrame
            let g = NotchGeometry(notchWidth: 0, notchHeight: 32, hasNotch: false, screenFrame: work)
            let size = IslandLayout.panelSize(g)
            let anchorBottom = work.maxY - pet.frame.maxY >= pet.frame.minY - work.minY
            let shapeWidth = IslandLayout.spec(mode: .expanded, geometry: g, contentHeight: 0).size.width
            let above = work.maxY - pet.frame.maxY, below = pet.frame.minY - work.minY
            let left = pet.frame.minX - work.minX, right = work.maxX - pet.frame.maxX
            var preferredCenter = pet.frame.midX
            if max(above, below) < size.height && max(left, right) >= shapeWidth + 4 {
                preferredCenter = left >= right ? pet.frame.minX - 4 - shapeWidth / 2
                                                : pet.frame.maxX + 4 + shapeWidth / 2
            }
            let center = min(max(preferredCenter, work.minX + shapeWidth / 2), work.maxX - shapeWidth / 2)
            let proposedY = anchorBottom ? pet.frame.maxY + 4 : pet.frame.minY - size.height - 4
            let y = min(max(proposedY, work.minY), max(work.minY, work.maxY - size.height))
            vm.geometry = g
            vm.anchorBottom = anchorBottom
            panel.setFrame(NSRect(x: center - size.width / 2, y: y,
                                  width: size.width, height: size.height), display: true)
            return
        }
        let g = NotchGeometry.current()
        vm.anchorBottom = false
        vm.geometry = g
        updateWingPlacement()
        let size = IslandLayout.panelSize(g)
        panel.setFrame(NSRect(x: g.midX - size.width / 2, y: g.screenFrame.maxY - size.height,
                              width: size.width, height: size.height), display: true)
    }

    private func updateWingPlacement() {
        guard store.settings.displayMode == .island, vm.geometry.hasNotch,
              store.settings.collapsedStyle != .never else { return }
        let left = vm.geometry.rightWingOverlapsStatusItem()
        if left != vm.geometry.wingsOnLeft { vm.geometry.wingsOnLeft = left }
    }

    /// 当前形状在屏幕上的矩形。
    private func shapeRect(for mode: IslandMode) -> NSRect {
        let g = vm.geometry
        let spec = IslandLayout.spec(mode: mode, geometry: g, contentHeight: vm.contentHeight(engine.cardHosts, fold: store.settings.foldIdleHosts))
        if vm.floating, let frame = panel?.frame {
            return NSRect(x: frame.midX - spec.size.width / 2,
                          y: vm.anchorBottom ? frame.minY : frame.maxY - spec.size.height,
                          width: spec.size.width, height: spec.size.height)
        }
        return NSRect(x: g.midX + spec.offsetX - spec.size.width / 2, y: g.screenFrame.maxY - spec.size.height,
                      width: spec.size.width, height: spec.size.height)
    }

    private func handleMouse() {
        guard store.settings.displayMode != .statusBar || statusBarPopupActive else { return }
        let p = NSEvent.mouseLocation
        let petRect = vm.floating ? pet?.frame : nil
        if petView?.isDragging == true { return }
        if vm.hovering {
            let shape = shapeRect(for: .expanded)
            // 面板比形状大：只有鼠标在形状里时才接收点击，形状外的透明区域让点击穿透到下面的窗口。
            panel?.ignoresMouseEvents = !shape.insetBy(dx: -2, dy: -2).contains(p)
            let rect = shape.insetBy(dx: -12, dy: -12)
            if rect.contains(p) || petRect?.insetBy(dx: -6, dy: -6).contains(p) == true || vm.pinned || menuTracking {
                collapseWork?.cancel(); collapseWork = nil
            } else if collapseWork == nil {
                let work = DispatchWorkItem { [weak self] in self?.setHovering(false) }
                collapseWork = work
                // 在详情等二级页面里多给一点余量，避免鼠标稍微滑出就丢失页面。
                DispatchQueue.main.asyncAfter(deadline: .now() + (vm.page == .list ? 0.25 : 0.7), execute: work)
            }
        } else {
            let mode = IslandLayout.mode(hovering: false, engine: engine,
                                         style: vm.statusBarMode ? .never : store.settings.collapsedStyle,
                                         agentMode: IslandLayout.prefersAgentMode(engine: engine, settings: store.settings))
            var rect = petRect ?? shapeRect(for: mode)
            if petRect != nil && engine.currentEvent != nil {
                rect = rect.union(shapeRect(for: .toast))
            }
            // 没有刘海或隐藏状态时，给一个合理的最小触发区域。
            if petRect == nil && rect.width < 160 {
                rect = rect.insetBy(dx: -(160 - rect.width) / 2, dy: 0)
            }
            rect = rect.insetBy(dx: mode == .collapsed && vm.geometry.wingsOnLeft ? 0 : -2, dy: -2)
            if rect.contains(p) {
                if expandWork == nil {
                    let work = DispatchWorkItem { [weak self] in
                        guard let self else { return }
                        self.expandWork = nil
                        if rect.contains(NSEvent.mouseLocation) { self.setHovering(true) }
                    }
                    expandWork = work
                    DispatchQueue.main.asyncAfter(deadline: .now() + 0.14, execute: work)
                }
            } else {
                expandWork?.cancel(); expandWork = nil
            }
        }
    }

    func closeForWorkbench() { setHovering(false) }

    func openAgentMode() {
        if store.settings.displayMode == .statusBar {
            store.settings.displayMode = .island
            applyDisplayMode(.island)
        }
        vm.page = .list
        vm.isAgentMode = true
        vm.pinned = true
        setHovering(true, keepAgentMode: true)
    }

    private func setHovering(_ on: Bool, keepAgentMode: Bool = false) {
        collapseWork?.cancel(); collapseWork = nil
        expandWork?.cancel(); expandWork = nil
        guard vm.hovering != on else {
            if on && keepAgentMode { vm.isAgentMode = true }
            return
        }
        // 弹窗期间悬停展开：直接跳到触发该提醒的上下文（Agent 提醒进 AgentIsland → 会话页，服务器提醒进 ServerIsland）。
        let activeEvent = on ? engine.currentEvent : nil
        if on && !keepAgentMode {
            if let ev = activeEvent {
                vm.isAgentMode = ev.isAgent
                if ev.isAgent { vm.agentTab = .sessions }
                else { vm.page = .list }
            } else {
                vm.isAgentMode = IslandLayout.prefersAgentMode(engine: engine, settings: store.settings)
            }
        }
        vm.hovering = on
        if !on { vm.page = .list; vm.agentTab = .usage; vm.pinned = false; vm.showIdle = false }
        panel?.ignoresMouseEvents = !on || (vm.floating && !shapeRect(for: .expanded).contains(NSEvent.mouseLocation))
        if on {
            engine.dismissEvent()
            NSHapticFeedbackManager.defaultPerformer.perform(.alignment, performanceTime: .now)
        } else if store.settings.displayMode == .statusBar && statusBarPopupActive && engine.currentEvent == nil {
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.35) { [weak self] in
                guard let self, self.store.settings.displayMode == .statusBar,
                      self.statusBarPopupActive, !self.vm.hovering, self.engine.currentEvent == nil else { return }
                self.hideStatusBarPopup()
            }
        }
    }
}
