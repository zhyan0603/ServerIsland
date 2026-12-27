import AppKit
import Combine

/// 按当地钟表时间切换。设置页、Dock 和独立的 SSH 登录对话框共用同一个来源。
@MainActor
final class AppLogo: ObservableObject {
    static let shared = AppLogo()
    @Published private(set) var image: NSImage = NSApp?.applicationIconImage ?? NSImage()
    private var currentName: String?
    private var timer: Timer?
    private var observers = Set<AnyCancellable>()

    private init() {
        refresh()
        let center = NotificationCenter.default
        center.publisher(for: .NSSystemTimeZoneDidChange)
            .merge(with: center.publisher(for: .NSSystemClockDidChange),
                   NSWorkspace.shared.notificationCenter.publisher(for: NSWorkspace.didWakeNotification))
            .receive(on: DispatchQueue.main)
            .sink { [weak self] _ in self?.refresh() }
            .store(in: &observers)
    }

    private func refresh() {
        let now = Date()
        let calendar = Calendar.autoupdatingCurrent
        let hour = calendar.component(.hour, from: now)
        let day = (8..<20).contains(hour)
        let name = day ? "logo-1024" : "logo-night-1024"
        if name != currentName, let icon = load(name) {
            currentName = name
            image = icon
            NSApp?.applicationIconImage = icon
        }

        // 即使时区变化前后使用相同图标，也要重新计算下一次切换时间。
        timer?.invalidate()
        let match = DateComponents(hour: day ? 20 : 8, minute: 0, second: 0)
        guard let next = calendar.nextDate(after: now, matching: match, matchingPolicy: .nextTime) else { return }
        let alarm = Timer(fire: next, interval: 0, repeats: false) { [weak self] _ in
            MainActor.assumeIsolated { self?.refresh() }
        }
        RunLoop.main.add(alarm, forMode: .common)
        timer = alarm
    }

    private func load(_ name: String) -> NSImage? {
        if let url = Bundle.main.url(forResource: name, withExtension: "png") {
            return NSImage(contentsOf: url)
        }
        // 从仓库直接启动 SwiftPM 可执行文件时没有 .app 资源目录。
        guard Bundle.main.bundleURL.pathExtension != "app" else { return nil }
        return NSImage(contentsOfFile: "Branding/\(name).png")
    }
}
