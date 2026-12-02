// 虫めがね: マウスのまわりの背景だけを、丸か四角の中で大きくして重ねる (拡大の形で「虫めがね」を選んだとき)
// 外は元の背景のまま。白い縁と影を付けて、どこが拡大されているかわかるようにする

import AppKit
import CoreImage
import CoreImage.CIFilterBuiltins

/// 虫めがねの形
enum LensShape: Equatable {
    /// 丸
    case circle
    /// 四角 (合成した映像と同じ縦横比の長方形)
    case rect
}

/// 拡大のようす (合成した映像の座標)。Processor.zoom に入れる
struct ZoomState {
    /// 倍率 (1 なら元の大きさ)
    var scale: CGFloat
    /// 中心。中心の点は動かさずに、そのまわりを大きくする
    var center: CGPoint
    /// 虫めがねのとき: 形と、大きさ (丸は直径、四角は高さ。映像の高さに対する割合) と、
    /// 出てくる途中の濃さ (0〜1)。nil なら背景全体を拡大
    var lens: (shape: LensShape, size: CGFloat, appear: CGFloat)?
}

enum LensRenderer {
    /// 影と縁の絵 (虫めがねの形と大きさが同じあいだは使い回す)
    struct Decorations {
        var shadow: CIImage
        var ring: CIImage
        /// 絵の左下から虫めがねの中心までの距離
        var margin: CGSize
    }

    /// 白い縁の太さ (丸の半径・四角の高さの半分に対する割合。3 px 以上)
    static func ringWidth(base r: CGFloat) -> CGFloat { max(3, r * 0.035) }
    /// 影のぼかし (丸の半径・四角の高さの半分に対する割合)
    static func shadowBlur(base r: CGFloat) -> CGFloat { r * 0.08 }

    /// 虫めがねの形の道筋 (中心 c、横の半分 hw、縦の半分 hh)
    private static func path(_ shape: LensShape, center c: CGPoint, halfWidth hw: CGFloat, halfHeight hh: CGFloat) -> CGPath {
        let rect = CGRect(x: c.x - hw, y: c.y - hh, width: hw * 2, height: hh * 2)
        return shape == .circle ? CGPath(ellipseIn: rect, transform: nil) : CGPath(rect: rect, transform: nil)
    }

    /// 虫めがねの下に敷く影と、上に重ねる縁の絵。どちらも虫めがねの中心が margin の所に来る。
    /// half は虫めがねの横と縦の半分の長さ
    static func decorations(shape: LensShape, half: CGSize) -> Decorations? {
        let base = min(half.width, half.height)
        let w = ringWidth(base: base)
        let pad = w + shadowBlur(base: base) * 2 + 4
        let margin = CGSize(width: (half.width + pad).rounded(.up), height: (half.height + pad).rounded(.up))
        let center = CGPoint(x: margin.width, y: margin.height)
        func draw(_ body: (CGContext) -> Void) -> CIImage? {
            guard let ctx = CGContext(data: nil, width: Int(margin.width * 2), height: Int(margin.height * 2),
                                      bitsPerComponent: 8, bytesPerRow: 0,
                                      space: CGColorSpace(name: CGColorSpace.sRGB)!,
                                      bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
            body(ctx)
            return ctx.makeImage().map { CIImage(cgImage: $0) }
        }
        // 影: 形を少し下にずらしてぼかした黒 (中は拡大した映像で隠れるので、外側だけが見える)
        guard let shadow = draw({ ctx in
            ctx.setShadow(offset: CGSize(width: 0, height: -base * 0.03), blur: shadowBlur(base: base),
                          color: NSColor.black.withAlphaComponent(0.55).cgColor)
            ctx.setFillColor(NSColor.black.cgColor)
            ctx.addPath(path(shape, center: center, halfWidth: half.width, halfHeight: half.height))
            ctx.fillPath()
        }) else { return nil }
        // 縁: 白い輪と、その外側の細い黒っぽい線 (明るい背景でも境目が見えるように)
        guard let ring = draw({ ctx in
            ctx.setLineJoin(.miter)
            ctx.setStrokeColor(NSColor(white: 0.1, alpha: 0.6).cgColor)
            ctx.setLineWidth(max(1, w * 0.3))
            ctx.addPath(path(shape, center: center, halfWidth: half.width + w, halfHeight: half.height + w))
            ctx.strokePath()
            ctx.setStrokeColor(NSColor.white.cgColor)
            ctx.setLineWidth(w)
            ctx.addPath(path(shape, center: center, halfWidth: half.width + w / 2, halfHeight: half.height + w / 2))
            ctx.strokePath()
        }) else { return nil }
        return Decorations(shadow: shadow, ring: ring, margin: margin)
    }

    /// 虫めがねの中だけ zoomed (拡大した背景) を見せる絵 (影と縁付き)。
    /// appear (0〜1) は出てくる途中の大きさ・濃さ。外は透明
    static func image(zoomed: CIImage, shape: LensShape, center c: CGPoint, half: CGSize, appear: CGFloat,
                      decorations d: Decorations) -> CIImage {
        // 出てくるときは、少し小さい所から広がりながら濃くなる
        let k = 0.8 + 0.2 * appear
        let hw = half.width * k, hh = half.height * k
        let area = CGRect(x: c.x - hw, y: c.y - hh, width: hw * 2, height: hh * 2)
        // 拡大した背景の外 (画面の端の近く) は黒にする
        let filled = zoomed.composited(over: CIImage(color: .black)).cropped(to: area)
        let content: CIImage
        if shape == .circle {
            // 丸の形 (縁を 1 px ぼかして、ぎざぎざにしない)
            let g = CIFilter.radialGradient()
            g.center = c
            g.radius0 = Float(max(0, hw - 1))
            g.radius1 = Float(hw)
            g.color0 = .white
            g.color1 = .black
            let blend = CIFilter.blendWithMask()
            blend.inputImage = filled
            blend.backgroundImage = CIImage(color: .clear).cropped(to: area)
            blend.maskImage = g.outputImage!.cropped(to: area)
            content = blend.outputImage!.cropped(to: area)
        } else {
            content = filled
        }
        // 影と縁は、中心に合わせて置く (出てくる途中は一緒に小さくする)
        let place = CGAffineTransform(translationX: -d.margin.width, y: -d.margin.height)
            .concatenating(CGAffineTransform(scaleX: k, y: k))
            .concatenating(CGAffineTransform(translationX: c.x, y: c.y))
        var img = d.ring.transformed(by: place)
            .composited(over: content)
            .composited(over: d.shadow.transformed(by: place))
        if appear < 0.999 {
            // 透明付き (プリマルチプライド) なので、4 つとも同じ割合で薄くする
            let a = max(0, appear)
            img = img.applyingFilter("CIColorMatrix", parameters: [
                "inputRVector": CIVector(x: a, y: 0, z: 0, w: 0),
                "inputGVector": CIVector(x: 0, y: a, z: 0, w: 0),
                "inputBVector": CIVector(x: 0, y: 0, z: a, w: 0),
                "inputAVector": CIVector(x: 0, y: 0, z: 0, w: a),
            ])
        }
        return img
    }
}
