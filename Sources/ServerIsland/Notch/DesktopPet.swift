import AppKit
import SwiftUI

/// 桌宠的交互姿态（看向鼠标、拖拽倾斜、落地回弹、庆祝转圈、提示气泡）。
/// 节能策略：静止待机时自动降为低频呼吸（2.5 fps），仅在鼠标靠近、拖拽或播放旋转/回弹动画时临时提频。
@MainActor
final class DesktopPetMotion: ObservableObject {
    @Published var yaw: Double = -0.22
    @Published var pitch: Double = 0.24
    @Published var roll: Double = 0
    @Published var squash: Double = 0
    @Published var tick: Int = 0
    @Published var isDragging = false
    @Published var waveUntil: Date = .distantPast
    @Published var bubble: PetBubble?
    @Published var peekEdge: PetPeekEdge = .none
    @Published var peekProgress: Double = 0

    private var sceneCue: (id: UUID, scene: Tako3DScene, expiresAt: Date)?
    var isSpinning: Bool { spinRemaining > 0.05 }

    /// 任务完成/失败时触发对应的内置矢量场景提示（打印机吐绿勾单 / 机柜爆闪），返回是否已接管庆祝动作。
    @discardableResult
    func receiveJobCue(_ event: IslandEvent) -> Bool {
        guard !event.isAgent, event.jobID != nil, sceneCue?.id != event.id else { return false }
        let scene: Tako3DScene
        switch event.kind {
        case .finished:
            guard !(event.push?.source == .process && event.push?.note != nil) else { return false }
            scene = .printer
        case .failed:
            guard event.push?.state?.uppercased().contains("CANCEL") != true else { return false }
            scene = .rackCrash
        default: return false
        }
        sceneCue = (event.id, scene, Date().addingTimeInterval(4.5))
        squash = scene == .printer ? -0.12 : 0.14
        bounceVelocity = scene == .printer ? 0.9 : -0.7
        wake(for: 4.5)
        return true
    }

    func activeSceneCue(now: Date = Date()) -> Tako3DScene? {
        guard let cue = sceneCue, now < cue.expiresAt else { return nil }
        return cue.scene
    }

    private(set) var phase = 0.0
    private var gaze: CGPoint?
    private var targetYaw: Double { gaze.map { Double($0.x) } ?? restYaw }
    private var targetPitch: Double { gaze.map { Double($0.y) } ?? 0.13 }

    func look(at point: CGPoint?) {
        guard point != gaze else { return }
        gaze = point
        wake(for: 0.55)
    }

    private var targetRoll: Double = 0
    private var targetPeek: Double = 0
    private var spinRemaining: Double = 0
    private var bounceVelocity: Double = 0
    private var activeUntil: Date = .distantPast
    private var timer: Timer?
    private var runningFast = false
    private var lastTickStep: Date = .distantPast
    var restYaw: Double = -0.16
    var is2DStyle = false

    private func setIfChanged(_ prop: ReferenceWritableKeyPath<DesktopPetMotion, Double>, _ next: Double, eps: Double = 1e-5) {
        if abs(self[keyPath: prop] - next) > eps {
            self[keyPath: prop] = next
        }
    }

    func setPeek(edge: PetPeekEdge, active: Bool, animated: Bool = true) {
        let nextTarget = (edge != .none && active) ? 1.0 : 0.0
        if edge != .none { peekEdge = edge }
        targetPeek = nextTarget
        if !animated {
            peekProgress = nextTarget
            if nextTarget == 0 { peekEdge = edge }
        } else if abs(peekProgress - nextTarget) > 0.005 {
            wake(for: 0.7)
        }
    }

    func start() {
        yaw = restYaw
        gaze = nil
        schedule(fast: false)
    }

    func stop() {
        timer?.invalidate()
        timer = nil
    }

    func beginDrag() {
        isDragging = true
        targetRoll = 0
        wake(for: 2.0)
    }

    func dragDelta(dx: Double) {
        targetRoll = max(-0.26, min(0.26, -dx * 0.022))
        wake(for: 0.8)
    }

    func endDrag() {
        isDragging = false
        targetRoll = 0
        squash = 0.20
        bounceVelocity = -0.8
        wake(for: 1.0)
    }

    /// 轻点 / 摸一摸互动：触发挥手、小跳回弹，可选 360° 开心转圈和气泡。
    func poke(spin: Bool = false, showHeart: Bool = false) {
        waveUntil = Date().addingTimeInterval(2.2)
        squash = -0.14
        bounceVelocity = 1.2
        if spin { spinRemaining += .pi * 2 }
        if showHeart {
            showBubble(icon: "heart.fill", text: "", tint: Color(red: 1.00, green: 0.48, blue: 0.65), duration: 2.6)
        }
        wake(for: 2.2)
    }

    /// 任务完成或提醒到达时弹出简短像素气泡，完成时顺带转一圈庆祝。
    func showBubble(icon: String, text: String, tint: Color, duration: TimeInterval = 5.0, celebrate: Bool = false) {
        bubble = PetBubble(icon: icon, text: text, tint: tint, expiresAt: Date().addingTimeInterval(duration))
        if celebrate {
            spinRemaining += .pi * 2
            squash = -0.14
            bounceVelocity = 1.0
        }
        wake(for: celebrate ? 1.8 : 0.6)
    }

    private func wake(for seconds: TimeInterval) {
        let until = Date().addingTimeInterval(seconds)
        if until > activeUntil { activeUntil = until }
        if !runningFast { schedule(fast: true) }
    }

    private func schedule(fast: Bool) {
        timer?.invalidate()
        runningFast = fast
        let interval = fast ? (1.0 / 24.0) : 0.40
        timer = Timer.scheduledTimer(withTimeInterval: interval, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.step(dt: interval) }
        }
    }

    private func step(dt: Double) {
        phase += dt
        let now = Date()
        if let b = bubble, now >= b.expiresAt { bubble = nil }

        let needsTick = !is2DStyle || runningFast || bubble != nil
        if needsTick && now.timeIntervalSince(lastTickStep) >= 0.38 {
            lastTickStep = now
            tick &+= 1
        }

        if !runningFast {
            setIfChanged(\.yaw, targetYaw)
            setIfChanged(\.pitch, targetPitch)
            setIfChanged(\.roll, 0)
            setIfChanged(\.squash, 0)
            return
        }

        // 平滑插值：贴边探出 + 庆祝 360° 旋转 + 拖拽倾斜与回弹
        let lerp = min(1.0, dt * 10.0)
        peekProgress += (targetPeek - peekProgress) * min(1.0, dt * 11.0)
        if abs(peekProgress - targetPeek) < 0.004 {
            peekProgress = targetPeek
            if targetPeek == 0 { peekEdge = .none }
        }
        if spinRemaining > 0.01 {
            let delta = min(spinRemaining, dt * 8.5)
            spinRemaining -= delta
            yaw += delta
        } else {
            while yaw > .pi { yaw -= .pi * 2 }
            while yaw < -.pi { yaw += .pi * 2 }
            yaw += (targetYaw - yaw) * lerp
        }
        pitch += (targetPitch - pitch) * lerp
        roll += (targetRoll - roll) * lerp

        if abs(squash) > 0.002 || abs(bounceVelocity) > 0.01 {
            bounceVelocity += (-squash * 95.0 - bounceVelocity * 11.0) * dt
            squash += bounceVelocity * dt
            squash = max(-0.22, min(0.22, squash))
        } else {
            squash = 0
            bounceVelocity = 0
        }

        let settled = !isDragging
            && spinRemaining <= 0.01
            && abs(peekProgress - targetPeek) < 0.005
            && abs(yaw - targetYaw) < 0.01
            && abs(roll - targetRoll) < 0.01
            && abs(squash) < 0.004
        if settled && now >= activeUntil {
            schedule(fast: false)
        }
    }
}

struct DesktopPetView: View {
    @ObservedObject var engine: MonitorEngine
    @ObservedObject var store: ConfigStore
    @ObservedObject var motion: DesktopPetMotion
    var agentOverride: Bool? = nil
    /// 预览渲染用：固定展示某个气泡，不走定时器。
    var previewBubble: PetBubble? = nil
    /// 预览渲染用：固定展示贴边偷看状态。
    var previewPeek: PetPeekEdge = .none
    /// 预览渲染用：固定展示内置道具场景。
    var previewScene: Tako3DScene = .standard

    private var petSize: PetSize { store.settings.petSize }
    private var winSize: CGFloat { petSize.windowSize }
    private var spriteSize: CGFloat { petSize.spriteSize }

    /// 按状态与节拍自然轮换原有姿态（键盘/咖啡/打瞌睡/星星/流汗）和 4 组内置道具场景（机柜/沙漏/打印机/爆闪）。
    private func resolvedScene(base: PetMood, isAgent: Bool, peekProg: Double) -> Tako3DScene {
        if IslandPreview.active { return previewScene }
        guard !isAgent, !motion.isDragging, peekProg < 0.05, !motion.isSpinning else { return .standard }
        let now = Date()
        if now < motion.waveUntil { return .standard }
        if let cue = motion.activeSceneCue(now: now) { return cue }
        switch base {
        case .working, .training:
            return motion.tick % 64 >= 32 ? .serverRack : .standard
        case .longTraining:
            let m = motion.tick % 96
            return (30..<60).contains(m) ? .serverRack : .standard
        case .coffee:
            return motion.tick % 64 >= 40 ? .serverRack : .standard
        case .sprint:
            return motion.tick % 48 >= 24 ? .serverRack : .standard
        case .waiting:
            return motion.tick % 64 < 44 ? .hourglass : .standard
        case .sparkle, .flower, .happy:
            return motion.tick % 24 < 12 ? .printer : .standard
        case .sad:
            return motion.tick % 48 < 32 ? .rackCrash : .standard
        default:
            return .standard
        }
    }

    private func resolvedMood(base: PetMood, isAgent: Bool) -> PetMood {
        if isAgent {
            return base == .working && motion.tick % 64 < 12 ? .music : base
        }
        let now = Date()
        if now < motion.waveUntil && [.idle, .working, .training, .longTraining, .coffee, .waiting].contains(base) {
            return .wave
        }
        switch base {
        case .idle:
            let hour = Calendar.current.component(.hour, from: now)
            if hour >= 23 || hour < 6 { return motion.tick % 64 < 48 ? .moon : .idle }
            return motion.tick % 48 < 8 ? .bubble : .idle
        case .training, .longTraining:
            if base == .longTraining && motion.tick % 96 >= 84 { return .coffee }
            return motion.tick % 32 < 10 ? .training : .working
        case .coffee: return motion.tick % 64 < 10 ? .coffee : .working
        case .sparkle, .flower: return motion.tick % 6 < 2 ? .happy : base
        default: return base
        }
    }

    var body: some View {
        let sessions = store.settings.agentIslandEnabled ? AgentIslandPage.sessions(for: engine) : []
        let isAgent = agentOverride ?? IslandLayout.prefersAgentMode(engine: engine, settings: store.settings)
        let role: PetRole = isAgent ? .agent : .server
        let baseMood = isAgent ? engine.agentPetMood : engine.petMood
        let activeMood = IslandPreview.active ? baseMood : resolvedMood(base: baseMood, isAgent: isAgent)
        let activeBubble = previewBubble ?? motion.bubble
        let peekEdge = IslandPreview.active ? previewPeek : motion.peekEdge
        let peekProg = IslandPreview.active ? (previewPeek == .none ? 0.0 : 1.0) : motion.peekProgress
        let activeScene = resolvedScene(base: baseMood, isAgent: isAgent, peekProg: peekProg)
        let badgeAlign: Alignment = (peekEdge == .right && peekProg > 0.4) ? .topLeading : .topTrailing
        let bubbleAlign: Alignment = badgeAlign == .topLeading ? .bottomLeading : .topLeading

        ZStack(alignment: badgeAlign) {
            Group {
                if store.settings.petStyle == .voxel3d {
                    // 画布占满桌宠窗口，贴边时小手能直接搭在屏幕边缘。
                    Tako3DView(
                        mood: activeMood,
                        role: role,
                        scene: activeScene,
                        size: winSize,
                        tick: IslandPreview.active ? 3 : motion.tick,
                        yaw: IslandPreview.active ? (isAgent ? 0.26 : -0.20) : motion.yaw,
                        pitch: IslandPreview.active ? 0.14 : motion.pitch,
                        roll: IslandPreview.active ? 0 : motion.roll,
                        squash: IslandPreview.active ? 0 : motion.squash,
                        dragging: motion.isDragging,
                        peekEdge: peekEdge,
                        peekProgress: peekProg,
                        phase: IslandPreview.active ? nil : motion.phase
                    )
                } else {
                    let pDir: CGFloat = peekEdge == .right ? 1 : (peekEdge == .left ? -1 : 0)
                    PetView(mood: baseMood, role: role, size: spriteSize,
                            animated: !IslandPreview.active, waveUntil: motion.waveUntil, showGlow: false)
                        .rotationEffect(.radians(motion.roll - Double(pDir) * 1.12 * peekProg))
                        .scaleEffect(x: 1 + motion.squash, y: 1 - motion.squash * 0.85)
                        .offset(x: pDir * winSize * 0.42 * peekProg)
                }
            }
            .frame(width: winSize, height: winSize, alignment: .bottom)
            .clipped()

            // 事件 / 互动气泡（精致磨砂胶囊）
            if let b = activeBubble, peekProg < 0.5 {
                frostedBubble(b)
                    .frame(maxWidth: winSize, maxHeight: winSize, alignment: bubbleAlign)
                    .transition(.scale(scale: 0.7).combined(with: .opacity))
            }

            // 任务 / 会话数量微徽章（深色磨砂胶囊 + 语义状态光点，浅/深桌面都高级利落）
            if isAgent {
                let waiting = sessions.filter { $0.state == .attention }.count
                let working = sessions.filter { $0.state == .working }.count
                let errors = sessions.filter { $0.state == .error }.count
                if waiting > 0 {
                    statusPill(Theme.amber, count: "\(waiting)")
                } else if working > 0 {
                    statusPill(Theme.mint, count: "\(working)")
                } else if errors > 0 {
                    statusPill(Theme.coral, symbol: "exclamationmark")
                }
            } else {
                if engine.hasProblem && engine.totalRunning == 0 {
                    let hasError = engine.snapshots.values.contains {
                        if case .error = $0.health { return true }
                        return false
                    }
                    statusPill(hasError ? Theme.coral : Theme.amber, symbol: "exclamationmark")
                } else if engine.totalRunning > 0 {
                    statusPill(Theme.mint, count: "\(engine.totalRunning)")
                } else if engine.totalPending > 0 {
                    statusPill(Theme.amber, count: "\(engine.totalPending)")
                }
            }
        }
        .frame(width: winSize, height: winSize)
    }

    private func frostedBubble(_ b: PetBubble) -> some View {
        let showText = !b.text.isEmpty && winSize >= 90
        return HStack(spacing: 3) {
            Image(systemName: b.icon)
                .font(.system(size: 8.5, weight: .bold))
                .foregroundStyle(b.tint)
            if showText {
                Text(b.text)
                    .font(Theme.rounded(9, .semibold).monospacedDigit())
                    .foregroundStyle(.white.opacity(0.95))
                    .lineLimit(1)
            }
        }
        .padding(.horizontal, showText ? 6.5 : 5.5)
        .frame(minWidth: 19, minHeight: 19)
        .background(Color(red: 0.08, green: 0.10, blue: 0.14).opacity(0.88), in: Capsule())
        .overlay(Capsule().strokeBorder(b.tint.opacity(0.65), lineWidth: 0.9))
        .padding(.leading, 2)
        .padding(.top, 2)
    }

    private func statusPill(_ color: Color, count: String? = nil, symbol: String? = nil) -> some View {
        HStack(spacing: 3.5) {
            if let symbol {
                Image(systemName: symbol)
                    .font(.system(size: 9, weight: .heavy))
                    .foregroundStyle(color)
            } else if let count {
                Circle()
                    .fill(color)
                    .frame(width: 5.5, height: 5.5)
                Text(count)
                    .font(Theme.rounded(10.5, .semibold).monospacedDigit())
                    .foregroundStyle(.white.opacity(0.96))
            }
        }
        .padding(.horizontal, count != nil ? 6 : 5.5)
        .frame(minWidth: 19, minHeight: 19)
        .background(Color(red: 0.08, green: 0.10, blue: 0.14).opacity(0.86), in: Capsule())
        .overlay(
            Capsule().strokeBorder(
                LinearGradient(colors: [.white.opacity(0.24), color.opacity(0.45)], startPoint: .top, endPoint: .bottom),
                lineWidth: 0.85
            )
        )
        .padding(2)
    }
}

@MainActor
final class DesktopPetHostingView: NSHostingView<DesktopPetView> {
    var onClick: () -> Void = {}
    var onDoubleClick: () -> Void = {}
    var onDragStart: () -> Void = {}
    var onDragDelta: (CGFloat) -> Void = { _ in }
    var onMove: () -> Void = {}
    var onDrop: () -> Void = {}
    var makeContextMenu: () -> NSMenu? = { nil }
    private var pressLocation = NSPoint.zero
    private var lastLocation = NSPoint.zero
    private var pressOrigin = NSPoint.zero
    private var pendingClick: DispatchWorkItem?
    private(set) var isDragging = false

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func hitTest(_ point: NSPoint) -> NSView? {
        super.hitTest(point) == nil ? nil : self
    }

    override func menu(for event: NSEvent) -> NSMenu? {
        makeContextMenu()
    }

    override func mouseDown(with event: NSEvent) {
        guard let window else { return }
        pendingClick?.cancel()
        pendingClick = nil
        pressLocation = NSEvent.mouseLocation
        lastLocation = pressLocation
        pressOrigin = window.frame.origin
    }

    override func mouseDragged(with event: NSEvent) {
        let location = NSEvent.mouseLocation
        let dx = location.x - pressLocation.x, dy = location.y - pressLocation.y
        if !isDragging {
            guard hypot(dx, dy) >= 4 else { return }
            isDragging = true
            onDragStart()
        }
        onDragDelta(location.x - lastLocation.x)
        lastLocation = location
        window?.setFrameOrigin(NSPoint(x: pressOrigin.x + dx, y: pressOrigin.y + dy))
        onMove()
    }

    override func mouseUp(with event: NSEvent) {
        if isDragging {
            isDragging = false
            onDrop()
        } else if event.clickCount >= 2 {
            onDoubleClick()
        } else {
            // 先等系统区分单双击，避免摸一摸时面板一闪而过。
            let click = DispatchWorkItem { [weak self] in
                guard let self, self.window?.isVisible == true else { return }
                self.pendingClick = nil
                self.onClick()
            }
            pendingClick = click
            DispatchQueue.main.asyncAfter(deadline: .now() + NSEvent.doubleClickInterval, execute: click)
        }
    }
}
