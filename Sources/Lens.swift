// 虫めがね: マウスのまわりの背景だけを、丸の中で大きくして重ねる (拡大の形で「虫めがね」を選んだとき)
// 丸の外は元の背景のまま。丸には白い縁と影を付けて、どこが拡大されているかわかるようにする

import AppKit
import CoreImage
import CoreImage.CIFilterBuiltins

/// 拡大のようす (合成した映像の座標)。Processor.zoom に入れる
struct ZoomState {
    /// 倍率 (1 なら元の大きさ)
    var scale: CGFloat
    /// 中心。中心の点は動かさずに、そのまわりを大きくする
    var center: CGPoint
    /// 虫めがねのとき: 丸の直径 (映像の高さに対する割合) と、出てくる途中の濃さ (0〜1)。nil なら背景全体を拡大
    var lens: (size: CGFloat, appear: CGFloat)?
}

enum LensRenderer {
    /// 白い縁の太さ (丸の半径に対する割合。3 px 以上)
    static func ringWidth(radius r: CGFloat) -> CGFloat { max(3, r * 0.035) }
    /// 影のぼかし (丸の半径に対する割合)
    static func shadowBlur(radius r: CGFloat) -> CGFloat { r * 0.08 }

    /// 丸の下に敷く影と、丸の上に重ねる縁の絵。どちらも丸の中心が (margin, margin) に来る
    static func decorations(radius r: CGFloat) -> (shadow: CIImage, ring: CIImage, margin: CGFloat)? {
        let w = ringWidth(radius: r)
        let margin = (r + w + shadowBlur(radius: r) * 2 + 4).rounded(.up)
        let side = Int(margin * 2)
        let center = CGPoint(x: margin, y: margin)
        func draw(_ body: (CGContext) -> Void) -> CIImage? {
            guard let ctx = CGContext(data: nil, width: side, height: side, bitsPerComponent: 8, bytesPerRow: 0,
                                      space: CGColorSpace(name: CGColorSpace.sRGB)!,
                                      bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue) else { return nil }
            body(ctx)
            return ctx.makeImage().map { CIImage(cgImage: $0) }
        }
        // 影: 丸を少し下にずらしてぼかした黒 (丸の中は拡大した映像で隠れるので、外側だけが見える)
        guard let shadow = draw({ ctx in
            ctx.setShadow(offset: CGSize(width: 0, height: -r * 0.03), blur: shadowBlur(radius: r),
                          color: NSColor.black.withAlphaComponent(0.55).cgColor)
            ctx.setFillColor(NSColor.black.cgColor)
            ctx.fillEllipse(in: CGRect(x: center.x - r, y: center.y - r, width: r * 2, height: r * 2))
        }) else { return nil }
        // 縁: 白い輪と、その外側の細い黒っぽい線 (明るい背景でも境目が見えるように)
        guard let ring = draw({ ctx in
            let outer = r + w
            ctx.setStrokeColor(NSColor(white: 0.1, alpha: 0.6).cgColor)
            ctx.setLineWidth(max(1, w * 0.3))
            ctx.strokeEllipse(in: CGRect(x: center.x - outer, y: center.y - outer, width: outer * 2, height: outer * 2))
            ctx.setStrokeColor(NSColor.white.cgColor)
            ctx.setLineWidth(w)
            let mid = r + w / 2
            ctx.strokeEllipse(in: CGRect(x: center.x - mid, y: center.y - mid, width: mid * 2, height: mid * 2))
        }) else { return nil }
        return (shadow, ring, margin)
    }

    /// 丸の中だけ zoomed (拡大した背景) を見せる絵 (影と縁付き)。
    /// appear (0〜1) は出てくる途中の大きさ・濃さ。丸の外は透明
    static func image(zoomed: CIImage, center c: CGPoint, radius r: CGFloat, appear: CGFloat,
                      decorations d: (shadow: CIImage, ring: CIImage, margin: CGFloat)) -> CIImage {
        // 出てくるときは、少し小さい所から広がりながら濃くなる
        let k = 0.8 + 0.2 * appear
        let rr = r * k
        let disk = CGRect(x: c.x - rr, y: c.y - rr, width: rr * 2, height: rr * 2)
        // 丸の形 (縁を 1 px ぼかして、ぎざぎざにしない)
        let g = CIFilter.radialGradient()
        g.center = c
        g.radius0 = Float(max(0, rr - 1))
        g.radius1 = Float(rr)
        g.color0 = .white
        g.color1 = .black
        let blend = CIFilter.blendWithMask()
        // 拡大した背景の外 (画面の端の近く) は黒にする
        blend.inputImage = zoomed.composited(over: CIImage(color: .black)).cropped(to: disk)
        blend.backgroundImage = CIImage(color: .clear).cropped(to: disk)
        blend.maskImage = g.outputImage!.cropped(to: disk)
        let content = blend.outputImage!.cropped(to: disk)
        // 影と縁は、中心に合わせて置く (出てくる途中は一緒に小さくする)
        let place = CGAffineTransform(translationX: -d.margin, y: -d.margin)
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
