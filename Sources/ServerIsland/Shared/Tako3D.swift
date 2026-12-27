import AppKit
import CoreGraphics
import SwiftUI

/// 桌宠贴边躲藏的方向：仅支持贴左边缘或右边缘探出半个小脑袋。
enum PetPeekEdge: Int, Hashable {
    case none = 0, left = 1, right = 2
}

/// 薄荷软糖桌宠的内置场景变体（与键盘 / 咖啡 / 打瞌睡 / 开心星星 / 流汗等原动作自然轮换）。
enum Tako3DScene: Int, Hashable {
    case standard = 0    // 原有软糖互动
    case serverRack = 1  // 启动机柜（冲刺头带 + 机柜绿灯依次亮起 + 顶部三绿点胶囊）
    case hourglass = 2   // 琥珀黄沙漏（托腮盯流沙 + 物理翻转 + 顶部三琥珀点胶囊）
    case printer = 3     // 打印结果（眯眼开心笑 + 打印机吐出绿勾结果单）
    case rackCrash = 4   // 机柜爆闪（粉红 × × 晕倒脸 + 机柜红叉 + 闪电冒烟）
}

/// 桌宠头顶的极简提示气泡（完成 / 失败 / 待确认 / 摸一摸互动）。
struct PetBubble: Equatable {
    let icon: String
    let text: String
    let tint: Color
    let expiresAt: Date

    static func == (lhs: PetBubble, rhs: PetBubble) -> Bool {
        lhs.icon == rhs.icon && lhs.text == rhs.text && lhs.expiresAt == rhs.expiresAt
    }
}

/// 薄荷软糖。坐标系以脸为中心，宽高各 200，y 向下；与 Avalonia 版共用同一套轮廓。
struct Tako3DView: View {
    var mood: PetMood
    var role: PetRole = .server
    var scene: Tako3DScene = .standard
    var size: CGFloat = 78
    var tick = 3
    var yaw = -0.16
    var pitch = 0.13
    var roll = 0.0
    var squash = 0.0
    var dragging = false
    var peekEdge: PetPeekEdge = .none
    var peekProgress = 0.0
    var phase: Double? = nil

    var body: some View {
        Canvas { context, bounds in
            context.withCGContext { cg in
                cg.translateBy(x: bounds.width / 2, y: bounds.height / 2)
                cg.scaleBy(x: bounds.width / 200, y: bounds.height / 200)
                GummyPainter(c: cg, pose: self).draw()
            }
        }
        .frame(width: size, height: size)
        .clipped()
    }

    static func selfTestCheck() -> Bool {
        func render(_ pose: Tako3DView) -> [UInt8]? {
            guard let cg = CGContext(data: nil, width: 200, height: 200, bitsPerComponent: 8, bytesPerRow: 800,
                                     space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue),
                  let bytes = cg.data?.assumingMemoryBound(to: UInt8.self) else { return nil }
            cg.translateBy(x: 100, y: 100)
            cg.scaleBy(x: 1, y: -1)
            GummyPainter(c: cg, pose: pose).draw()
            return Array(UnsafeBufferPointer(start: bytes, count: 200 * 200 * 4))
        }
        guard let idle = render(.init(mood: .idle)) else { return false }
        let i = (80 * 200 + 100) * 4
        guard idle[3] == 0 && idle[i+3] == 255 && idle[i+1] > idle[i] && idle[i+1] > idle[i+2] else { return false }
        // 核对 4 组内置道具场景均在右侧道具区域有有效绘制，且画布左上角保持透明。
        for sc in [Tako3DScene.serverRack, .hourglass, .printer, .rackCrash] {
            guard let buf = render(.init(mood: sc == .rackCrash ? .sad : .working, scene: sc)),
                  buf[3] == 0 else { return false }
            var propOpaque = 0
            for y in 120..<180 {
                for x in 140..<185 where buf[(y * 200 + x) * 4 + 3] > 200 { propOpaque += 1 }
            }
            if propOpaque < 100 { return false }
        }
        return true
    }
}

private struct GummyPainter {
    let c: CGContext
    let pose: Tako3DView
    private static let space = CGColorSpace(name: CGColorSpace.sRGB)!
    private let ink = 0x19233b
    private var mood: PetMood { pose.mood }
    private var time: Double { pose.phase ?? Double(pose.tick) * 0.4 }
    private var activeScene: Tako3DScene {
        guard pose.scene != .standard, pose.role == .server, !pose.dragging, pose.peekProgress < 0.05 else {
            return .standard
        }
        return pose.scene
    }
    private var isPink: Bool { activeScene == .rackCrash || (activeScene == .standard && mood == .sad) }
    private var sleep: Bool { activeScene == .standard && (mood == .waiting || mood == .moon) }
    private var happy: Bool { activeScene == .printer || (activeScene == .standard && (mood == .happy || mood == .sparkle || mood == .flower)) }
    private var working: Bool { activeScene == .standard && (mood == .working || mood == .training || mood == .longTraining) }
    private var agent: Bool { pose.role == .agent && mood != .music }
    private var wave: Bool { activeScene == .standard && mood == .wave && !agent && !pose.dragging && pose.peekProgress < 0.3 }

    private func layer(_ draw: () -> Void) {
        c.saveGState()
        draw()
        c.restoreGState()
    }

    private func color(_ rgb: Int, _ alpha: Double = 1) -> CGColor {
        let components = [Double(rgb >> 16), Double(rgb >> 8 & 255), Double(rgb & 255)].map { CGFloat($0 / 255) }
        return CGColor(colorSpace: Self.space, components: components + [CGFloat(alpha)])!
    }

    private func oval(_ x: Double, _ y: Double, _ rx: Double, _ ry: Double) -> CGPath {
        CGPath(ellipseIn: CGRect(x: x-rx, y: y-ry, width: 2*rx, height: 2*ry), transform: nil)
    }

    private func box(_ x: Double, _ y: Double, _ w: Double, _ h: Double, _ r: Double) -> CGPath {
        CGPath(roundedRect: CGRect(x: x, y: y, width: w, height: h), cornerWidth: r, cornerHeight: r, transform: nil)
    }

    private func fill(_ p: CGPath, _ rgb: Int, _ alpha: Double = 1) {
        c.setFillColor(color(rgb, alpha))
        c.addPath(p)
        c.fillPath()
    }

    private func stroke(_ p: CGPath, _ rgb: Int, _ width: Double, _ alpha: Double = 1) {
        c.setStrokeColor(color(rgb, alpha))
        c.setLineWidth(width)
        c.addPath(p)
        c.strokePath()
    }

    private func line(_ x: Double, _ y: Double, _ u: Double, _ v: Double, _ rgb: Int, _ width: Double, _ alpha: Double = 1) {
        let p = CGMutablePath()
        p.move(to: .init(x: x, y: y))
        p.addLine(to: .init(x: u, y: v))
        stroke(p, rgb, width, alpha)
    }

    private func arc(_ x: Double, _ y: Double, _ cx: Double, _ cy: Double, _ u: Double, _ v: Double) -> CGPath {
        let p = CGMutablePath()
        p.move(to: .init(x: x, y: y))
        p.addQuadCurve(to: .init(x: u, y: v), control: .init(x: cx, y: cy))
        return p
    }

    private func shade(_ p: CGPath, _ colors: [Int], _ stops: [CGFloat]? = nil, light: CGPoint? = nil, radius: Double = 31, horizontal: Bool = false) {
        layer {
            c.addPath(p)
            c.clip()
            let gradient = CGGradient(colorsSpace: Self.space, colors: colors.map { color($0) } as CFArray, locations: stops)!
            if let light {
                c.drawRadialGradient(gradient, startCenter: light, startRadius: 0, endCenter: light,
                                     endRadius: radius, options: .drawsAfterEndLocation)
            } else {
                let b = p.boundingBoxOfPath
                if horizontal {
                    c.drawLinearGradient(gradient, start: .init(x: b.minX, y: 0), end: .init(x: b.maxX, y: 0), options: [])
                } else {
                    c.drawLinearGradient(gradient, start: .init(x: 0, y: b.minY), end: .init(x: 0, y: b.maxY), options: [])
                }
            }
        }
    }

    private func glow(_ x: Double, _ y: Double, _ rx: Double, _ ry: Double, _ rgb: Int, _ alpha: Double) {
        layer {
            c.translateBy(x: x, y: y)
            c.scaleBy(x: rx, y: ry)
            let colors = [color(rgb, alpha), color(rgb, 0)]
            let g = CGGradient(colorsSpace: Self.space, colors: colors as CFArray, locations: nil)!
            c.drawRadialGradient(g, startCenter: .zero, startRadius: 0, endCenter: .zero, endRadius: 1, options: [])
        }
    }

    func draw() {
        c.setLineCap(.round)
        c.setLineJoin(.round)
        if activeScene != .standard {
            drawScene(activeScene)
            return
        }
        let peek = pose.peekProgress
        let side = pose.peekEdge == .right ? 1.0 : -1.0
        let t = time * .pi
        let bob = pose.dragging ? 0 : cos(t) * (mood == .working ? 3.5 : 2.4)
        let hop = happy && !pose.dragging ? max(0, sin(time * 4)) : 0
        let small = pose.size <= 64
        let scale = (agent ? 0.86 : wave ? 0.91 : 0.95) * (small ? 0.91 : 1)
        let press = pose.squash + (sleep ? 0.077 : 0.013 * sin(t)) - hop * 0.04
        let tilt = pose.roll + (sleep ? 0.09 : wave ? -0.10 : 0.013 * sin(t))
        let turn = pose.yaw * (1 - peek)
        let front = cos(turn)
        // 徽章高度固定，较小的窗口要在头顶多留一点空间。
        let baseline = small ? 26.0 : pose.size < 90 ? 19.0 : 13.0
        let y = baseline + bob - hop * 12 + press * 45
        if !pose.dragging && peek < 0.1 { glow(0, 91, 75, 8, 0x215378, 0.14 - 0.06*hop) }
        layer {
            c.translateBy(x: side*81*peek - (agent ? 11 : wave ? 6 : 0)*(1-peek), y: y*(1-peek) + 6*peek)
            c.rotate(by: tilt*(1-peek) - side*1.29*peek)
            c.scaleBy(x: scale*(1 + 0.52*press)*(0.90 + 0.10*abs(front)), y: scale*(1-press))
            for s in [-1.0, 1.0] {
                layer {
                    c.scaleBy(x: s, y: 1)
                    let rear = isPink ? [0xdb5270, 0xff8896, 0xffadba] : [0x159f90, 0x36c7ac, 0x62e4c3]
                    shade(oval(39, 46, 17, 12), rear)
                    shade(oval(13, 43, 11, 9), rear)
                    arm(s)
                }
            }
            head()
            for s in [-1.0, 1.0] {
                layer { c.scaleBy(x: s, y: 1); foot(s, hop) }
            }
            if front > 0 {
                layer {
                    // 庆祝转圈时，五官随弧面转到背面。平时只轻轻移视线。
                    let look = agent ? 8.0 : 9*sin(turn) + 45*pow(sin(turn), 5)
                    c.translateBy(x: look*(1-peek) - 9*peek, y: agent ? 4 : 5*(pose.pitch-0.13) - 8*peek)
                    c.scaleBy(x: min(1, front*1.28), y: 1)
                    face()
                }
                if peek < 0.3 && !pose.dragging {
                    accessories()
                    if working && !agent { keyboard() }
                }
            }
        }
        if peek > 0.6 {
            for y in [-48.0, 56.0] {
                shade(oval(side*(115-24*peek), y, 17, 12), [0xc3ffdb, 0x63e8b6, 0x2cbf9f])
            }
        } else if agent && !pose.dragging { laptop() }
    }

    private func arm(_ s: Double) {
        let raised = s > 0 && wave
        let swing = 4*sin(time*10)
        let up = (mood == .working ? 5.0 : 2.0)*sin(time * .pi + s)
        let p = CGMutablePath()
        p.move(to: .init(x: 36, y: 21))
        p.addQuadCurve(to: .init(x: 61, y: 22), control: .init(x: 48, y: 12))
        if raised {
            p.addCurve(to: .init(x: 79+swing, y: 5), control1: .init(x: 75, y: 32), control2: .init(x: 81, y: 21))
            p.addCurve(to: .init(x: 99+swing, y: 2), control1: .init(x: 73+swing, y: -13), control2: .init(x: 94+swing, y: -17))
            p.addCurve(to: .init(x: 35, y: 43), control1: .init(x: 108, y: 47), control2: .init(x: 65, y: 64))
        } else {
            p.addCurve(to: .init(x: 76, y: 39-up), control1: .init(x: 63, y: 34), control2: .init(x: 68, y: 38-up))
            p.addCurve(to: .init(x: 65, y: 64-up), control1: .init(x: 92, y: 42-up), control2: .init(x: 85, y: 64-up))
            p.addCurve(to: .init(x: 32, y: 40), control1: .init(x: 47, y: 64-up), control2: .init(x: 36, y: 55))
        }
        let lx = raised ? 86+swing : 72, ly = raised ? 0.5 : 40-up
        let colors = isPink ? [0xffd8d9, 0xffa8b3, 0xff8896, 0xe55b7a, 0xff98a4]
                            : [0xaeffcf, 0x76f1bc, 0x41dfb4, 0x1bbc9f, 0x49dcb8]
        shade(p, colors, [0, 0.33, 0.62, 0.86, 1], light: .init(x: lx, y: ly), radius: raised ? 49 : 31)
        layer {
            c.addPath(p)
            c.clip()
            glow(42, 32, 35, 24, isPink ? 0xbe4965 : 0x008976, 0.72)
            fill(oval(lx+3, ly+3, 4, 1.9), 0xfaffef, 0.55)
        }
    }

    private func head() {
        let p = CGMutablePath()
        p.move(to: .init(x: 0, y: -69))
        p.addCurve(to: .init(x: -71, y: 3), control1: .init(x: -44, y: -69), control2: .init(x: -71, y: -39))
        p.addCurve(to: .init(x: 0, y: 45), control1: .init(x: -71, y: 35), control2: .init(x: -48, y: 45))
        p.addCurve(to: .init(x: 71, y: 3), control1: .init(x: 48, y: 45), control2: .init(x: 71, y: 35))
        p.addCurve(to: .init(x: 0, y: -69), control1: .init(x: 71, y: -39), control2: .init(x: 44, y: -69))
        let colors = isPink ? [0xffdbd7, 0xffb5ba, 0xff929d, 0xfb8197, 0xe35f80]
                            : [0xbeffdf, 0x83f7c6, 0x5de8b6, 0x42d8ac, 0x26b89f]
        shade(p, colors, [0, 0.13, 0.60, 0.86, 1])
        layer {
            c.addPath(p)
            c.clip()
            glow(-37, -43, 63, 42, 0xfffee0, 0.42)
            if !isPink {
                glow(6, -7, 60, 49, 0x92ffd2, 0.48)
                glow(60, 0, 19, 52, 0x139d95, 0.25)
                glow(68, 0, 7, 31, 0xadffe9, 0.54)
            }
            glow(-68, -3, 6, 31, 0xeaffef, 0.62)
            stroke(arc(-50, -32, -44, -44, -31, -49), 0xe5ffec, 7)
            fill(oval(-19, -55, 4.5, 3.1), 0xfaffed, 0.85)
        }
    }

    private func foot(_ s: Double, _ hop: Double) {
        let f = 1.5*sin(.pi*time - s*0.7) + (pose.dragging ? 8 : hop*4)
        let p = CGMutablePath()
        p.move(to: .init(x: 4, y: 34))
        p.addCurve(to: .init(x: 8, y: 61+f), control1: .init(x: 5, y: 46), control2: .init(x: 1.5, y: 51+f))
        p.addCurve(to: .init(x: 40, y: 60+f), control1: .init(x: 14, y: 72+f), control2: .init(x: 35, y: 71+f))
        p.addCurve(to: .init(x: 38, y: 34), control1: .init(x: 44, y: 52+f), control2: .init(x: 35, y: 43))
        let colors = isPink ? [0xf78094, 0xff9ca1, 0xff96a3, 0xe96586] : [0x42d8ac, 0x58e4b2, 0x61e9b5, 0x27c3a4]
        shade(p, colors, [0, 0.31, 0.55, 1])
        glow(17, 50+f, 14, 14, 0xfffee4, 0.32)
        fill(oval(13, 53+f, 2, 3.6), 0xf7ffeb, 0.58)
    }

    private func face() {
        let blink = (mood == .idle || mood == .working) && pose.tick % 14 == 13
        let showGlasses = working && pose.role == .server
        if showGlasses { stroke(arc(-13, 1, 0, -6, 13, 1), ink, 4.5) }
        for s in [-1.0, 1.0] {
            let x = 30.4*s, cheek = 44.6*s
            glow(cheek, 15, 17, 11, 0xff8ea9, 0.69)
            shade(oval(cheek, 15, 10.1, 5.5), [0xffafbc, 0xff8daa])
            for i in [-2.2, 2.2] { line(cheek+i+1, 13, cheek+i-1, 16.5, 0xffd5da, 1.4) }
            if showGlasses {
                let lens = oval(x, 0, 17.5, 17.5)
                fill(lens, 0xf2ffff, 0.22)
                stroke(lens, ink, 4.5)
                stroke(arc(x-12, -5, x-10, -10, x-6, -11), 0xffffff, 2.6)
            }
            if happy || (s > 0 && wave) {
                stroke(arc(x-8, 4, x, -10, x+8, 4), ink, 5)
            } else if sleep || blink || (mood == .music && pose.tick % 8 < 5) {
                stroke(arc(x-8, 2, x, sleep ? 10 : 4, x+8, 2), ink, 4.4)
            } else if mood == .sad {
                line(x-6, -5, x+6, 7, ink, 4.4)
                line(x+6, -5, x-6, 7, ink, 4.4)
            } else {
                shade(box(x-8.6, -9, 17.2, 20, 8.6), [0x15223a, 0x19243c, 0x27334c])
                fill(oval(x-2.75, -3.25, 3.25, 3.25), 0xffffff)
                if mood == .sprint { line(x-7*s, -11, x+7*s, -18, ink, 4) }
            }
        }
        if happy || wave || mood == .training {
            let mouth = box(-8, 10, 16, 13, 6)
            fill(mouth, ink)
            layer {
                c.addPath(mouth)
                c.clip()
                fill(oval(0, 23, 7.2, 6.7), 0xff8da9)
            }
        } else if mood == .sad || mood == .worried {
            stroke(arc(-6, 17, 0, 10, 6, 17), ink, 4)
        } else if sleep || mood == .bubble || pose.dragging {
            fill(oval(0, 14, 3.5, 3.2), ink)
        } else {
            stroke(arc(-5.6, 12.3, 0, 19.7, 5.6, 12.3), ink, 3.9)
        }
    }

    private func star(_ x: Double, _ y: Double, _ r: Double) {
        let p = CGMutablePath()
        p.move(to: .init(x: x, y: y-r))
        for (dx, dy) in [(r, 0.0), (0.0, r), (-r, 0.0), (0.0, -r)] {
            p.addQuadCurve(to: .init(x: x+dx, y: y+dy), control: .init(x: x+dx*0.16, y: y+dy*0.16))
        }
        fill(p, 0xffbc41)
    }

    private func accessories() {
        let beat = sin(time * 6)
        switch mood {
        case .wave, .happy, .sparkle:
            star(-75, -37, 9+beat*2)
            star(-85, -20, 4)
            star(65, -46, 8-beat*2)
        case .sad, .worried:
            shade(oval(57, -27+beat*3, 6, 9), [0xd9fcff, 0x63b9ff])
        case .waiting:
            for (x, y, r) in [(-54.0, -51.0, 6.0), (-75, -68, 8)] {
                line(x-r, y-r, x+r, y-r, 0x8595d4, 4)
                line(x+r, y-r, x-r, y+r, 0x8595d4, 4)
                line(x-r, y+r, x+r, y+r, 0x8595d4, 4)
            }
        case .sprint:
            line(57, -31, 86, -45+beat*4, 0xffb43d, 8)
            stroke(arc(-64, -34, 0, -21, 64, -34), 0xffc348, 11)
        case .flower:
            for i in 0..<5 {
                let a = Double(i)*2 * .pi/5 + beat*0.09
                fill(oval(-40 + 11*cos(a), -52 + 11*sin(a), 8, 8), 0xff98b8)
            }
            fill(oval(-40, -52, 7, 7), 0xffda61)
        case .sprout:
            line(0, -67, 2*beat, -83, 0x32b872, 5)
            for s in [-1.0, 1.0] {
                layer {
                    c.translateBy(x: 2*beat, y: -79)
                    c.rotate(by: -0.45*s)
                    shade(oval(11*s, 0, 13, 7), [0xbdfa74, 0x46c76c])
                }
            }
        case .moon:
            let p = CGMutablePath()
            p.move(to: .init(x: -57, y: -71))
            p.addCurve(to: .init(x: -42, y: -50), control1: .init(x: -83, y: -64), control2: .init(x: -61, y: -30))
            p.addQuadCurve(to: .init(x: -57, y: -71), control: .init(x: -61, y: -50))
            fill(p, 0xffd567)
            star(-78, -38, 7+beat)
        case .music:
            let p = CGMutablePath()
            p.move(to: .init(x: -73, y: -1))
            p.addCurve(to: .init(x: 73, y: -1), control1: .init(x: -74, y: -104), control2: .init(x: 74, y: -104))
            stroke(p, 0xb7acf8, 10)
            for s in [-1.0, 1.0] { shade(box(71*s-11, -20, 22, 42, 10), [0xd1c6ff, 0x8c85ee]) }
            fill(oval(-79, -45+beat*4, 8, 6), 0xffc045)
            line(-73, -45+beat*4, -73, -66+beat*4, 0xffc045, 4)
            line(-73, -66+beat*4, -64, -62+beat*4, 0xffc045, 4)
        case .coffee:
            stroke(oval(77, 43, 11, 10), 0xe2edff, 6)
            shade(box(37, 27, 40, 34, 12), [0xffffff, 0xc6dcfb])
            fill(oval(57, 31, 17, 5), 0x9e6249)
            stroke(arc(62, 19, 54+beat*4, 14, 63, 6), 0xeeffff, 3)
        case .bubble:
            let k = Double(pose.tick % 8)
            let p = oval(10 + k*5, 14 - k*4, 5+k*2, 5+k*2)
            fill(p, 0xbbf0ff, 0.55)
            stroke(p, 0xe0faff, 2)
            fill(oval(9+k*4, 12-k*5, 2.6, 2.6), 0xffffff)
        default: break
        }
    }

    private func keyboard() {
        shade(box(-55, 43, 110, 30, 9), [0x6477a8, 0x213050])
        fill(box(-51, 46, 102, 22, 6), 0x263655)
        for i in -3...3 {
            let x = Double(i) * 13
            fill(box(x-5, 49, 10, 6, 2), 0xd2e4ff)
            if abs(i) > 1 { fill(box(x-5, 58, 10, 6, 2), i == 3 ? 0x59efc4 : 0xa1bce5) }
        }
        fill(box(-18, 58, 36, 6, 2), 0xf1f6ff)
        for s in [-1.0, 1.0] {
            let tap = s * 5 * cos(time * 2.5 * .pi)
            shade(oval(33*s, 41+tap, 14, 9), [0xaaffd9, 0x58e4b2, 0x19ac94])
            fill(oval(33*s-4, 38+tap, 4, 2), 0xf1ffed, 0.9)
        }
    }

    private func laptop() {
        layer {
            c.translateBy(x: 34, y: 81)
            c.scaleBy(x: 0.94, y: 0.94)
            for s in [-1.0, 1.0] {
                let tap = mood == .working ? s * 3 * sin(time*12) : 0
                shade(box(s*31-32, -22+tap, 30, 17, 8), [0x93ffd3, 0x50e3b8, 0x1abc9f])
            }
            shade(box(-55, -3.4, 110, 6.7, 3), [0xe6f3ff, 0xa5b4db, 0x7185ab])
            c.concatenate(CGAffineTransform(a: 1, b: 0, c: -0.16, d: 1, tx: -28, ty: 0))
            fill(box(0, -52, 76, 51, 6), 0xf0f6ff)
            shade(box(1, -50, 75, 50, 6), [0xd1e3ff, 0x8ea6d0])
            fill(box(27, -36, 23, 19, 4), 0x324563)
            line(32, -30, 35, -26.5, 0x8bffce, 2.2)
            line(35, -26.5, 32, -23, 0x8bffce, 2.2)
            if pose.tick % 2 == 1 { fill(box(38, -24, 6, 2, 1), 0xccffe9) }
        }
    }

    // MARK: - 内置 4 组任务道具场景（机柜运行 / 琥珀沙漏 / 绿勾打印 / 机柜爆闪）

    private func drawScene(_ sc: Tako3DScene) {
        let small = pose.size <= 64
        let t = time * .pi
        let bob = cos(t) * (sc == .serverRack ? 2.6 : 2.1)
        let hop = sc == .printer ? max(0, sin(time * 4.5)) : 0
        let shake = sc == .rackCrash ? sin(time * 22) * 1.4 : 0
        let takoScale = (small ? 0.72 : 0.77)
        let takoX = -16.0 + shake
        let takoY = (small ? 28.0 : 25.0) + bob - hop * 7.0
        let cycle = fmod(max(0, time), 3.2) / 3.2 // 3.2 秒完整周期（给沙漏漏沙+翻转、打印机吐纸用）

        // Tako 与右侧道具的柔和落地阴影
        glow(takoX, 87, 50, 7.5, 0x215378, 0.15 - 0.04 * hop)

        // 1. 左侧薄荷软糖 Tako
        layer {
            c.translateBy(x: takoX, y: takoY)
            let tilt: Double = {
                switch sc {
                case .hourglass: return cycle >= 0.75 ? 0.025 : 0.05 + 0.012 * sin(t)
                case .serverRack: return -0.02 + 0.015 * sin(t)
                case .rackCrash: return -0.04 + 0.025 * sin(time * 16)
                case .printer: return -0.015 + 0.015 * sin(t)
                case .standard: return 0
                }
            }()
            let press = 0.013 * sin(t) - hop * 0.035
            c.rotate(by: tilt)
            c.scaleBy(x: takoScale * (1 + 0.42 * press), y: takoScale * (1 - press))

            for s in [-1.0, 1.0] {
                layer {
                    c.scaleBy(x: s, y: 1)
                    let rear = isPink ? [0xdb5270, 0xff8896, 0xffadba] : [0x159f90, 0x36c7ac, 0x62e4c3]
                    shade(oval(39, 46, 17, 12), rear)
                    shade(oval(13, 43, 11, 9), rear)
                    // 托腮等待时右侧手臂画在脸前，这里先只画左侧手臂
                    if !(sc == .hourglass && s > 0) { arm(s) }
                }
            }
            head()
            if sc == .serverRack {
                // 黄色冲刺头带 + 右侧飘带
                let waveTail = sin(time * 6) * 4.0
                line(57, -31, 86, -44 + waveTail, 0xffb43d, 8.5)
                stroke(arc(-64, -34, 0, -21, 64, -34), 0xffc348, 11.5)
                stroke(arc(-56, -37, 0, -26, 56, -37), 0xffe89e, 2.8, 0.85)
            }
            for s in [-1.0, 1.0] {
                layer { c.scaleBy(x: s, y: 1); foot(s, hop) }
            }
            layer {
                let lookX: Double = (sc == .hourglass ? 10.5 : sc == .serverRack ? 7.5 : sc == .printer ? 5.0 : 0.0)
                let lookY: Double = {
                    if sc == .hourglass { return cycle < 0.75 ? -1.5 + cycle * 6.0 : -1.5 }
                    return 5.0 * (pose.pitch - 0.13)
                }()
                c.translateBy(x: lookX, y: lookY)
                sceneFace(sc, cycle: cycle)
            }
            if sc == .hourglass {
                // 前景右手软糖爪托腮
                let nudge = cycle >= 0.75 ? -2.2 : 1.3 * sin(t)
                let p = CGMutablePath()
                p.move(to: .init(x: 42, y: 44))
                p.addCurve(to: .init(x: 68, y: 31 + nudge), control1: .init(x: 56, y: 48), control2: .init(x: 72, y: 42 + nudge))
                p.addCurve(to: .init(x: 54, y: 17 + nudge), control1: .init(x: 72, y: 20 + nudge), control2: .init(x: 63, y: 13 + nudge))
                p.addCurve(to: .init(x: 34, y: 34 + nudge), control1: .init(x: 43, y: 20 + nudge), control2: .init(x: 34, y: 27 + nudge))
                p.closeSubpath()
                glow(51, 33 + nudge, 22, 16, 0x0f7d72, 0.42)
                shade(p, [0xc5ffe0, 0x83f6c4, 0x4be0b4, 0x1fb99e], [0, 0.35, 0.72, 1], light: .init(x: 59, y: 22 + nudge), radius: 28)
                layer {
                    c.addPath(p)
                    c.clip()
                    fill(oval(58, 22 + nudge, 4.2, 2.1), 0xfaffef, 0.78)
                }
                stroke(p, 0x168d7f, 2.0, 0.52)
            }
        }

        // 2. 右侧道具（留出 y < -34 给 64pt 窗口的右上角状态徽章）
        let propScale = small ? 0.92 : 1.0
        layer {
            c.translateBy(x: 60.0, y: small ? 49.0 : 47.0)
            c.scaleBy(x: propScale, y: propScale)
            switch sc {
            case .serverRack: drawServerRackProp(crashed: false)
            case .rackCrash: drawServerRackProp(crashed: true)
            case .hourglass: drawHourglassProp(cycle: cycle)
            case .printer: drawPrinterProp(cycle: cycle)
            case .standard: break
            }
        }
    }

    private func sceneFace(_ sc: Tako3DScene, cycle: Double) {
        let blink = (sc == .hourglass && cycle >= 0.75 && cycle < 0.88) || (sc == .serverRack && pose.tick % 14 == 13)
        for s in [-1.0, 1.0] {
            let x = 29.5 * s, cheek = 43.6 * s
            glow(cheek, 15, 17, 11, 0xff8ea9, 0.69)
            shade(oval(cheek, 15, 10.1, 5.5), [0xffafbc, 0xff8daa])
            for i in [-2.2, 2.2] { line(cheek + i + 1, 13, cheek + i - 1, 16.5, 0xffd5da, 1.4) }
            switch sc {
            case .printer:
                stroke(arc(x - 8, 4, x, -10, x + 8, 4), ink, 5.0)
            case .rackCrash:
                line(x - 6, -5, x + 6, 7, ink, 4.5)
                line(x + 6, -5, x - 6, 7, ink, 4.5)
            case .serverRack, .hourglass, .standard:
                if blink {
                    stroke(arc(x - 8, 2, x, 7.5, x + 8, 2), ink, 4.4)
                } else {
                    shade(box(x - 8.5, -9, 17.0, 19.6, 8.5), [0x15223a, 0x19243c, 0x27334c])
                    let hx = sc == .hourglass ? x + 2.2 : x - 2.6
                    fill(oval(hx, -3.2, 3.25, 3.25), 0xffffff)
                    if sc == .serverRack { line(x - 7 * s, -11, x + 7 * s, -17.5, ink, 4.0) }
                }
            }
        }
        switch sc {
        case .printer:
            let mouth = box(-8, 10, 16, 13, 6)
            fill(mouth, ink)
            layer {
                c.addPath(mouth)
                c.clip()
                fill(oval(0, 23, 7.2, 6.7), 0xff8da9)
            }
        case .rackCrash:
            stroke(arc(-6, 17, 0, 10, 6, 17), ink, 4.0)
        case .hourglass:
            if cycle >= 0.75 && cycle < 0.88 {
                stroke(arc(-4.5, 13.8, 0, 16.5, 4.5, 13.8), ink, 3.8)
            } else if cycle >= 0.88 {
                stroke(arc(-5.6, 12.2, 0, 19.4, 5.6, 12.2), ink, 3.9)
            } else {
                fill(oval(0.5, 14.2, 3.8, 3.3), ink)
                fill(oval(0.5, 15.8, 2.2, 1.3), 0xff8da9, 0.85)
            }
        case .serverRack, .standard:
            stroke(arc(-5.8, 12.0, 0, 19.8, 5.8, 12.0), ink, 3.9)
        }
    }

    private func drawStatusPill(y: Double, amber: Bool) {
        let pw = 50.0, ph = 21.0
        let pill = box(-pw / 2, y, pw, ph, ph / 2)
        stroke(pill, 0xf5f9ff, 4.5, 0.90)
        shade(pill, [0x465573, 0x2c3852], [0, 1])
        stroke(pill, amber ? 0xf7b232 : 0x57ebb8, 2.0, 0.90)
        let phaseIdx = pose.tick % 4
        for i in 0..<3 {
            let dx = -12.0 + Double(i) * 12.0
            let dy = y + ph / 2
            let lit = phaseIdx == 2 || (phaseIdx == 0 && i == 0) || (phaseIdx == 1 && i <= 1) || (phaseIdx == 3 && i >= 1)
            if lit {
                let cGlow = amber ? 0xffbe3b : 0x45ebb8
                let cDot = amber ? 0xffc947 : 0x62f7c8
                glow(dx, dy, 6.5, 6.5, cGlow, 0.55)
                fill(oval(dx, dy, 3.8, 3.8), cDot)
                fill(oval(dx - 1.0, dy - 1.0, 1.3, 1.3), 0xffffff, 0.90)
            } else {
                fill(oval(dx, dy, 3.1, 3.1), 0x70809e, 0.72)
            }
        }
    }

    private func drawServerRackProp(crashed: Bool) {
        // 机柜居中于 (0, 0)，底部在 y = +38，顶部在 y = -34
        let rw = 48.0, rh = 70.0
        let top = -32.0
        glow(0, 40, 27, 5, 0x213b5c, 0.22)

        let body = box(-rw / 2, top, rw, rh, 10)
        stroke(body, 0xf5f9ff, 5.0, 0.90)
        shade(body, [0xdfeafe, 0xa8bad6, 0x7386a8], [0, 0.55, 1])
        stroke(body, 0x3b4866, 2.2, 0.92)

        // 内部深色机箱面板
        let panel = box(-rw / 2 + 5.5, top + 6.5, rw - 11, rh - 14, 6)
        shade(panel, [0x3d4c6b, 0x26324a], [0, 1])

        // 3 层刀片槽 + 指示灯
        let litStep = pose.tick % 3
        for row in 0..<3 {
            let sy = top + 12.5 + Double(row) * 17.5
            fill(box(-14.5, sy, 29, 12.5, 3.5), 0x4c5d7e, 0.75)
            let lx = -9.0, ly = sy + 6.2
            if crashed {
                let flash = (pose.tick + row) % 2 == 0
                if flash { glow(lx, ly, 6.0, 6.0, 0xff5a6e, 0.65) }
                fill(oval(lx, ly, 2.8, 2.8), flash ? 0xff6b7d : 0x993d4d)
            } else {
                let lit = row <= litStep
                if lit { glow(lx, ly, 6.0, 6.0, 0x4df2bc, 0.60) }
                fill(oval(lx, ly, 2.8, 2.8), lit ? 0x62f7c8 : 0x7284a3)
            }
            fill(box(-2.0, sy + 4.8, 12.5, 2.8, 1.4), 0xc5d6f0, 0.65)
        }

        if !crashed {
            // 顶部三绿点胶囊 + 机柜启动波纹小短线
            let bobPill = 1.0 * sin(time * 2.5)
            drawStatusPill(y: -73.0 + bobPill, amber: false)
            let pulse = 0.55 + 0.45 * abs(sin(time * 4))
            line(-11, -39, -15, -46, 0x5ff2c2, 2.8, pulse)
            line(0, -40, 0, -48, 0x5ff2c2, 2.8, pulse)
            line(11, -39, 15, -46, 0x5ff2c2, 2.8, pulse)
        } else {
            // 机柜顶部红叉圆章
            let bx = 0.0, by = top + 2.0
            let badge = oval(bx, by, 10.5, 10.5)
            stroke(badge, 0xf5f9ff, 3.8, 0.92)
            shade(badge, [0xff7a8a, 0xe03d56], [0, 1])
            line(bx - 4.0, by - 4.0, bx + 4.0, by + 4.0, 0xffffff, 2.6)
            line(bx + 4.0, by - 4.0, bx - 4.0, by + 4.0, 0xffffff, 2.6)

            // 上方冒白烟云 + 闪烁爆闪闪电火花
            let puff = sin(time * 5.0) * 2.5
            layer {
                c.translateBy(x: 3.0, y: -62.0 + puff * 0.6)
                let cloud = CGMutablePath()
                cloud.addEllipse(in: CGRect(x: -17, y: -9, width: 20, height: 17))
                cloud.addEllipse(in: CGRect(x: -6, y: -15, width: 22, height: 20))
                cloud.addEllipse(in: CGRect(x: 4, y: -8, width: 15, height: 14))
                stroke(cloud, 0x526487, 3.0, 0.35)
                shade(cloud, [0xf8fbff, 0xd8e2f0, 0xb8c6db], [0, 0.6, 1])
            }
            // 爆闪星芒 + 红色闪电
            let zapScale = 0.92 + 0.12 * sin(time * 14.0)
            layer {
                c.translateBy(x: -3.0, y: -44.0)
                c.scaleBy(x: zapScale, y: zapScale)
                let burst = CGMutablePath()
                let pts = 8
                for i in 0..<(pts * 2) {
                    let a = Double(i) * .pi / Double(pts) - .pi / 2
                    let r = i % 2 == 0 ? 22.0 : 11.5
                    let pt = CGPoint(x: cos(a) * r, y: sin(a) * r)
                    if i == 0 { burst.move(to: pt) } else { burst.addLine(to: pt) }
                }
                burst.closeSubpath()
                stroke(burst, 0xf5f9ff, 3.6, 0.90)
                shade(burst, [0xfff29c, 0xffbe3b, 0xf27d16], [0, 0.55, 1])
                // 红色闪电芯
                let bolt = CGMutablePath()
                bolt.move(to: .init(x: 3, y: -11))
                bolt.addLine(to: .init(x: -6, y: 1))
                bolt.addLine(to: .init(x: 0.5, y: 1))
                bolt.addLine(to: .init(x: -3.5, y: 12))
                bolt.addLine(to: .init(x: 6.5, y: -1.5))
                bolt.addLine(to: .init(x: 0, y: -1.5))
                bolt.closeSubpath()
                fill(bolt, 0xf03e52)
            }
        }
    }

    private func drawHourglassProp(cycle: Double) {
        // 沙漏居中于 (0, 1)，高度 74（顶部 -36，底部 +38）
        let hgH = 74.0, hgHalfH = hgH / 2.0
        let flipping = cycle >= 0.75
        let flipT = flipping ? (cycle - 0.75) / 0.25 : 0.0
        let smoothFlip = flipT * flipT * (3 - 2 * flipT)
        let angle = flipping ? smoothFlip * .pi : 0.0
        let lift = flipping ? -sin(flipT * .pi) * 6.5 : 0.0
        let drainT = flipping ? 1.0 : cycle / 0.75
        let topFrac = max(0.06, 0.88 - 0.80 * drainT)
        let botFrac = min(0.92, 0.12 + 0.80 * drainT)

        let shadowScale = flipping ? (1.0 - 0.22 * sin(flipT * .pi)) : 1.0
        glow(0, 40, 26 * shadowScale, 5 * shadowScale, 0x213b5c, 0.22 * shadowScale)

        func drawBody(whiteRimOnly: Bool) {
            let capW = 47.5, capH = 9.8, capR = 4.9
            let capY = hgHalfH - capH
            let glassTopY = -capY + 0.6, glassBotY = capY - 0.6
            let bulbHalfW = 18.8, waistHalfW = 3.5

            let glassPath = CGMutablePath()
            glassPath.move(to: .init(x: -bulbHalfW, y: glassTopY))
            glassPath.addLine(to: .init(x: bulbHalfW, y: glassTopY))
            glassPath.addCurve(to: .init(x: waistHalfW, y: 0),
                               control1: .init(x: bulbHalfW, y: glassTopY + 17),
                               control2: .init(x: waistHalfW + 1.6, y: -6))
            glassPath.addCurve(to: .init(x: bulbHalfW, y: glassBotY),
                               control1: .init(x: waistHalfW + 1.6, y: 6),
                               control2: .init(x: bulbHalfW, y: glassBotY - 17))
            glassPath.addLine(to: .init(x: -bulbHalfW, y: glassBotY))
            glassPath.addCurve(to: .init(x: -waistHalfW, y: 0),
                               control1: .init(x: -bulbHalfW, y: glassBotY - 17),
                               control2: .init(x: -waistHalfW - 1.6, y: 6))
            glassPath.addCurve(to: .init(x: -bulbHalfW, y: glassTopY),
                               control1: .init(x: -waistHalfW - 1.6, y: -6),
                               control2: .init(x: -bulbHalfW, y: glassTopY + 17))
            glassPath.closeSubpath()

            let topCap = box(-capW / 2, -hgHalfH, capW, capH, capR)
            let botCap = box(-capW / 2, hgHalfH - capH, capW, capH, capR)
            let leftPost = box(-capW / 2 + 3.0, -capY - 1.2, 3.8, capY * 2 + 2.4, 1.9)
            let rightPost = box(capW / 2 - 6.8, -capY - 1.2, 3.8, capY * 2 + 2.4, 1.9)

            if whiteRimOnly {
                let rimW = 5.0
                stroke(glassPath, 0xf5f9ff, rimW, 0.90)
                stroke(topCap, 0xf5f9ff, rimW, 0.90)
                stroke(botCap, 0xf5f9ff, rimW, 0.90)
                stroke(leftPost, 0xf5f9ff, rimW, 0.90)
                stroke(rightPost, 0xf5f9ff, rimW, 0.90)
                return
            }

            for post in [leftPost, rightPost] {
                shade(post, [0xffe79a, 0xf7a928, 0xc96f0e], [0, 0.48, 1], horizontal: true)
                stroke(post, 0x3b3348, 1.8, 0.85)
            }

            layer {
                c.addPath(glassPath)
                c.clip()
                shade(glassPath, [0xf3f9ff, 0xdbeafe, 0xe8f3ff, 0xcbdcf5], [0, 0.35, 0.65, 1], horizontal: true)
                glow(0, 14, 24, 26, 0xffbe3b, 0.24)

                // 上球流沙
                let sandH = (abs(glassTopY) - 2.4) * topFrac
                let surfY = -2.4 - sandH
                let dip = flipping ? 0.0 : 2.6
                let topSand = CGMutablePath()
                topSand.move(to: .init(x: -bulbHalfW - 2, y: surfY))
                topSand.addQuadCurve(to: .init(x: bulbHalfW + 2, y: surfY), control: .init(x: 0, y: surfY + dip))
                topSand.addLine(to: .init(x: bulbHalfW + 2, y: 1.8))
                topSand.addLine(to: .init(x: -bulbHalfW - 2, y: 1.8))
                topSand.closeSubpath()
                shade(topSand, [0xffea8a, 0xffbe33, 0xf5950b, 0xd46b08], [0, 0.3, 0.72, 1])
                stroke(arc(-bulbHalfW, surfY + 1.0, 0, surfY + dip + 1.0, bulbHalfW, surfY + 1.0), 0xfff8cc, 2.0, 0.9)

                // 下球沙丘
                let maxH = glassBotY - 4.0
                let baseH = maxH * botFrac
                let peakY = glassBotY - baseH - (flipping ? 1.2 : 3.8)
                let edgeY = glassBotY - baseH * 0.72
                let mound = CGMutablePath()
                mound.move(to: .init(x: -bulbHalfW - 2, y: glassBotY + 2))
                mound.addLine(to: .init(x: -bulbHalfW - 2, y: edgeY))
                mound.addQuadCurve(to: .init(x: 0, y: peakY), control: .init(x: -10, y: peakY + 1.0))
                mound.addQuadCurve(to: .init(x: bulbHalfW + 2, y: edgeY), control: .init(x: 10, y: peakY + 1.0))
                mound.addLine(to: .init(x: bulbHalfW + 2, y: glassBotY + 2))
                mound.closeSubpath()
                shade(mound, [0xffe785, 0xffb82e, 0xf08c0a, 0xc76108], [0, 0.32, 0.72, 1])
                stroke(arc(-14, edgeY - 0.6, 0, peakY - 0.4, 14, edgeY - 0.6), 0xfff7c2, 2.0, 0.85)

                if !flipping {
                    let targetY = glassBotY - maxH * botFrac - 1.8
                    line(0, -1.8, 0, targetY, 0xffca42, 2.8, 0.95)
                    line(-0.6, -1.8, -0.6, targetY, 0xfff5bd, 1.2, 0.90)
                    let gp = fmod(time * 2.4, 1.0)
                    for k in 0..<2 {
                        let gy = 5.0 + fmod(gp + Double(k) * 0.5, 1.0) * max(7.0, targetY - 7.0)
                        fill(oval(k == 0 ? -1.6 : 1.7, gy, 1.6, 1.6), 0xfff3b0, 0.95)
                    }
                }

                stroke(arc(-13, glassTopY + 5, -14.2, glassTopY + 13, -8, -7), 0xffffff, 2.6, 0.82)
                stroke(arc(-8, 7, -14.2, glassBotY - 13, -13, glassBotY - 5), 0xffffff, 2.6, 0.78)
            }

            stroke(glassPath, 0x3b4866, 2.2, 0.90)
            for (idx, cap) in [topCap, botCap].enumerated() {
                shade(cap, [0xffe796, 0xffbe3b, 0xf2930d, 0xc26308], [0, 0.30, 0.72, 1])
                let ySpec = idx == 0 ? -hgHalfH + 2.4 : hgHalfH - capH + 2.4
                line(-capW / 2 + 6.0, ySpec, capW / 2 - 6.0, ySpec, 0xfffbe0, 2.0, 0.85)
                stroke(cap, 0x3b3348, 2.2, 0.92)
            }
        }

        layer {
            c.translateBy(x: 0, y: 1.0 + lift)
            c.rotate(by: angle)
            drawBody(whiteRimOnly: true)
        }
        layer {
            c.translateBy(x: 0, y: 1.0 + lift)
            c.rotate(by: angle)
            drawBody(whiteRimOnly: false)
        }

        if flipping {
            let a = sin(flipT * .pi) * 0.92
            stroke(arc(-26, -24, -14, -40, 8, -39), 0xffc642, 3.0, a)
            stroke(arc(24, 20, 16, 37, -6, 38), 0xffc642, 2.6, a * 0.85)
        }

        let bobPill = flipping ? -2.0 * sin(flipT * .pi) : 0.9 * sin(time * 2.5)
        drawStatusPill(y: -73.0 + bobPill, amber: true)
    }

    private func drawPrinterProp(cycle: Double) {
        // 小打印机位于下方 (y = -8 .. +38)，结果单从顶槽向上滑出
        let pw = 54.0, ph = 44.0, py = -6.0
        glow(0, 40, 30, 5.5, 0x213b5c, 0.20)

        // 吐出的结果单进度：前 45% 从纸槽向上滑出，后 55% 保持展示并微晃
        let slide = min(1.0, cycle / 0.42)
        let ease = 1.0 - pow(1.0 - slide, 3.0)
        let paperH = 26.0 + 26.0 * ease
        let paperW = 36.0
        let paperY = py + 4.0 - paperH

        let body = box(-pw / 2, py, pw, ph, 11)
        let paper = box(-paperW / 2, paperY, paperW, paperH + 6.0, 5)

        // 柔白外边
        stroke(paper, 0xf5f9ff, 4.6, 0.90)
        stroke(body, 0xf5f9ff, 5.0, 0.90)

        // 结果单纸面（带横线和亮绿勾选章）
        shade(paper, [0xffffff, 0xeef5ff, 0xdde9fb], [0, 0.7, 1])
        stroke(paper, 0x4b5d7e, 2.0, 0.88)
        if ease > 0.25 {
            fill(box(-11.5, paperY + 7.5, 23, 3.0, 1.5), 0x8ea2c2, 0.78)
            fill(box(-11.5, paperY + 13.5, 16, 2.8, 1.4), 0xa8bad6, 0.78)
        }
        if ease > 0.55 {
            let cy = paperY + 26.5
            let badgeScale = min(1.0, (ease - 0.55) / 0.35)
            layer {
                c.translateBy(x: 4.5, y: cy)
                c.scaleBy(x: badgeScale, y: badgeScale)
                shade(oval(0, 0, 9.5, 9.5), [0x82ffd2, 0x39d9a4, 0x1fb38a], [0, 0.55, 1])
                let chk = CGMutablePath()
                chk.move(to: .init(x: -4.2, y: 0.2))
                chk.addLine(to: .init(x: -1.0, y: 3.6))
                chk.addLine(to: .init(x: 4.6, y: -3.2))
                stroke(chk, 0xffffff, 2.8)
            }
            // 纸张旁轻快绿芒
            let sp = 0.6 + 0.4 * abs(sin(time * 5))
            line(23, paperY + 18, 29, paperY + 13, 0x45e8b5, 2.6, sp)
            line(24, paperY + 27, 30, paperY + 26, 0x45e8b5, 2.4, sp)
        }

        // 打印机主机身
        shade(body, [0xf3f8ff, 0xc8daf4, 0x90a8ce], [0, 0.55, 1])
        stroke(body, 0x3b4866, 2.2, 0.92)
        // 顶槽深口
        fill(box(-paperW / 2 - 2.5, py + 2.5, paperW + 5, 5.2, 2.6), 0x3b4a69)
        // 前面板底槽 + 绿色电源灯
        fill(box(-18, py + 24, 36, 12, 4), 0xdae7fa, 0.90)
        fill(box(-13, py + 28.5, 18, 3.0, 1.5), 0x62779c, 0.72)
        glow(12.5, py + 15.5, 5.5, 5.5, 0x4ef0ba, 0.65)
        fill(oval(12.5, py + 15.5, 3.0, 3.0), 0x5ff7c8)
    }
}
