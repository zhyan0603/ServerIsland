import SwiftUI

/// 刘海里的小宠物：像素小章鱼 "Tako"。八只手同时忙很多任务，正好住在岛上。
/// 心情随服务器状态变化：空闲会眨眼、有任务时手舞足蹈、排队时打瞌睡、完成时开心蹦跶、出错时晕头转向。
enum PetMood: Hashable {
    case idle
    case working
    case wave, sparkle, bubble, sprout, flower, music, coffee, moon
    case training, longTraining
    case sprint
    case waiting
    case happy
    case sad
    case worried
}

/// Agent 模式下，Tako 侧身坐在笔记本前。
enum PetRole: Hashable {
    case server
    case agent
}

enum PetSprite {
    static let width = 16
    static let height = 14
    static let agentWidth = 20
    static let agentHeight = 16

    /// 头部（不含五官）
    static let head: [String] = [
        "......BBBB......",
        "....BBBBBBBB....",
        "...BHHBBBBBBB...",
        "..BHHBBBBBBBBB..",
        "..BHBBBBBBBBBB..",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        ".BBBBBBBBBBBBBB.",
        "..SBBBBBBBBBBS..",
    ]

    static let legsA: [String] = [
        ".SBB.BB..BB.BBS.",
        ".BB..BB..BB..BB.",
        "BB..BB....BB..BB",
        "B...B......B...B",
    ]

    static let legsB: [String] = [
        ".SBB.BB..BB.BBS.",
        "..BB.BB..BB.BB..",
        "..B..BB..BB..B..",
        ".BB...B..B...BB.",
    ]

    /// 收拢的腿（开心蹦起来时）
    static let legsTucked: [String] = [
        ".SBBBBB..BBBBBS.",
        "..BB.BB..BB.BB..",
        "...B.B....B.B...",
        "................",
    ]

    private static let agent = [
        "....................",
        "....BBBBB...........",
        "..BBHBBBBBB.........",
        ".BBHBBBBBBBB........",
        ".BHBBBBBBBBBB.......",
        "BBBBBBBBBBBBB.......",
        "BBBBBBBBBWEBB.......",
        "BBBBBBBBBEEBB..UUUUU",
        "BBBBBBBBBBCBB.UIDDUI",
        ".BBBBBBBBBBE..UIDDII",
        ".SBBBBBBBBB...UILDII",
        ".BBSBBSBB.BB.UIIDII.",
        "BB.BB..BB..BBBUUUUU.",
        "B..B....BB..BIUDUII.",
        "............UUUUUUU.",
        "....................",
    ]

    /// 每次只动触手和光标，电脑留在原位。
    private static func agentFrame(mood: PetMood, tick: Int) -> [[Character]] {
        var grid = agent.map { Array($0) }
        switch mood {
        case .working where tick % 2 != 0:
            grid[11][12] = "B"
            grid[12][13] = "U"
            grid[12][14] = "B"
            grid[10][15] = "U"
        case .idle where tick % 14 == 0, .waiting:
            grid[6][9] = "B"
            grid[6][10] = "B"
        case .happy:
            grid[6][9] = "B"
            grid[7][9] = "B"
            grid[7][11] = "E"
        case .worried:
            let top = tick % 2 == 0 ? 0 : 1
            for dy in [0, 1, 2, 4] { grid[top + dy][16] = "Y" }
        case .sad:
            grid[4][13] = "R"
            grid[5][14] = "R"
        default: break
        }
        return grid
    }

    /// 按角色返回字符网格。
    static func frame(mood: PetMood, tick: Int, role: PetRole = .server) -> [[Character]] {
        if role == .agent && mood != .music { return agentFrame(mood: mood, tick: tick) }
        var legs = legsA
        switch mood {
        case .working, .training, .sprint: legs = tick % 2 == 0 ? legsA : legsB
        case .happy: legs = tick % 2 == 0 ? legsTucked : legsA
        default: break
        }
        var g = (head + legs).map { Array($0) }
        func put(_ r: Int, _ c: Int, _ ch: Character) {
            guard r >= 0, r < height, c >= 0, c < width else { return }
            g[r][c] = ch
        }
        // 腮红
        put(8, 3, "C"); put(8, 12, "C")

        let blink = mood == .idle && tick % 14 == 0
        switch mood {
        case .sprint:
            // 冲刺头带和向外飘动的带尾。
            for c in 2...13 { put(3, c, "Y") }
            put(2, 13, "Y"); put(1, 14, "Y"); put(tick % 2, 15, "Y")
            for c in [4, 11] {
                put(5, c + (c < 8 ? -1 : 1), "E"); put(6, c, "E"); put(7, c, "E")
            }
            put(8, 7, "M"); put(8, 8, "M")
        case .happy:
            // ^ ^ 眯眼笑 + 张嘴
            for c in [4, 11] { put(6, c, "E"); put(7, c - 1, "E"); put(7, c + 1, "E") }
            put(8, 7, "M"); put(8, 8, "M"); put(9, 7, "C"); put(9, 8, "C")
        case .sad:
            // x x 晕了 + 撇嘴 + 一滴汗
            for c in [4, 11] {
                put(5, c - 1, "E"); put(5, c + 1, "E"); put(6, c, "E"); put(7, c - 1, "E"); put(7, c + 1, "E")
            }
            put(9, 7, "M"); put(9, 8, "M"); put(8, 6, "M"); put(8, 9, "M")
            put(2, 13, "R"); put(3, 13, "R"); put(3, 14, "R")
        case .waiting:
            // 半闭的困眼
            for c in [4, 10] { put(6, c, "S"); put(6, c + 1, "S"); put(7, c, "E"); put(7, c + 1, "E") }
        default:
            if blink {
                for c in [4, 10] { put(7, c, "E"); put(7, c + 1, "E") }
            } else {
                for c in [4, 10] { put(6, c, "W"); put(6, c + 1, "E"); put(7, c, "E"); put(7, c + 1, "E") }
            }
            if mood == .worried {
                put(2, 13, "R"); put(3, 13, "R"); put(3, 14, "R")
                put(8, 7, "M"); put(8, 8, "M")
            } else {
                put(8, 7, "M"); put(8, 8, "M")
            }
        }
        switch mood {
        case .training, .wave, .sparkle, .bubble, .sprout, .flower, .music, .coffee, .moon:
            return decorate(g, mood, tick)
        default: return g
        }
    }

    // 从原版脸部叠加像素，留出触手、头饰的空间，不改变布局尺寸。
    private static func decorate(_ base: [[Character]], _ mood: PetMood, _ tick: Int) -> [[Character]] {
        var grid = Array(repeating: Array(repeating: Character("."), count: 21), count: 16)
        for (r, row) in base.enumerated() { grid[r+2].replaceSubrange(2..<18, with: row) }
        func put(_ x: Int, _ y: Int, _ pixels: String) {
            for (offset, pixel) in pixels.enumerated() where pixel != " " { grid[y+2][x+2+offset] = pixel }
        }
        let t = tick % 2, k = tick % 8
        switch mood {
        case .wave:
            put(10, 6, "BB")
            put(7, 9, "CC")
            put(13, 10, "BBB")
            put(13, 11, "...")
            put(13, 12, "...")
            put(13, 13, "...")
            put(15, 9, "BB")
            put(16, 8, "BB")
            put(16+t, 7, "BB")
            put(15+t*2, 6, "BB")
        case .training:
            put(7, 8, "MMM")
            put(8, 9, "FC")
            put(8, 10, "CC")
        case .sparkle:
            put(4, 6, "EB")
            put(10, 6, "BE")
            put(3, 7, "EBE")
            put(10, 7, "EBE")
            put(7, 9, "CC")
            put(0, 2, "Y")
            put(15, 0, "Y")
            let x = k < 4 ? 0 : 15; let y = k < 4 ? 2 : 0
            put(x-1, y, "YWY"); put(x, y-1, "Y"); put(x, y+1, "Y")
        case .bubble:
            put(7, 8, "BB")
            put(9, 8, "MM")
            put(10, 9, "M")
            if k < 2 {
                put(11, 8, "RR"); put(11, 9, "RL")
            } else if k < 6 {
                let u = 10 + k / 2; let v = 7 - k / 2
                put(u, v, " LLL"); put(u, v+1, "LWUUR"); put(u, v+2, "LUUUR")
                put(u, v+3, "LUUUR"); put(u, v+4, " RRR")
            } else {
                put(12, 4, "L"); put(15, 3, "R"); put(18, 5, "W"); put(17, 9, "R")
            }
        case .sprout:
            put(7, 0, "SG")
            put(4+t, -1, "GGG  GGG")
            put(5+t, 0, "SGGGGGS")
            put(10+t, -2, "GGG")
            put(6, 8, "MBBM")
            put(7, 9, "MM")
        case .flower:
            put(11, 0, " CC")
            put(10, 1, "FCCCCF")
            put(10, 2, "CCYYCC")
            put(11, 3, "FCCF")
            put(12, 4, "CC")
            put(4, 6, "EB")
            put(10, 6, "BE")
            put(3, 7, "EBE")
            put(10, 7, "EBE")
            put(7, 9, "CC")
        case .music:
            put(5, -1, "PPPPPP")
            put(3, 0, "PP    PP")
            put(2, 1, "P          P")
            put(1, 2, "P            P")
            put(0, 3, "P              P")
            put(-1, 4, " AA")
            put(-1, 5, "APA")
            put(-1, 6, "APA")
            put(-1, 7, "APA")
            put(-1, 8, "APA")
            put(-1, 9, " AA")
            put(14, 4, " AA")
            put(14, 5, "APA")
            put(14, 6, "APA")
            put(14, 7, "APA")
            put(14, 8, "APA")
            put(14, 9, " AA")
            put(16, 0-t, " YY")
            put(16, 1-t, " Y")
            put(15, 2-t, "YY")
            put(15, 3-t, "YY")
            if k < 5 { put(4, 6, "BB"); put(10, 6, "BB"); }
        case .coffee:
            put(10, 9, "WWWWWW")
            put(10, 10, "WKKKKWWW")
            put(10, 11, "WWWWWW W")
            put(10, 12, "LWWWWLLL")
            put(11, 13, "LLLL")
            put(9, 11, "BB")
            put(16, 7, "H")
            put(16+t, 6, "H")
            put(17-t, 5, "H")
        case .moon:
            put(4, 6, "SS"); put(10, 6, "SS")
            put(12, -2, " YY")
            put(12, -1, "YY")
            put(12, 0, "YY")
            put(12, 1, "YYY  Y")
            put(13, 2, "YYYY")
            put(-1, 2+t, "Y")
            put(2, -1, "W")
            put(7, 8, "MM");
        default: break
        }
        return grid
    }

    static func color(_ ch: Character, mood: PetMood) -> Color? {
        let sad = mood == .sad
        switch ch {
        case "B": return sad ? Color(red: 1.00, green: 0.55, blue: 0.55) : Color(red: 0.36, green: 0.90, blue: 0.71)
        case "S": return sad ? Color(red: 0.80, green: 0.33, blue: 0.36) : Color(red: 0.18, green: 0.68, blue: 0.53)
        case "H": return sad ? Color(red: 1.00, green: 0.80, blue: 0.80) : Color(red: 0.74, green: 0.98, blue: 0.87)
        case "E", "M": return Color(red: 0.04, green: 0.06, blue: 0.12)
        case "G": return Color(red: 0.69, green: 0.96, blue: 0.41)
        case "F": return Color(red: 1, green: 0.40, blue: 0.52)
        case "A": return Color(red: 0.59, green: 0.67, blue: 1)
        case "P": return Color(red: 0.78, green: 0.72, blue: 1)
        case "K": return Color(red: 0.60, green: 0.34, blue: 0.22)
        case "Y": return Theme.amber
        case "W": return .white
        case "C": return Color(red: 1.00, green: 0.56, blue: 0.67)
        case "R": return Color(red: 0.49, green: 0.78, blue: 1.00)
        case "U": return Color(red: 0.60, green: 0.73, blue: 1.00)
        case "I": return Color(red: 0.32, green: 0.48, blue: 0.78)
        case "D": return Color(red: 0.16, green: 0.19, blue: 0.28)
        case "L": return Color(red: 0.51, green: 0.84, blue: 1.00)
        default: return nil
        }
    }
}

/// 像素宠物视图。`animated` 为 false 时渲染静态帧（预览、图标用）。
struct PetView: View {
    var mood: PetMood
    var role: PetRole = .server
    var size: CGFloat = 20
    var animated = true
    var waveUntil: Date = .distantPast
    var showGlow = true
    @Environment(\.timelinePaused) private var timelinePaused

    private func pose(_ date: Date, tick: Int) -> PetMood {
        if role == .agent {
            return mood == .working && tick % 64 < 12 ? .music : mood
        }
        if date < waveUntil && [.idle, .working, .training, .longTraining, .coffee, .waiting].contains(mood) { return .wave }
        switch mood {
        case .idle:
            let hour = Calendar.current.component(.hour, from: date)
            if hour >= 23 || hour < 6 { return tick % 64 < 48 ? .moon : .idle }
            return tick % 48 < 8 ? .bubble : .idle
        case .training, .longTraining:
            if mood == .longTraining && tick % 96 >= 84 { return .coffee }
            return tick % 32 < 10 ? .training : .working
        case .coffee: return tick % 64 < 10 ? .coffee : .working
        case .sparkle, .flower: return tick % 6 < 2 ? .happy : mood
        default: return mood
        }
    }

    var body: some View {
        if animated && !timelinePaused && mood != .sad {
            // 同一节拍的刘海和工作台一起更新，避免错开触发两轮窗口布局。
            let start = floor(Date.timeIntervalSinceReferenceDate / interval) * interval
            TimelineView(.periodic(from: Date(timeIntervalSinceReferenceDate: start), by: interval)) { ctx in
                let tick = Int((ctx.date.timeIntervalSinceReferenceDate / interval).rounded())
                sprite(tick: tick, mood: pose(ctx.date, tick: tick))
            }
        } else {
            sprite(tick: 3, mood: mood)
        }
    }

    /// 动画帧率很低（2–3 fps），几乎不占资源。
    private var interval: Double {
        switch mood {
        case .working, .sprint: return 0.32
        case .happy: return 0.26
        case .waiting: return 0.9
        default: return 0.45
        }
    }

    private func sprite(tick: Int, mood: PetMood) -> some View {
        // 保留原节拍计算姿态，只把视觉相同的帧归到同一个绘制编号。
        let frame: Int
        switch mood {
        case .idle: frame = tick % 14 == 0 ? 0 : 1
        case .worried where role == .server: frame = tick % 6 == 0 ? 0 : 1
        case .sad, .flower: frame = 0
        case .sparkle: frame = tick % 8 < 4 ? 0 : 4
        case .bubble: frame = tick % 8 / 2 * 2
        case .music: frame = tick % 8
        default: frame = tick % 2
        }
        return PetFrame(mood: mood, role: role, size: size, showGlow: showGlow, tick: frame).equatable()
    }
}

private struct PetFrame: View, Equatable {
    let mood: PetMood
    let role: PetRole
    let size: CGFloat
    let showGlow: Bool
    let tick: Int

    var body: some View {
        let width = role == .agent ? PetSprite.agentWidth : PetSprite.width
        let height = role == .agent ? PetSprite.agentHeight : PetSprite.height
        let px = size / CGFloat(height)
        let overlap: CGFloat = role == .agent ? 0.12 : 0.5
        let grid = PetSprite.frame(mood: mood, tick: tick, role: role)
        let decorated = grid.first?.count == 21
        let dx: CGFloat = decorated && role == .server ? 2 : 0
        let dy: CGFloat = decorated && role == .server ? 2 : 0
        let bob: CGFloat = {
            guard role == .server else { return 0 }
            switch mood {
            case .working, .sprint: return tick % 2 == 0 ? 0 : -px
            case .happy: return tick % 2 == 0 ? -px * 2 : 0
            case .worried: return tick % 6 == 0 ? -px : 0
            default: return 0
            }
        }()
        return Canvas { ctx, _ in
            for (r, row) in grid.enumerated() {
                for (c, ch) in row.enumerated() {
                    guard let color = PetSprite.color(ch, mood: mood) else { continue }
                    let rect = CGRect(x: (CGFloat(c) - dx) * px, y: (CGFloat(r) - dy) * px + bob + px * 2, width: px + overlap, height: px + overlap)
                    ctx.fill(Path(rect), with: .color(color))
                }
            }
        }
        .frame(width: px * CGFloat(width), height: size + px * 2)
        .overlay(alignment: .topTrailing) {
            if mood == .waiting {
                Text(tick % 2 == 0 ? "z" : "Z")
                    .font(.system(size: max(7, size * 0.36), weight: .heavy, design: .rounded))
                    .foregroundStyle(Theme.amber.opacity(0.9))
                    .offset(x: px * 3, y: tick % 2 == 0 ? 0 : -px)
            }
        }
        .shadow(color: showGlow ? (mood == .sad ? Theme.coral : Theme.mint).opacity(0.35) : .clear, radius: showGlow ? size * 0.25 : 0)
    }
}

extension MonitorEngine {
    /// 根据整体状态决定宠物心情。
    var petMood: PetMood {
        if let e = currentEvent {
            switch e.kind {
            case .warning: return .worried
            case .failed: return .sad
            case .started: return e.isAgent ? .working : .sprout
            case .finished:
                if e.isAgent { return .happy }
                return totalRunning == 0 && totalPending == 0 && !hasProblem ? .flower : .sparkle
            default: return .working
            }
        }
        if snapshots.values.contains(where: { if case .error = $0.health { return true }; return false }) { return .sad }
        if hasProblem { return .worried }
        var longRun = false
        var training = false
        var sprint = false
        for (host, snap) in orderedHosts where !host.paused {
            for job in snap.jobs where job.state == .running {
                if (job.elapsed ?? 0) >= 10800 { longRun = true }
                guard let app = job.app, !app.finished else { continue }
                if job.overrunSamples >= 3 { return .worried }
                if app.hasTarget, let f = app.fraction, f >= 0.95 && f < 1 { sprint = true }
                if app.isTraining { training = true }
            }
        }
        if sprint { return .sprint }
        if training { return longRun ? .longTraining : .training }
        if longRun { return .coffee }
        if totalRunning > 0 { return .working }
        if totalPending > 0 { return .waiting }
        return .idle
    }

    /// 根据当前 Agent 会话状态决定 Agent 模式下 Tako 的心情。
    var agentPetMood: PetMood {
        if demo { return .working }
        let list = allAgentSessions
        guard !list.isEmpty else { return .idle }
        if list.contains(where: { $0.state == .attention }) { return .worried }
        if list.contains(where: { $0.state == .working }) { return .working }
        if list.contains(where: { $0.state == .error }) { return .sad }
        if let first = list.first, first.state == .done, Date().timeIntervalSince(first.changedAt) < 60 {
            return .happy
        }
        return .idle
    }
}
