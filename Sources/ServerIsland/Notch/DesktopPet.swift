import AppKit
import SwiftUI

struct DesktopPetView: View {
    static let size: CGFloat = 64
    @ObservedObject var engine: MonitorEngine
    @ObservedObject var store: ConfigStore
    var agentOverride: Bool? = nil

    var body: some View {
        let isAgent = agentOverride ?? IslandLayout.prefersAgentMode(engine: engine, settings: store.settings)
        ZStack(alignment: .topTrailing) {
            if isAgent {
                let sessions = AgentIslandPage.sessions(for: engine)
                let waiting = sessions.filter { $0.state == .attention }.count
                let working = sessions.filter { $0.state == .working }.count
                let errors = sessions.filter { $0.state == .error }.count
                PetView(mood: engine.agentPetMood, role: .agent, size: 44)
                    .frame(width: Self.size, height: Self.size)
                if waiting > 0 {
                    badge(Theme.amber) { Text("\(waiting)") }
                } else if working > 0 {
                    badge(Theme.mint) { Text("\(working)") }
                } else if errors > 0 {
                    badge(Theme.coral) { Image(systemName: "exclamationmark") }
                }
            } else {
                PetView(mood: engine.petMood, size: 44)
                    .frame(width: Self.size, height: Self.size)
                if engine.hasProblem && engine.totalRunning == 0 {
                    let hasError = engine.snapshots.values.contains {
                        if case .error = $0.health { return true }
                        return false
                    }
                    badge(hasError ? Theme.coral : Theme.amber) {
                        Image(systemName: "exclamationmark")
                    }
                } else if engine.totalRunning > 0 {
                    badge(Theme.mint) { Text("\(engine.totalRunning)") }
                } else if engine.totalPending > 0 {
                    badge(Theme.amber) { Text("\(engine.totalPending)") }
                }
            }
        }
    }

    private func badge(_ color: Color, @ViewBuilder label: () -> some View) -> some View {
        label()
            .font(Theme.rounded(10, .bold).monospacedDigit())
            .foregroundStyle(.black)
            .padding(.horizontal, 4)
            .frame(minWidth: 18, minHeight: 18)
            .background(color, in: Capsule())
            .overlay(Capsule().strokeBorder(.black, lineWidth: 2))
            .padding(2)
    }
}

@MainActor
final class DesktopPetHostingView: NSHostingView<DesktopPetView> {
    var onClick: () -> Void = {}
    var onMove: () -> Void = {}
    var onDrop: () -> Void = {}
    private var pressLocation = NSPoint.zero
    private var pressOrigin = NSPoint.zero
    private(set) var isDragging = false

    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }

    override func hitTest(_ point: NSPoint) -> NSView? {
        super.hitTest(point) == nil ? nil : self
    }

    override func mouseDown(with event: NSEvent) {
        guard let window else { return }
        pressLocation = NSEvent.mouseLocation
        pressOrigin = window.frame.origin
    }

    override func mouseDragged(with event: NSEvent) {
        let location = NSEvent.mouseLocation
        let dx = location.x - pressLocation.x, dy = location.y - pressLocation.y
        guard isDragging || hypot(dx, dy) >= 4 else { return }
        isDragging = true
        window?.setFrameOrigin(NSPoint(x: pressOrigin.x + dx, y: pressOrigin.y + dy))
        onMove()
    }

    override func mouseUp(with event: NSEvent) {
        if isDragging {
            isDragging = false
            onDrop()
        } else {
            onClick()
        }
    }
}
