import AppKit

// note 用の画像を描く。座標は左上が原点（flipped）。scale 倍の解像度で書き出す。
let repo = "/Users/mamoru/nogreenback"
let outDir = repo + "/drafts/images"
try? FileManager.default.createDirectory(atPath: outDir, withIntermediateDirectories: true)

// 色（アイコンに合わせる）
func rgb(_ hex: UInt32, _ a: CGFloat = 1) -> NSColor {
    NSColor(srgbRed: CGFloat((hex >> 16) & 0xff) / 255, green: CGFloat((hex >> 8) & 0xff) / 255, blue: CGFloat(hex & 0xff) / 255, alpha: a)
}
let ink = rgb(0x1C1C21)
let green = rgb(0x18A34A)
let orange = rgb(0xFF8A3D)
let pink = rgb(0xFF4170)
let sub = rgb(0x5A5A66)
let checkA = rgb(0xF4F4F6)
let checkB = rgb(0xE6E6EA)

func font(_ w: Int, _ size: CGFloat) -> NSFont {
    NSFont(name: "HiraginoSans-W\(w)", size: size) ?? NSFont.systemFont(ofSize: size, weight: .bold)
}

func render(_ name: String, width: CGFloat, height: CGFloat, scale: CGFloat = 2, draw: () -> Void) {
    let pw = Int(width * scale), ph = Int(height * scale)
    let cs = CGColorSpace(name: CGColorSpace.sRGB)!
    let ctx = CGContext(data: nil, width: pw, height: ph, bitsPerComponent: 8, bytesPerRow: 0, space: cs,
                        bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
    ctx.translateBy(x: 0, y: CGFloat(ph))
    ctx.scaleBy(x: scale, y: -scale)
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(cgContext: ctx, flipped: true)
    draw()
    NSGraphicsContext.restoreGraphicsState()
    let rep = NSBitmapImageRep(cgImage: ctx.makeImage()!)
    let data = rep.representation(using: .png, properties: [:])!
    try! data.write(to: URL(fileURLWithPath: "\(outDir)/\(name).png"))
    print("wrote \(name).png \(pw)x\(ph)")
}

func fill(_ r: NSRect, _ c: NSColor, radius: CGFloat = 0) {
    c.setFill()
    NSBezierPath(roundedRect: r, xRadius: radius, yRadius: radius).fill()
}

func stroke(_ r: NSRect, _ c: NSColor, width: CGFloat, radius: CGFloat = 0) {
    c.setStroke()
    let p = NSBezierPath(roundedRect: r.insetBy(dx: width / 2, dy: width / 2), xRadius: radius, yRadius: radius)
    p.lineWidth = width
    p.stroke()
}

func checker(_ r: NSRect, cell: CGFloat) {
    checkA.setFill(); r.fill()
    checkB.setFill()
    var y = r.minY, row = 0
    while y < r.maxY {
        var x = r.minX + (row % 2 == 0 ? 0 : cell)
        while x < r.maxX {
            NSRect(x: x, y: y, width: cell, height: cell).intersection(r).fill()
            x += cell * 2
        }
        y += cell; row += 1
    }
}

func shadow(_ blur: CGFloat, _ dy: CGFloat, _ a: CGFloat, _ body: () -> Void) {
    NSGraphicsContext.saveGraphicsState()
    let s = NSShadow()
    s.shadowBlurRadius = blur
    s.shadowOffset = NSSize(width: 0, height: -dy)  // flipped なので下へ落とすには負
    s.shadowColor = NSColor.black.withAlphaComponent(a)
    s.set()
    body()
    NSGraphicsContext.restoreGraphicsState()
}

@discardableResult
func text(_ s: String, _ f: NSFont, _ c: NSColor, in r: NSRect, align: NSTextAlignment = .left, lineHeight: CGFloat = 1.25) -> CGFloat {
    let ps = NSMutableParagraphStyle()
    ps.alignment = align
    ps.lineBreakMode = .byWordWrapping
    ps.minimumLineHeight = f.pointSize * lineHeight
    ps.maximumLineHeight = f.pointSize * lineHeight
    let a = NSAttributedString(string: s, attributes: [.font: f, .foregroundColor: c, .paragraphStyle: ps])
    let b = a.boundingRect(with: NSSize(width: r.width, height: 10000), options: [.usesLineFragmentOrigin])
    a.draw(with: NSRect(x: r.minX, y: r.minY, width: r.width, height: max(r.height, b.height)), options: [.usesLineFragmentOrigin])
    return b.height
}

func textWidth(_ s: String, _ f: NSFont) -> CGFloat {
    NSAttributedString(string: s, attributes: [.font: f]).size().width
}

func fit(_ str: String, _ w: Int, _ size: CGFloat, maxWidth: CGFloat) -> NSFont {
    var sz = size
    while sz > 8 && textWidth(str, font(w, sz)) > maxWidth { sz -= 1 }
    return font(w, sz)
}

// 切り抜かれた人物（アイコンと同じ、オレンジからピンクの丸い頭と肩）
func person(center x: CGFloat, top y: CGFloat, size s: CGFloat) {
    let head = NSBezierPath(ovalIn: NSRect(x: x - s * 0.22, y: y, width: s * 0.44, height: s * 0.44))
    let body = NSBezierPath()
    let by = y + s * 0.52, bw = s * 0.46, bh = s * 0.48
    body.move(to: NSPoint(x: x - bw, y: by + bh))
    body.curve(to: NSPoint(x: x, y: by), controlPoint1: NSPoint(x: x - bw, y: by + bh * 0.25), controlPoint2: NSPoint(x: x - bw * 0.55, y: by))
    body.curve(to: NSPoint(x: x + bw, y: by + bh), controlPoint1: NSPoint(x: x + bw * 0.55, y: by), controlPoint2: NSPoint(x: x + bw, y: by + bh * 0.25))
    body.close()
    let g = NSGradient(starting: orange, ending: pink)!
    shadow(s * 0.06, s * 0.03, 0.18) {
        g.draw(in: head, angle: 90)
        g.draw(in: body, angle: 90)
    }
}

func arrow(from a: NSPoint, to b: NSPoint, color: NSColor, width: CGFloat = 4, head: CGFloat = 16) {
    let ang = atan2(b.y - a.y, b.x - a.x)
    let tip = b
    let base = NSPoint(x: b.x - cos(ang) * head, y: b.y - sin(ang) * head)
    color.setStroke()
    let p = NSBezierPath()
    p.move(to: a); p.line(to: base)
    p.lineWidth = width
    p.lineCapStyle = .round
    p.stroke()
    let t = NSBezierPath()
    t.move(to: tip)
    t.line(to: NSPoint(x: base.x + cos(ang + .pi / 2) * head * 0.6, y: base.y + sin(ang + .pi / 2) * head * 0.6))
    t.line(to: NSPoint(x: base.x + cos(ang - .pi / 2) * head * 0.6, y: base.y + sin(ang - .pi / 2) * head * 0.6))
    t.close()
    color.setFill(); t.fill()
}

func pill(_ s: String, _ f: NSFont, at p: NSPoint, bg: NSColor, fg: NSColor, padX: CGFloat = 18, padY: CGFloat = 9) -> NSRect {
    let w = textWidth(s, f) + padX * 2
    let h = f.pointSize * 1.25 + padY * 2
    let r = NSRect(x: p.x, y: p.y, width: w, height: h)
    fill(r, bg, radius: h / 2)
    text(s, f, fg, in: NSRect(x: r.minX + padX, y: r.minY + padY, width: w, height: h))
    return r
}

let icon = NSImage(contentsOfFile: repo + "/Icons/AppIcon.png")!

// ---------- 見出し画像（note 推奨 1280x670） ----------
func header(_ name: String, number: Int, lines: [String], note: String) {
    render(name, width: 1280, height: 670) {
        checker(NSRect(x: 0, y: 0, width: 1280, height: 670), cell: 40)
        // 白い板
        let card = NSRect(x: 60, y: 60, width: 1160, height: 550)
        shadow(30, 10, 0.12) { fill(card, .white, radius: 36) }
        // 連載の札
        _ = pill("連載 NoGreenBack をつくる　第 \(number) 回", font(6, 26), at: NSPoint(x: 120, y: 120), bg: green, fg: .white)
        // 題名
        var size: CGFloat = 58
        for l in lines { size = min(size, fit(l, 8, 58, maxWidth: 680).pointSize) }
        var y: CGFloat = 215
        for l in lines {
            y += text(l, font(8, size), ink, in: NSRect(x: 120, y: y, width: 720, height: 80), lineHeight: 1.35)
        }
        // 下の一言
        text(note, font(6, 28), sub, in: NSRect(x: 120, y: 525, width: 700, height: 40))
        // アイコン
        icon.draw(in: NSRect(x: 830, y: 150, width: 370, height: 370), from: .zero, operation: .sourceOver, fraction: 1, respectFlipped: true, hints: nil)
    }
}

header("01-header", number: 1,
       lines: ["グリーンバックなしで、", "自分だけを切り抜くアプリ", "「NoGreenBack」を作りました"],
       note: "Mac・Windows 対応／無料")
header("02-header", number: 2,
       lines: ["画面の隅に自分を出す", "ワイプと、", "きれいに切り抜くコツ"],
       note: "Zoom・Teams・OBS でも使えます")
header("03-header", number: 3,
       lines: ["画面や iPhone を背景に", "プロジェクターに", "全画面で出す"],
       note: "OBS を使わずに、このアプリだけで")
header("04-header", number: 4,
       lines: ["書き込む・", "キーを見せる・", "指し示す"],
       note: "手書き・ホワイトボード・キーボード・指し棒")
header("05-header", number: 5,
       lines: ["話した言葉を", "その場で字幕に。", "そのまま録画まで"],
       note: "声はパソコンの中だけで文字にします")
header("06-header", number: 6,
       lines: ["作り始めたきっかけと、", "最初の 1 週間"],
       note: "Claude と作った NoGreenBack")
header("07-header", number: 7,
       lines: ["Mac 版を Windows に", "仕様書を真ん中に置いて、", "2 つの版を作る"],
       note: "Claude と作った NoGreenBack")
header("08-header", number: 8,
       lines: ["Claude と一緒に", "作るときの「約束」"],
       note: "Claude と作った NoGreenBack")
header("09-header", number: 9,
       lines: ["画面の細かい所を", "大きく見せる", "背景の拡大と虫めがね"],
       note: "Mac・Windows 対応／無料")
header("10-header", number: 10,
       lines: ["ATEM Mini（無印も）を", "ボタンで切り替える", "最近の小さな改良まとめ"],
       note: "Mac・Windows 対応／無料")

// ---------- 第 1 回の図: NoGreenBack でできること ----------
render("01-what-it-can-do", width: 1280, height: 880) {
    fill(NSRect(x: 0, y: 0, width: 1280, height: 880), .white)
    text("NoGreenBack でできること", font(8, 44), ink, in: NSRect(x: 0, y: 50, width: 1280, height: 60), align: .center)
    text("ふつうの Web カメラから、人物だけを切り抜いて、いろいろな形で使えます", font(4, 24), sub,
         in: NSRect(x: 0, y: 118, width: 1280, height: 36), align: .center)

    // 1. カメラ
    let cam = NSRect(x: 50, y: 360, width: 230, height: 230)
    shadow(16, 6, 0.10) { fill(cam, .white, radius: 28) }
    stroke(cam, rgb(0xDCDCE0), width: 2, radius: 28)
    // カメラの絵
    let cx = cam.midX, cy = cam.minY + 85
    fill(NSRect(x: cx - 60, y: cy - 34, width: 120, height: 76), ink, radius: 16)
    fill(NSRect(x: cx - 22, y: cy - 48, width: 44, height: 20), ink, radius: 6)
    rgb(0xFFFFFF).setFill(); NSBezierPath(ovalIn: NSRect(x: cx - 26, y: cy - 22, width: 52, height: 52)).fill()
    ink.setFill(); NSBezierPath(ovalIn: NSRect(x: cx - 16, y: cy - 12, width: 32, height: 32)).fill()
    text("Web カメラ", font(7, 28), ink, in: NSRect(x: cam.minX, y: cam.minY + 150, width: cam.width, height: 40), align: .center)
    text("グリーンバックなし", font(4, 20), sub, in: NSRect(x: cam.minX, y: cam.minY + 188, width: cam.width, height: 30), align: .center)

    arrow(from: NSPoint(x: cam.maxX + 14, y: cam.midY), to: NSPoint(x: 360, y: cam.midY), color: rgb(0xB8B8C0), width: 5, head: 20)

    // 2. 切り抜く
    let cut = NSRect(x: 370, y: 300, width: 300, height: 350)
    shadow(16, 6, 0.10) { fill(cut, .white, radius: 28) }
    let inner = NSRect(x: cut.minX + 24, y: cut.minY + 24, width: cut.width - 48, height: 220)
    NSGraphicsContext.saveGraphicsState()
    NSBezierPath(roundedRect: inner, xRadius: 18, yRadius: 18).addClip()
    checker(inner, cell: 22)
    person(center: inner.midX, top: inner.minY + 36, size: 184)
    NSGraphicsContext.restoreGraphicsState()
    stroke(cut, green, width: 4, radius: 28)
    text("人物だけを切り抜く", font(8, 28), ink, in: NSRect(x: cut.minX, y: inner.maxY + 22, width: cut.width, height: 40), align: .center)
    text("パソコンの中だけで処理", font(4, 20), sub, in: NSRect(x: cut.minX, y: inner.maxY + 62, width: cut.width, height: 30), align: .center)

    // 3. 使い方 5 つ
    let items: [(String, String, String)] = [
        ("ワイプ", "画面の隅に自分を重ねる（Zoom・Teams にも）", "第 2 回"),
        ("背景と合成して全画面", "画面や iPhone を後ろに敷いて、プロジェクターへ", "第 3 回"),
        ("書き込む・指し示す", "手書き・ホワイトボード・キーボード・指し棒", "第 4 回"),
        ("字幕と録画", "話した言葉を字幕に。合成した映像をそのまま録画", "第 5 回"),
        ("ほかのアプリへ送る", "背景が透明なまま OBS などへ", "第 2 回"),
    ]
    let x0: CGFloat = 750, w: CGFloat = 490, h: CGFloat = 104, gap: CGFloat = 20
    let top: CGFloat = 200
    for (i, it) in items.enumerated() {
        let r = NSRect(x: x0, y: top + CGFloat(i) * (h + gap), width: w, height: h)
        arrow(from: NSPoint(x: cut.maxX + 14, y: cut.midY), to: NSPoint(x: r.minX - 8, y: r.midY), color: rgb(0xB8B8C0), width: 4, head: 16)
        shadow(12, 4, 0.08) { fill(r, .white, radius: 20) }
        stroke(r, rgb(0xDCDCE0), width: 2, radius: 20)
        // 番号
        let n = NSRect(x: r.minX + 18, y: r.midY - 22, width: 44, height: 44)
        let g = NSGradient(starting: orange, ending: pink)!
        g.draw(in: NSBezierPath(ovalIn: n), angle: 90)
        text("\(i + 1)", font(8, 24), .white, in: NSRect(x: n.minX, y: n.minY + 8, width: n.width, height: 30), align: .center)
        text(it.0, fit(it.0, 7, 25, maxWidth: w - 180), ink, in: NSRect(x: r.minX + 78, y: r.minY + 20, width: w - 170, height: 34))
        text(it.1, fit(it.1, 4, 18, maxWidth: w - 100), sub, in: NSRect(x: r.minX + 78, y: r.minY + 60, width: w - 90, height: 30))
        text(it.2, font(6, 17), green, in: NSRect(x: r.maxX - 92, y: r.minY + 22, width: 74, height: 26), align: .right)
    }

    text("Mac 版（Apple Silicon・macOS 12 以降）と Windows 版（Windows 11）。どちらも無料です。", font(4, 20), sub,
         in: NSRect(x: 0, y: 830, width: 1280, height: 30), align: .center)
}
