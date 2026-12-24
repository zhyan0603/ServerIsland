import AppKit
import SwiftUI

private struct InWorkbenchKey: EnvironmentKey {
    static let defaultValue = false
}

extension EnvironmentValues {
    /// 工作台窗口为 true；刘海与桌宠保持默认 false。
    var inWorkbench: Bool {
        get { self[InWorkbenchKey.self] }
        set { self[InWorkbenchKey.self] = newValue }
    }
}

extension WorkbenchTheme {
    var nsAppearance: NSAppearance? {
        switch self {
        case .system: return nil
        case .light: return NSAppearance(named: .aqua)
        case .dark: return NSAppearance(named: .darkAqua)
        }
    }
}

enum Theme {
    private static func adaptive(dark: NSColor, light: NSColor) -> Color {
        Color(nsColor: NSColor(name: nil) { appearance in
            appearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua ? dark : light
        })
    }

    private static func rgba(_ r: CGFloat, _ g: CGFloat, _ b: CGFloat, _ a: CGFloat = 1) -> NSColor {
        NSColor(srgbRed: r, green: g, blue: b, alpha: a)
    }

    static let mint = adaptive(dark: rgba(0.35, 0.91, 0.70), light: rgba(0.05, 0.60, 0.41))
    static let cyan = adaptive(dark: rgba(0.36, 0.76, 1.00), light: rgba(0.01, 0.50, 0.78))
    static let amber = adaptive(dark: rgba(1.00, 0.75, 0.30), light: rgba(0.78, 0.45, 0.00))
    static let coral = adaptive(dark: rgba(1.00, 0.43, 0.43), light: rgba(0.84, 0.21, 0.24))
    static let blue = adaptive(dark: rgba(0.45, 0.62, 1.00), light: rgba(0.20, 0.42, 0.87))
    static let violet = adaptive(dark: rgba(0.66, 0.55, 1.00), light: rgba(0.45, 0.30, 0.84))

    static let text = adaptive(dark: NSColor(white: 1, alpha: 0.94), light: NSColor(white: 0.08, alpha: 0.94))
    static let secondary = adaptive(dark: NSColor(white: 1, alpha: 0.58), light: NSColor(white: 0.12, alpha: 0.68))
    static let tertiary = adaptive(dark: NSColor(white: 1, alpha: 0.36), light: NSColor(white: 0.12, alpha: 0.48))
    static let hairline = adaptive(dark: NSColor(white: 1, alpha: 0.08), light: NSColor(white: 0, alpha: 0.08))
    static let card = adaptive(dark: NSColor(white: 1, alpha: 0.055), light: NSColor(white: 1, alpha: 1.0))
    static let cardBorder = adaptive(dark: NSColor(white: 1, alpha: 0.09), light: NSColor(white: 0, alpha: 0.085))
    static let cardShadow = adaptive(dark: NSColor(white: 0, alpha: 0.0), light: NSColor(white: 0, alpha: 0.055))
    static let canvas = adaptive(dark: NSColor(white: 0.068, alpha: 1), light: rgba(0.961, 0.965, 0.973))
    static let sidebar = adaptive(dark: NSColor(white: 0.096, alpha: 1), light: rgba(0.929, 0.935, 0.947))
    static let surface = adaptive(dark: NSColor(white: 1, alpha: 0.055), light: NSColor(white: 0, alpha: 0.045))
    static let surfaceHover = adaptive(dark: NSColor(white: 1, alpha: 0.09), light: NSColor(white: 0, alpha: 0.065))
    static let surfaceStrong = adaptive(dark: NSColor(white: 1, alpha: 0.13), light: NSColor(white: 0, alpha: 0.095))
    static let track = adaptive(dark: NSColor(white: 1, alpha: 0.10), light: NSColor(white: 0, alpha: 0.085))
    static let tooltipBg = adaptive(dark: NSColor(white: 0.05, alpha: 0.94), light: NSColor(white: 1, alpha: 0.96))

    static let progress = LinearGradient(colors: [mint, cyan], startPoint: .leading, endPoint: .trailing)
    static let timeProgress = LinearGradient(
        colors: [
            adaptive(dark: NSColor(white: 1, alpha: 0.55), light: NSColor(white: 0, alpha: 0.28)),
            adaptive(dark: NSColor(white: 1, alpha: 0.85), light: NSColor(white: 0, alpha: 0.48))
        ],
        startPoint: .leading, endPoint: .trailing
    )

    static func color(for state: JobState) -> Color {
        switch state {
        case .running, .completing: return mint
        case .pending: return amber
        case .completed: return blue
        case .failed, .timeout: return coral
        case .cancelled, .other: return tertiary
        }
    }

    static func color(for health: HostHealth) -> Color {
        switch health {
        case .ok: return mint
        case .needsLogin: return amber
        case .error: return coral
        case .unknown: return tertiary
        }
    }

    /// 资源占用越高颜色越"热"。
    static func load(_ fraction: Double) -> Color {
        switch fraction {
        case ..<0.6: return mint
        case ..<0.85: return amber
        default: return coral
        }
    }

    static func rounded(_ size: CGFloat, _ weight: Font.Weight = .regular) -> Font {
        .system(size: size, weight: weight, design: .rounded)
    }

    static func mono(_ size: CGFloat, _ weight: Font.Weight = .regular) -> Font {
        .system(size: size, weight: weight, design: .monospaced)
    }
}
