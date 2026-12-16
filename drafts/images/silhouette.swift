// 写真に映っている人を、黒い人型に塗りつぶす（note に載せる画像で、顔を出さないため）。
// 人の形は、アプリと同じ Apple の人物認識（Vision）で取り出す。
// 使い方: swift drafts/images/silhouette.swift 元の画像 書き出す画像.png [--rect x,y,幅,高さ ...] [--outline]
//   --rect … 人が小さく映っていて見つからないときに、人のまわりの範囲（左上が原点、画素）を指定する。
//            その範囲を切り出して、もう一度人物認識にかけ、画像全体の結果と合わせる。何回でも書ける。
//   --outline … 黒い人型のまわりに、細い白いふちを付ける。人が黒い所に重なっていて、人型が見えなくなるときに使う。
import AppKit
import Vision
import CoreImage

var args = Array(CommandLine.arguments.dropFirst())
var rects: [CGRect] = []
let outline = args.contains("--outline")
args.removeAll { $0 == "--outline" }
while let i = args.firstIndex(of: "--rect"), i + 1 < args.count {
    let v = args[i + 1].split(separator: ",").compactMap { Double($0) }
    guard v.count == 4 else { print("--rect は x,y,幅,高さ で書きます"); exit(1) }
    rects.append(CGRect(x: v[0], y: v[1], width: v[2], height: v[3]))
    args.removeSubrange(i...(i + 1))
}
guard args.count == 2 else {
    print("使い方: swift silhouette.swift 元の画像 書き出す画像.png [--rect x,y,幅,高さ ...] [--outline]")
    exit(1)
}
guard let src = CIImage(contentsOf: URL(fileURLWithPath: args[0])) else {
    print("画像を読めません: \(args[0])")
    exit(1)
}

// 画像の中の人を探して、人のところが白、それ以外が黒のマスクを、画像と同じ大きさで返す
func personMask(_ image: CIImage) throws -> CIImage? {
    let request = VNGeneratePersonSegmentationRequest()
    request.qualityLevel = .accurate
    request.outputPixelFormat = kCVPixelFormatType_OneComponent8
    try VNImageRequestHandler(ciImage: image, options: [:]).perform([request])
    guard let buffer = request.results?.first?.pixelBuffer else { return nil }
    let m = CIImage(cvPixelBuffer: buffer)
    return m.transformed(by: CGAffineTransform(scaleX: image.extent.width / m.extent.width,
                                               y: image.extent.height / m.extent.height))
}

let empty = CIImage(color: .black).cropped(to: src.extent)
var mask = try personMask(src)?.cropped(to: src.extent) ?? empty
for r in rects {
    // 左上が原点の指定を、Core Image の左下が原点に直す
    let ci = CGRect(x: r.minX, y: src.extent.height - r.maxY, width: r.width, height: r.height).intersection(src.extent)
    let part = src.cropped(to: ci).transformed(by: CGAffineTransform(translationX: -ci.minX, y: -ci.minY))
    guard let pm = try personMask(part) else { continue }
    let placed = pm.transformed(by: CGAffineTransform(translationX: ci.minX, y: ci.minY))
        .cropped(to: ci).composited(over: empty)
    mask = placed.applyingFilter("CIMaximumCompositing", parameters: [kCIInputBackgroundImageKey: mask])
}

// 少し太らせて、ふちに顔の色が残らないようにする
let grow = max(2, src.extent.width / 400)
mask = mask.applyingFilter("CIMorphologyMaximum", parameters: [kCIInputRadiusKey: grow]).cropped(to: src.extent)
// 半透明のふちも、はっきり黒にする（0.25 以上は人として扱う）
mask = mask.applyingFilter("CIColorMatrix", parameters: [
    "inputRVector": CIVector(x: 4, y: 0, z: 0, w: 0),
    "inputGVector": CIVector(x: 4, y: 0, z: 0, w: 0),
    "inputBVector": CIVector(x: 4, y: 0, z: 0, w: 0),
    "inputBiasVector": CIVector(x: -1, y: -1, z: -1, w: 0),
]).applyingFilter("CIColorClamp")

let black = CIImage(color: .black).cropped(to: src.extent)
var out = black.applyingFilter("CIBlendWithMask", parameters: [
    kCIInputBackgroundImageKey: src,
    kCIInputMaskImageKey: mask,
])
if outline {
    // 人型を少し広げたものから人型を引いて、まわりの細い輪だけを白く塗る
    let width = max(2, src.extent.width / 300)
    let outer = mask.applyingFilter("CIMorphologyMaximum", parameters: [kCIInputRadiusKey: width]).cropped(to: src.extent)
    let ring = mask.applyingFilter("CISubtractBlendMode", parameters: [kCIInputBackgroundImageKey: outer]).cropped(to: src.extent)
    let white = CIImage(color: .white).cropped(to: src.extent)
    out = white.applyingFilter("CIBlendWithMask", parameters: [
        kCIInputBackgroundImageKey: out,
        kCIInputMaskImageKey: ring,
    ])
}

let ctx = CIContext()
let cs = CGColorSpace(name: CGColorSpace.sRGB)!
try ctx.writePNGRepresentation(of: out, to: URL(fileURLWithPath: args[1]), format: .RGBA8, colorSpace: cs)

// 確かめるための数字: 人として塗った画素の割合
var sum: Float = 0
var total = 0
let small = mask.transformed(by: CGAffineTransform(scaleX: 200 / src.extent.width, y: 200 / src.extent.height))
var buf = [UInt8](repeating: 0, count: 200 * 200 * 4)
ctx.render(small, toBitmap: &buf, rowBytes: 200 * 4, bounds: CGRect(x: 0, y: 0, width: 200, height: 200), format: .RGBA8, colorSpace: nil)
for i in stride(from: 0, to: buf.count, by: 4) { sum += Float(buf[i]) / 255; total += 1 }
print("wrote \(args[1])  \(Int(src.extent.width))x\(Int(src.extent.height))  塗った割合 \(String(format: "%.1f", sum / Float(total) * 100))%")
