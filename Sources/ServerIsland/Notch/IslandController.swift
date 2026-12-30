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
    private let petMotion = DesktopPetMotion()
    private var petView: DesktopPetHostingView? { pet?.contentView as? DesktopPetHostingView }
    private var dockEdge: PetPeekEdge = .none
    private var petTucked = false
    private var petPointerNear = false
    private var petRestOrigin: NSPoint?
    private var monitors: [Any] = []
    private var observers: [NSObjectProtocol] = []
    private var expandWork: DispatchWorkItem?
    private var collapseWork: DispatchWorkItem?
    private var cancellables: Set<AnyCancellable> = []
    private var menuTracking = false
    private var appliedMode: DisplayMode?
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
        store.$settings.map(\.petSize).removeDuplicates().dropFirst().receive(on: DispatchQueue.main).sink { [weak self] _ in
            MainActor.assumeIsolated { self?.resizePet() }
        }.store(in: &cancellables)
        store.$settings.map(\.petEdgeDock).removeDuplicates().dropFirst().receive(on: DispatchQueue.main).sink { [weak self] _ in
            MainActor.assumeIsolated { self?.updatePetDocking(animated: true) }
        }.store(in: &cancellables)
        store.$settings.map(\.petStyle).removeDuplicates().receive(on: DispatchQueue.main).sink { [weak self] style in
            MainActor.assumeIsolated { self?.petMotion.is2DStyle = (style != .voxel3d) }
        }.store(in: &cancellables)
        // 事件提示出现时，刘海区域变大，也要能悬停展开；状态栏模式下异常事件可自动弹出；桌宠模式弹出极简像素气泡。
        engine.$currentEvent.sink { [weak self] event in
            DispatchQueue.main.async {
                guard let self else { return }
                self.handleStatusBarEvent(event)
                self.handlePetEvent(event)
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
        guard store.settings.displayMode == .statusBar else { return }
        let now = currentProblemHosts()
        let added = now.subtracting(knownProblemHosts)
        knownProblemHosts = now
        guard !added.isEmpty, store.settings.statusBarPopupOnError else { return }
        statusBarPopupActive = true
        reposition()
        panel?.orderFrontRegardless()
        vm.pinned = true
        setHovering(true)
    }

    private func applyDisplayMode(_ mode: DisplayMode) {
        guard mode != appliedMode else { return }
        appliedMode = mode
        setHovering(false)
        vm.statusBarMode = mode == .statusBar
        statusBarPopupActive = false
        knownProblemHosts = currentProblemHosts()
        if mode == .statusBar {
            vm.floating = false
            petMotion.stop()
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
            petMotion.is2DStyle = (store.settings.petStyle != .voxel3d)
            petMotion.start()
            placePet()
            updatePetDocking(animated: false)
        } else {
            petMotion.stop()
            pet?.orderOut(nil)
            pet = nil
        }
        reposition()
        panel?.orderFrontRegardless()
        if vm.floating { pet?.orderFrontRegardless() }
        handleMouse()
    }

    private func makePet() {
        let size = store.settings.petSize.windowSize
        let pet = IslandPanel(contentRect: NSRect(x: 0, y: 0, width: size, height: size),
                              styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        pet.isOpaque = false
        pet.backgroundColor = .clear
        pet.hasShadow = false
        pet.level = .floating + 1
        pet.collectionBehavior = [.canJoinAllSpaces, .stationary, .fullScreenAuxiliary, .ignoresCycle]
        pet.isMovable = false
        pet.acceptsMouseMovedEvents = true
        let view = DesktopPetHostingView(rootView: DesktopPetView(engine: engine, store: store, motion: petMotion))
        view.toolTip = L("拖动移动 · 单击开关面板 · 双击摸一摸 · 右键菜单",
                         "Drag to move · Click to toggle the panel · Double-click to pet · Right-click for menu")
        view.onClick = { [weak self] in
            guard let self else { return }
            self.petMotion.poke(spin: false, showHeart: false)
            if self.vm.hovering {
                self.setHovering(false)
            } else {
                self.vm.pinned = false
                self.setHovering(true)
                // 等待区分单双击期间，鼠标可能已经移出了桌宠和面板。
                self.handleMouse()
            }
        }
        view.onDoubleClick = { [weak self] in
            self?.petMotion.poke(spin: true, showHeart: true)
        }
        view.onDragStart = { [weak self] in
            self?.petTucked = false
            self?.petMotion.setPeek(edge: .none, active: false, animated: false)
            self?.petMotion.beginDrag()
        }
        view.onDragDelta = { [weak self] dx in
            self?.petMotion.dragDelta(dx: Double(dx))
        }
        view.onMove = { [weak self] in
            self?.setHovering(false)
            self?.reposition()
        }
        view.onDrop = { [weak self] in
            guard let self, let pet = self.pet else { return }
            self.petMotion.endDrag()
            self.placePet(near: pet.frame.origin)
            self.petRestOrigin = pet.frame.origin
            self.store.settings.macPetPosition = pet.frame.origin
            self.updatePetDocking(animated: true)
            self.reposition()
        }
        view.makeContextMenu = { [weak self] in self?.buildPetMenu() }
        pet.contentView = view
        self.pet = pet
    }

    private func resizePet() {
        guard let pet, vm.floating else { return }
        let newSize = store.settings.petSize.windowSize
        let center = NSPoint(x: pet.frame.midX, y: pet.frame.midY)
        let origin = NSPoint(x: center.x - newSize / 2, y: center.y - newSize / 2)
        pet.setFrame(NSRect(origin: origin, size: NSSize(width: newSize, height: newSize)), display: true)
        placePet(near: origin)
        petRestOrigin = pet.frame.origin
        store.settings.macPetPosition = pet.frame.origin
        updatePetDocking(animated: false)
        reposition()
    }

    private func handlePetEvent(_ event: IslandEvent?) {
        guard vm.floating, let event else { return }
        let sceneCueHandled = store.settings.petStyle == .voxel3d && petMotion.receiveJobCue(event)
        switch event.kind {
        case .finished:
            petMotion.showBubble(icon: "checkmark", text: L("完成", "Done"), tint: Theme.mint, duration: 5.5, celebrate: !sceneCueHandled)
        case .failed:
            petMotion.showBubble(icon: "exclamationmark", text: L("失败", "Fail"), tint: Theme.coral, duration: 6.5)
        case .warning:
            petMotion.showBubble(icon: "exclamationmark.triangle.fill", text: "", tint: Theme.amber, duration: 5.5)
        case .started:
            petMotion.showBubble(icon: "play.fill", text: "", tint: Theme.cyan, duration: 3.5)
        case .info:
            petMotion.showBubble(icon: "sparkles", text: "", tint: Theme.blue, duration: 4.5)
        }
        updatePetDocking(animated: true)
    }

    private func detectDockEdge(for origin: NSPoint, size: CGFloat, in work: NSRect) -> PetPeekEdge {
        // 仅吸附左 / 右屏幕边缘（从侧边探出半个小脑袋并扒住边缘），不再莫名跳到底部
        let threshold: CGFloat = 56
        let distLeft = origin.x - work.minX
        let distRight = work.maxX - (origin.x + size)
        if distLeft <= threshold && distLeft <= distRight { return .left }
        if distRight <= threshold { return .right }
        return .none
    }

    private func updatePetDocking(animated: Bool) {
        guard let pet, vm.floating else { return }
        let size = store.settings.petSize.windowSize
        let base = petRestOrigin ?? store.settings.macPetPosition ?? pet.frame.origin
        let screen = NSScreen.screens.first { $0.frame.contains(NSPoint(x: base.x + size / 2, y: base.y + size / 2)) }
            ?? pet.screen ?? NSScreen.screens.first
        guard let work = screen?.visibleFrame else { return }

        let clampedBase = NSPoint(x: min(max(base.x, work.minX), work.maxX - size),
                                  y: min(max(base.y, work.minY), work.maxY - size))
        dockEdge = store.settings.petEdgeDock ? detectDockEdge(for: clampedBase, size: size, in: work) : .none

        let shouldReveal = !store.settings.petEdgeDock || dockEdge == .none
            || petPointerNear || vm.hovering || vm.pinned || menuTracking
            || petView?.isDragging == true || petMotion.bubble != nil || engine.hasProblem
        let wantPeek = !shouldReveal
        petTucked = wantPeek

        // 窗口始终完整贴齐屏幕左 / 右边（绝不挤出屏幕或跨进副屏），由画布内部侧身探头 + 小手扒边缘
        var target = clampedBase
        if dockEdge == .left { target.x = work.minX }
        else if dockEdge == .right { target.x = work.maxX - size }

        petMotion.restYaw = dockEdge == .left ? 0.16 : (dockEdge == .right ? -0.16 : -0.20)
        petMotion.setPeek(edge: dockEdge, active: wantPeek, animated: animated)

        let targetFrame = NSRect(origin: target, size: NSSize(width: size, height: size))
        guard hypot(pet.frame.origin.x - target.x, pet.frame.origin.y - target.y) > 0.5 else { return }
        if animated {
            NSAnimationContext.runAnimationGroup { ctx in
                ctx.duration = 0.20
                ctx.timingFunction = CAMediaTimingFunction(name: .easeOut)
                pet.animator().setFrame(targetFrame, display: true)
            }
        } else {
            pet.setFrame(targetFrame, display: true)
        }
    }

    private func buildPetMenu() -> NSMenu {
        let menu = NSMenu()
        func addItem(_ title: String, checked: Bool = false, action: @escaping () -> Void) -> NSMenuItem {
            let item = BlockMenuItem(title: title, actionBlock: action)
            item.state = checked ? .on : .off
            return item
        }
        menu.addItem(addItem(L("打开工作台", "Open Workbench")) { [weak self] in self?.vm.openWorkbench() })
        if store.settings.agentIslandEnabled {
            let nextAgent = !vm.isAgentMode
            menu.addItem(addItem(nextAgent ? L("切换到 AgentIsland", "Switch to AgentIsland")
                                           : L("切换到 ServerIsland", "Switch to ServerIsland")) { [weak self] in
                guard let self, self.store.settings.agentIslandEnabled else { return }
                self.vm.page = .list
                self.vm.isAgentMode = nextAgent
                self.vm.pinned = true
                self.setHovering(true, keepAgentMode: true)
            })
        }
        menu.addItem(addItem(L("立即刷新", "Refresh Now")) { [weak self] in self?.engine.refreshAll() })
        menu.addItem(addItem(L("摸一摸 Tako", "Pet Tako")) { [weak self] in
            self?.petMotion.poke(spin: true, showHeart: true)
        })
        menu.addItem(.separator())

        let styleItem = NSMenuItem(title: L("桌宠风格", "Pet Style"), action: nil, keyEquivalent: "")
        let styleMenu = NSMenu()
        for style in PetStyle.allCases {
            styleMenu.addItem(addItem(style.label, checked: store.settings.petStyle == style) { [weak self] in
                self?.store.settings.petStyle = style
            })
        }
        styleItem.submenu = styleMenu
        menu.addItem(styleItem)

        let sizeItem = NSMenuItem(title: L("桌宠大小", "Pet Size"), action: nil, keyEquivalent: "")
        let sizeMenu = NSMenu()
        for sz in PetSize.allCases {
            sizeMenu.addItem(addItem(sz.label, checked: store.settings.petSize == sz) { [weak self] in
                self?.store.settings.petSize = sz
            })
        }
        sizeItem.submenu = sizeMenu
        menu.addItem(sizeItem)

        menu.addItem(addItem(L("边缘贴边半隐藏", "Edge Auto-Peek"), checked: store.settings.petEdgeDock) { [weak self] in
            guard let self else { return }
            self.store.settings.petEdgeDock.toggle()
        })
        menu.addItem(.separator())

        let modeItem = NSMenuItem(title: L("显示方式", "Display Mode"), action: nil, keyEquivalent: "")
        let modeMenu = NSMenu()
        for dm in DisplayMode.allCases {
            modeMenu.addItem(addItem(dm.label, checked: store.settings.displayMode == dm) { [weak self] in
                self?.store.settings.displayMode = dm
            })
        }
        modeItem.submenu = modeMenu
        menu.addItem(modeItem)
        menu.addItem(addItem(L("设置…", "Settings…")) { [weak self] in self?.vm.openSettings() })
        return menu
    }

    private func placePet(near position: NSPoint? = nil) {
        guard let pet, let primary = NSScreen.screens.first else { return }
        let size = store.settings.petSize.windowSize
        let saved = position ?? store.settings.macPetPosition
        let screen = saved.flatMap { origin in
            NSScreen.screens.first { $0.frame.contains(NSPoint(x: origin.x + size / 2, y: origin.y + size / 2)) }
        }
        let work = (screen ?? primary).visibleFrame
        let origin = screen != nil ? (saved ?? .zero) : NSPoint(x: work.maxX - size - 36, y: work.minY + 36)
        let clamped = NSPoint(x: min(max(origin.x, work.minX), work.maxX - size),
                              y: min(max(origin.y, work.minY), work.maxY - size))
        petRestOrigin = clamped
        pet.setFrame(NSRect(origin: clamped, size: NSSize(width: size, height: size)), display: true)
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
        let size = IslandLayout.panelSize(g)
        panel.setFrame(NSRect(x: g.midX - size.width / 2, y: g.screenFrame.maxY - size.height,
                              width: size.width, height: size.height), display: true)
    }

    /// 当前形状在屏幕上的矩形。
    private func shapeRect(for mode: IslandMode) -> NSRect {
        let g = vm.geometry
        let contentHeight: CGFloat = mode == .expanded
            ? vm.contentHeight(engine.cardHosts, fold: store.settings.foldIdleHosts, agentEnabled: store.settings.agentIslandEnabled)
            : 0
        let spec = IslandLayout.spec(mode: mode, geometry: g, contentHeight: contentHeight)
        if vm.floating, let frame = panel?.frame {
            return NSRect(x: frame.midX - spec.size.width / 2,
                          y: vm.anchorBottom ? frame.minY : frame.maxY - spec.size.height,
                          width: spec.size.width, height: spec.size.height)
        }
        return NSRect(x: g.midX - spec.size.width / 2, y: g.screenFrame.maxY - spec.size.height,
                      width: spec.size.width, height: spec.size.height)
    }

    private func handleMouse() {
        guard store.settings.displayMode != .statusBar || statusBarPopupActive else { return }
        let p = NSEvent.mouseLocation
        let petRect = vm.floating ? pet?.frame : nil
        if let pr = petRect, petView?.isDragging != true {
            let near = pr.insetBy(dx: -10, dy: -10).contains(p)
            // 复用悬停事件，只移动五官，不改变面板的命中区域。
            let follow = store.settings.petStyle == .voxel3d && pr.insetBy(dx: -36, dy: -36).contains(p)
            petMotion.look(at: follow ? CGPoint(x: (p.x - pr.midX) / (pr.width * 1.8),
                                                y: (pr.midY - p.y) / pr.height + 0.13) : nil)
            if near != petPointerNear {
                petPointerNear = near
                if store.settings.petEdgeDock && dockEdge != .none {
                    updatePetDocking(animated: true)
                }
            }
        }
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
        } else if !vm.floating {
            // 鼠标不在屏幕顶部附近时直接短路，避免全屏移动鼠标时高频重算会话与布局。
            let maxTriggerHeight = max(vm.geometry.notchHeight, 38) + IslandLayout.toastBody + 28
            guard p.y >= vm.geometry.screenFrame.maxY - maxTriggerHeight else {
                expandWork?.cancel(); expandWork = nil
                return
            }
            let mode = IslandLayout.mode(hovering: false, engine: engine,
                                         style: vm.statusBarMode ? .never : store.settings.collapsedStyle,
                                         agentMode: IslandLayout.prefersAgentMode(engine: engine, settings: store.settings))
            // 桌宠悬停只跟随视线 / 探头。保留顶部灵动岛原有的悬停展开。
            var rect = shapeRect(for: mode)
            // 没有刘海或隐藏状态时，给一个合理的最小触发区域。
            if rect.width < 160 {
                rect = rect.insetBy(dx: -(160 - rect.width) / 2, dy: 0)
            }
            rect = rect.insetBy(dx: -2, dy: -2)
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

    func disableAgentMode() {
        guard vm.isAgentMode else { return }
        vm.isAgentMode = false
        vm.page = .list
    }

    func openAgentMode() {
        guard store.settings.agentIslandEnabled else { return }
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
            if on && keepAgentMode && store.settings.agentIslandEnabled { vm.isAgentMode = true }
            return
        }
        // 弹窗期间悬停展开：直接跳到触发该提醒的上下文（Agent 提醒进 AgentIsland → 会话页，服务器提醒进 ServerIsland）。
        let activeEvent = on ? engine.currentEvent : nil
        if on && !keepAgentMode {
            if let ev = activeEvent {
                let openAgent = ev.isAgent && store.settings.agentIslandEnabled
                vm.isAgentMode = openAgent
                if openAgent { vm.agentTab = .sessions }
                else { vm.page = .list }
            } else {
                vm.isAgentMode = IslandLayout.prefersAgentMode(engine: engine, settings: store.settings)
            }
        } else if on && !store.settings.agentIslandEnabled {
            vm.isAgentMode = false
        }
        vm.hovering = on
        if !on {
            vm.page = .list; vm.agentTab = .usage; vm.pinned = false; vm.showIdle = false
            if panel?.isKeyWindow == true { panel?.resignKey() }
        }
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
        if vm.floating {
            updatePetDocking(animated: true)
            reposition()
        }
    }
}

/// 供右键菜单使用的闭包式 NSMenuItem。
private final class BlockMenuItem: NSMenuItem {
    private let block: () -> Void
    init(title: String, actionBlock: @escaping () -> Void) {
        self.block = actionBlock
        super.init(title: title, action: #selector(invoke), keyEquivalent: "")
        self.target = self
    }
    @available(*, unavailable) required init(coder: NSCoder) { fatalError() }
    @objc private func invoke() { block() }
}
