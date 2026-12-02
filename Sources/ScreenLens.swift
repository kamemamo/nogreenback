// Mac の画面にも拡大を出す: 背景にしている Mac の画面の上に、透明でクリックを通す層を 1 枚重ねる。
// 虫めがねのときは、外部モニターと同じ形の虫めがねをマウスの所に出す。
// 「全体」のときは、外部モニターに今どこが映っているかを枠で示す。
// この層は、画面を取り込むときに外している (自分のアプリのウィンドウは取り込まない) ので、全画面出力には映らない

import AppKit
import MetalKit
import CoreImage

/// Mac の画面に重ねる絵 (1 回分)。座標は、その画面の左下を原点にした画素
struct ScreenLensFrame {
    enum Content {
        /// 虫めがね: 中心 (この点は動かさずにまわりを大きくする)、倍率、形、横と縦の半分の長さ
        case lens(center: CGPoint, scale: CGFloat, shape: LensShape, half: CGSize)
        /// 全体: 外部モニターに映っている範囲
        case area(CGRect)
    }
    var content: Content
    /// 出てくる途中の濃さ (0〜1)
    var appear: CGFloat
}

final class ScreenLensView: MTKView, MTKViewDelegate {
    var processor: Processor!
    /// 次に描く絵 (nil なら何も描かない)
    var frameToDraw: ScreenLensFrame?
    /// 虫めがねの影と縁の絵 (形と大きさが同じあいだは使い回す)
    private var decorationCache: (key: String, image: LensRenderer.Decorations?)?

    func setup(processor: Processor) {
        self.processor = processor
        device = processor.device
        framebufferOnly = false
        colorPixelFormat = .bgra8Unorm
        clearColor = MTLClearColor(red: 0, green: 0, blue: 0, alpha: 0)
        layer?.isOpaque = false
        // 拡大のタイマー (1 秒に 60 回) に合わせて描く
        isPaused = true
        enableSetNeedsDisplay = false
        delegate = self
    }

    func mtkView(_ view: MTKView, drawableSizeWillChange size: CGSize) {}

    func draw(in view: MTKView) {
        guard let drawable = currentDrawable,
              let cb = processor.queue.makeCommandBuffer() else { return }
        let size = CGSize(width: drawable.texture.width, height: drawable.texture.height)
        let bounds = CGRect(origin: .zero, size: size)
        var img = CIImage(color: .clear).cropped(to: bounds)
        if let f = frameToDraw, f.appear > 0.01 {
            switch f.content {
            case let .lens(center, scale, shape, half):
                if let bg = processor.background.latestImage, bg.extent.width > 0, half.width > 1, half.height > 1 {
                    // 取り込んだ画面を、この画面の画素の大きさに合わせる
                    let be = bg.extent
                    let onScreen = bg.transformed(by: CGAffineTransform(translationX: -be.minX, y: -be.minY)
                        .concatenating(CGAffineTransform(scaleX: size.width / be.width, y: size.height / be.height)))
                    let zoomed = onScreen.transformed(by: CGAffineTransform(translationX: -center.x, y: -center.y)
                        .concatenating(CGAffineTransform(scaleX: scale, y: scale))
                        .concatenating(CGAffineTransform(translationX: center.x, y: center.y)))
                        .cropped(to: bounds)
                    let key = "\(shape) \(Int(half.width))x\(Int(half.height))"
                    if decorationCache?.key != key {
                        decorationCache = (key, LensRenderer.decorations(shape: shape, half: half))
                    }
                    if let d = decorationCache?.image {
                        let lens = LensRenderer.image(zoomed: zoomed, shape: shape, center: center, half: half,
                                                      appear: f.appear, decorations: d)
                        img = lens.composited(over: img).cropped(to: bounds)
                    }
                }
            case let .area(rect):
                if let frame = Self.frameImage(rect, pixelsPerPoint: window?.backingScaleFactor ?? 2, appear: f.appear) {
                    img = frame.composited(over: img).cropped(to: bounds)
                }
            }
        }
        let dest = CIRenderDestination(width: Int(size.width), height: Int(size.height),
                                       pixelFormat: colorPixelFormat, commandBuffer: cb) {
            drawable.texture
        }
        dest.isFlipped = true
        dest.alphaMode = .premultiplied
        _ = try? processor.ciContext.startTask(toRender: img, to: dest)
        cb.present(drawable)
        cb.commit()
    }

    /// 範囲を囲む枠 (白い線と、その外側の細い黒っぽい線)
    private static func frameImage(_ r: CGRect, pixelsPerPoint: CGFloat, appear: CGFloat) -> CIImage? {
        guard r.width > 4, r.height > 4 else { return nil }
        let w = (3 * pixelsPerPoint).rounded()
        let o = max(1, (1 * pixelsPerPoint).rounded())
        func ring(_ r: CGRect, width w: CGFloat, color: CIColor) -> CIImage {
            let c = CIImage(color: color)
            return c.cropped(to: CGRect(x: r.minX, y: r.minY, width: r.width, height: w))
                .composited(over: c.cropped(to: CGRect(x: r.minX, y: r.maxY - w, width: r.width, height: w)))
                .composited(over: c.cropped(to: CGRect(x: r.minX, y: r.minY, width: w, height: r.height)))
                .composited(over: c.cropped(to: CGRect(x: r.maxX - w, y: r.minY, width: w, height: r.height)))
        }
        let a = max(0, min(1, appear))
        // 白い線は範囲の内側に、黒っぽい線はそのすぐ内側に置く (画面の端でも見えるように)
        let white = ring(r, width: w, color: CIColor(red: a, green: a, blue: a, alpha: a))
        let dark = ring(r.insetBy(dx: w, dy: w), width: o, color: CIColor(red: 0.1 * 0.6 * a, green: 0.1 * 0.6 * a,
                                                                         blue: 0.1 * 0.6 * a, alpha: 0.6 * a))
        return white.composited(over: dark)
    }
}

/// 背景にしている画面にかぶせる、透明でクリックを通すウィンドウ
final class ScreenLensWindow: NSPanel {
    let view: ScreenLensView
    /// かぶせている画面の名前
    private(set) var screenName: String?

    init(processor: Processor) {
        view = ScreenLensView(frame: .zero, device: processor.device)
        super.init(contentRect: NSRect(x: 0, y: 0, width: 100, height: 100),
                   styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: false)
        view.setup(processor: processor)
        contentView = view
        isOpaque = false
        backgroundColor = .clear
        hasShadow = false
        ignoresMouseEvents = true
        isReleasedWhenClosed = false
        isFloatingPanel = true
        hidesOnDeactivate = false
        // メニューやスライドショーより上に出す (画面の拡大鏡と同じように、いちばん手前)
        level = NSWindow.Level(rawValue: Int(CGShieldingWindowLevel()))
        collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
    }

    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }

    /// screen の上に出して、frame を描く
    func show(_ frame: ScreenLensFrame, on screen: NSScreen) {
        if screenName != screen.localizedName || self.frame != screen.frame {
            screenName = screen.localizedName
            setFrame(screen.frame, display: false)
        }
        view.frameToDraw = frame
        if !isVisible { orderFrontRegardless() }
        view.draw()
    }

    func hide() {
        view.frameToDraw = nil
        if isVisible { orderOut(nil) }
    }
}
