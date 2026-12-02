// Direct3D 11 での合成と表示 (SPEC.md 4 章)
// - カメラのコマをテクスチャに上げ、キャンバス (合成した映像) に人物を置く
// - キャンバスを、プレビューなどのスワップチェーンに縦横比を保って描く (透明な部分は市松模様、余白は黒)
// - ワイプは、キャンバスを通さずに人物だけを透明なスワップチェーン (DirectComposition) に描く
// ここで使うものは、すべて Pipeline の lock の中から呼ぶ (Direct3D の immediate context は 1 つのスレッドからしか使えない)。

using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace NoGreenBack.Video;

[StructLayout(LayoutKind.Sequential)]
struct ShaderParams
{
    public Vector4 Rect;    // 合成: 人物を置く四角 / 表示: 映像を置く四角 (どちらも左上原点の画素)
    public Vector4 P0;      // 合成: x 明るさの倍率, y マスクがある, z 左右反転, w 人物を出す / 表示: x 市松模様のます目の大きさ, y 市松模様を敷く
    public Vector4 P1;
    public Vector4 P2;
}

public sealed class Gpu : IDisposable
{
    // シェーダー。D3DCompiler には ASCII だけを渡す (日本語のコメントを入れると、文字数とバイト数がずれて末尾が切れる)
    // VS: 画面全体を覆う三角形 1 つ
    // PSComposite: カメラの映像をマスクで切り抜き、明るさの倍率を掛けて、透明の上に置く (出力はプリマルチプライドα)。
    //             マスクは線形補間でカメラの大きさに広げる。マスクがまだないときは人物を出さない
    // PSPresent: 縦横比を保って置き、透明な部分だけ市松模様 (明るい灰 0.8 と暗い灰 0.55)、外は黒
    // PSFill: p1 の色で塗る (ホワイトボードの板。プリマルチプライドα)
    // PSImage: 画像 (プリマルチプライドα) を rect に置く。外は何もしない
    // PSSpout: Spout に送る映像を写す。p0.x が 1 なら上下反転、p0.y が 1 ならストレートα (rgb を α で割る)
    // PSOpaque: 背景映像を rect に不透明で置く (機器によってはαが 0 で届くので、αは使わない)。外は何もしない
    // PSLens: 虫めがね。rect に置いた (拡大した) 背景を、p0.xy を中心とする丸か四角の中だけに出す。
    //         丸は半径 p0.z。四角 (p2.y が 1) は横の半分 p0.z・縦の半分 p2.x の長方形 (角はとがらせる)。
    //         p0.w は出てくる途中の濃さ (0..1。形は 80% から 100% に広がる)。p1 は x 白い輪の太さ, y 外側の線の太さ, z 影のぼかし, w 影のずれ。
    //         奥から: 影 (黒 0.55) → 外側の細い線 (灰 0.1, 0.6) → 拡大した背景 (届かない所は黒) → 白い輪
    //         s は形の縁からの距離 (中は負)。四角は、縁と輪がとがった角になるよう、x と y の大きい方で測る
    // PSFrame: rect の四角の内側に沿った枠 (外から p0.x の太さの白、p0.y の太さの黒っぽい線 (灰 0.1, 0.6))。p0.z は濃さ
    const string Shaders = """
        cbuffer Params : register(b0) { float4 rect; float4 p0; float4 p1; float4 p2; };
        Texture2D tex : register(t0);
        Texture2D maskTex : register(t1);
        SamplerState smp : register(s0);

        struct VO { float4 pos : SV_Position; };

        VO VS(uint id : SV_VertexID)
        {
            VO o;
            float2 uv = float2((id << 1) & 2, id & 2);
            o.pos = float4(uv * float2(2, -2) + float2(-1, 1), 0, 1);
            return o;
        }

        float4 PSComposite(VO i) : SV_Target
        {
            float2 q = (i.pos.xy - rect.xy) / rect.zw;
            if (p0.w < 0.5 || p0.y < 0.5 || any(q < 0) || any(q > 1)) return 0;
            if (p0.z > 0.5) q.x = 1 - q.x;
            float3 rgb = saturate(tex.Sample(smp, q).rgb * p0.x);
            float a = maskTex.Sample(smp, q).r;
            return float4(rgb * a, a);
        }

        float4 PSFill(VO i) : SV_Target
        {
            return p1;
        }

        float4 PSImage(VO i) : SV_Target
        {
            float2 q = (i.pos.xy - rect.xy) / rect.zw;
            if (any(q < 0) || any(q > 1)) return 0;
            return tex.Sample(smp, q);
        }

        float4 PSSpout(VO i) : SV_Target
        {
            float2 q = i.pos.xy / rect.zw;
            if (p0.x > 0.5) q.y = 1 - q.y;
            float4 c = tex.Sample(smp, q);
            if (p0.y > 0.5 && c.a > 0) c.rgb = saturate(c.rgb / c.a);
            return c;
        }

        float4 PSOpaque(VO i) : SV_Target
        {
            float2 q = (i.pos.xy - rect.xy) / rect.zw;
            if (any(q < 0) || any(q > 1)) return 0;
            return float4(tex.Sample(smp, q).rgb, 1);
        }

        float4 PSLens(VO i) : SV_Target
        {
            float2 c = p0.xy;
            float k = 0.8 + 0.2 * saturate(p0.w);
            float w = p1.x * k, lw = p1.y * k, blur = max(p1.z * k, 1), off = p1.w * k;
            float2 half2 = float2(p0.z, p2.y > 0.5 ? p2.x : p0.z) * k;
            float2 v = i.pos.xy - c;
            float2 vs = v - float2(0, off);
            float s, ss;
            if (p2.y > 0.5)
            {
                float2 e = abs(v) - half2;
                s = max(e.x, e.y);
                float2 es = abs(vs) - half2;
                ss = length(max(es, 0)) + min(max(es.x, es.y), 0);
            }
            else
            {
                s = length(v) - half2.x;
                ss = length(vs) - half2.x;
            }
            float4 o = float4(0, 0, 0, 0.55 * (1 - smoothstep(-blur, blur, ss)));
            float la = 0.6 * saturate(lw * 0.5 + 0.5 - abs(s - w));
            o = float4(0.1, 0.1, 0.1, 1) * la + o * (1 - la);
            float ca = saturate(w * 0.5 - s);
            if (ca > 0)
            {
                float2 q = (i.pos.xy - rect.xy) / rect.zw;
                float3 rgb = (any(q < 0) || any(q > 1)) ? float3(0, 0, 0) : tex.Sample(smp, q).rgb;
                o = float4(rgb, 1) * ca + o * (1 - ca);
            }
            float ra = saturate(min(s + 0.5, w - s + 0.5));
            o = float4(1, 1, 1, 1) * ra + o * (1 - ra);
            return o * saturate(p0.w);
        }

        float4 PSFrame(VO i) : SV_Target
        {
            float2 v = i.pos.xy - rect.xy;
            float d = min(min(v.x, rect.z - v.x), min(v.y, rect.w - v.y));
            float a = saturate(p0.z);
            if (d < 0) return float4(0, 0, 0, 0);
            if (d < p0.x) return float4(a, a, a, a);
            if (d < p0.x + p0.y) return float4(0.06 * a, 0.06 * a, 0.06 * a, 0.6 * a);
            return float4(0, 0, 0, 0);
        }

        float4 PSPresent(VO i) : SV_Target
        {
            float2 q = (i.pos.xy - rect.xy) / rect.zw;
            if (any(q < 0) || any(q > 1)) return float4(0, 0, 0, 1);
            float4 c = tex.Sample(smp, q);
            float2 cell = floor((i.pos.xy - rect.xy) / p0.x);
            float g = fmod(cell.x + cell.y, 2) < 1 ? 0.8 : 0.55;
            float3 under = p0.y > 0.5 ? g.xxx : float3(0, 0, 0);
            return float4(c.rgb + under * (1 - c.a), 1);
        }
        """;

    public ID3D11Device Device { get; }
    public ID3D11DeviceContext Context { get; }

    readonly ID3D11VertexShader vs;
    readonly ID3D11PixelShader psComposite, psPresent, psFill, psImage, psOpaque, psSpout, psLens, psFrame;
    readonly ID3D11SamplerState sampler;
    readonly ID3D11BlendState blendOver;   // プリマルチプライドαで上に重ねる
    readonly ID3D11Buffer paramsBuffer;

    ID3D11Texture2D? cameraTex;
    ID3D11ShaderResourceView? cameraSrv;
    int cameraW, cameraH;

    ID3D11Texture2D? maskTex;
    ID3D11ShaderResourceView? maskSrv;
    int maskW, maskH;
    bool hasMask;

    ID3D11Texture2D? canvasTex;
    ID3D11RenderTargetView? canvasRtv;
    public ID3D11ShaderResourceView? CanvasSrv { get; private set; }
    /// キャンバスに描き足すための描き込み先 (指し棒をあとから重ねる)
    public ID3D11RenderTargetView? CanvasRtv => canvasRtv;
    public int CanvasWidth { get; private set; }
    public int CanvasHeight { get; private set; }

    public Gpu()
    {
        D3D11.D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0], out ID3D11Device device, out ID3D11DeviceContext context).CheckError();
        Device = device;
        Context = context;

        vs = Device.CreateVertexShader(Compile("VS", "vs_5_0"));
        psComposite = Device.CreatePixelShader(Compile("PSComposite", "ps_5_0"));
        psPresent = Device.CreatePixelShader(Compile("PSPresent", "ps_5_0"));
        psFill = Device.CreatePixelShader(Compile("PSFill", "ps_5_0"));
        psImage = Device.CreatePixelShader(Compile("PSImage", "ps_5_0"));
        psOpaque = Device.CreatePixelShader(Compile("PSOpaque", "ps_5_0"));
        psSpout = Device.CreatePixelShader(Compile("PSSpout", "ps_5_0"));
        psLens = Device.CreatePixelShader(Compile("PSLens", "ps_5_0"));
        psFrame = Device.CreatePixelShader(Compile("PSFrame", "ps_5_0"));
        // 画面の取り込み (Windows.Graphics.Capture) が別のスレッドからもこのデバイスを使うので、守りを付ける
        using (var mt = Context.QueryInterface<ID3D11Multithread>()) mt.SetMultithreadProtected(true);
        sampler = Device.CreateSamplerState(SamplerDescription.LinearClamp);
        var blend = new BlendDescription();
        blend.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.One, DestinationBlend = Blend.InverseSourceAlpha, BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One, DestinationBlendAlpha = Blend.InverseSourceAlpha, BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All,
        };
        blendOver = Device.CreateBlendState(blend);
        paramsBuffer = Device.CreateBuffer(new BufferDescription((uint)Marshal.SizeOf<ShaderParams>(), BindFlags.ConstantBuffer));
    }

    static byte[] Compile(string entry, string profile) =>
        Compiler.Compile(Shaders, entry, "NoGreenBack.hlsl", profile, ShaderFlags.OptimizationLevel3).ToArray();

    /// カメラのコマ (BGRA) をテクスチャに上げる
    public unsafe void UploadCamera(byte[] pixels, int width, int height)
    {
        if (cameraTex == null || cameraW != width || cameraH != height)
        {
            cameraSrv?.Dispose(); cameraTex?.Dispose();
            cameraTex = Device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
            });
            cameraSrv = Device.CreateShaderResourceView(cameraTex);
            cameraW = width; cameraH = height;
        }
        fixed (byte* p = pixels)
            Context.UpdateSubresource(cameraTex, 0, null, (IntPtr)p, (uint)(width * 4), 0);
    }

    /// 人物マスク (8 bit、width×height) をテクスチャに上げる
    public unsafe void UploadMask(byte[] mask, int width, int height)
    {
        if (maskTex == null || maskW != width || maskH != height)
        {
            maskSrv?.Dispose(); maskTex?.Dispose();
            maskTex = Device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
                Format = Format.R8_UNorm, SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
            });
            maskSrv = Device.CreateShaderResourceView(maskTex);
            maskW = width; maskH = height;
        }
        fixed (byte* p = mask)
            Context.UpdateSubresource(maskTex, 0, null, (IntPtr)p, (uint)width, 0);
        hasMask = true;
    }

    /// マスクを捨てる (モデルを読み込み直している間は人物を出さない)
    public void ClearMask() => hasMask = false;

    /// キャンバスを合成する (奥から: 透明 (背景映像があれば黒と背景映像) → ホワイトボードの板 → 人物 → 重ねる画像 (キーボード・手書きの線・指し棒) の順)。
    /// 背景映像は、切らずに全部入るように縮めて真ん中に置く (比率が違うときの余りは黒)。
    /// 人物は personRect (x, y, 幅, 高さ) に置く。カメラのコマかマスクがまだないか、showPerson が false なら人物なし。
    /// board は板の濃さ (0 なら出さない)。zoom は背景の拡大 (8 章「拡大」。背景だけを大きくし、虫めがねは板と人物のあいだに重ねる)
    public void Compose(int canvasW, int canvasH, Vector4 personRect, bool mirror, bool showPerson, float gain,
        float board, IReadOnlyList<(GpuImage Image, Vector4 Rect)> layers, GpuImage? background = null, ZoomState? zoom = null)
    {
        EnsureCanvas(canvasW, canvasH);
        Context.ClearRenderTargetView(canvasRtv!, background?.Srv != null ? new Color4(0, 0, 0, 1) : new Color4(0, 0, 0, 0));
        Context.OMSetRenderTargets(canvasRtv!);
        Context.RSSetViewport(new Viewport(0, 0, canvasW, canvasH));
        Context.OMSetBlendState(blendOver);
        Vector4? lensRect = null;
        if (background?.Srv != null && FitBackground(canvasW, canvasH, background.Width, background.Height) is { } fitted)
        {
            // 拡大: 中心 c の点は動かさずに、まわりを z 倍にする (p' = c + (p − c) × z)
            var rect = fitted;
            if (zoom is { } z && (z.Scale > 1.001f || z.Lens))
            {
                var zoomed = new Vector4(z.CenterX + (fitted.X - z.CenterX) * z.Scale, z.CenterY + (fitted.Y - z.CenterY) * z.Scale,
                    fitted.Z * z.Scale, fitted.W * z.Scale);
                if (z.Lens) lensRect = zoomed;
                else rect = zoomed;
            }
            Draw(psOpaque, background.Srv, new ShaderParams { Rect = rect });
        }
        if (board > 0) Draw(psFill, null, new ShaderParams { P1 = new Vector4(board, board, board, board) });
        // 虫めがね: 板より手前 (中は板で薄くしない)、人物より奥
        if (lensRect is { } lr && zoom is { } lz && lz.LensAppear > 0.01f)
        {
            // 丸は直径、四角は高さが「虫めがねの大きさ」。四角の横幅は、合成した映像と同じ縦横比にする
            var (hw, hh) = LensHalf(canvasW, canvasH, lz.LensShape, lz.LensSize);
            DrawLens(background!.Srv!, lr, lz.CenterX, lz.CenterY, lz.LensShape, hw, hh, lz.LensAppear);
        }
        Context.PSSetShaderResource(1, hasMask ? maskSrv! : null!);
        Draw(psComposite, cameraSrv, new ShaderParams
        {
            Rect = personRect,
            P0 = new Vector4(gain, hasMask ? 1 : 0, mirror ? 1 : 0, showPerson && cameraSrv != null ? 1 : 0),
        });
        Context.PSSetShaderResource(1, null!);
        foreach (var (image, rect) in layers) Draw(psImage, image.Srv, new ShaderParams { Rect = rect });
        Context.OMSetBlendState(null);
        Context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
    }

    /// 背景映像を置く場所 (切らずに全部入るように縮めて真ん中に置く。x, y, 幅, 高さ)。大きさが 0 なら null
    public static Vector4? FitBackground(int canvasW, int canvasH, int bgW, int bgH)
    {
        if (bgW <= 0 || bgH <= 0) return null;
        float sc = Math.Min((float)canvasW / bgW, (float)canvasH / bgH);
        float bw = bgW * sc, bh = bgH * sc;
        return new Vector4((canvasW - bw) / 2, (canvasH - bh) / 2, bw, bh);
    }

    /// 虫めがねの横と縦の半分の長さ (画素)。丸は直径、四角は高さが「虫めがねの大きさ」(高さ h に対する割合)。
    /// 四角の横幅は、w × h と同じ縦横比にする
    public static (float HalfW, float HalfH) LensHalf(int w, int h, int shape, float size)
    {
        float hh = MathF.Round(h * size / 2);
        return (shape == ZoomState.Rectangle ? MathF.Round(hh * w / h) : hh, hh);
    }

    /// 虫めがねを描く (描き込み先とブレンドは呼ぶ側で決める)。zoomed は拡大した背景を置く四角。
    /// 輪の太さと影は、丸の半径・四角の高さの半分で決める
    void DrawLens(ID3D11ShaderResourceView srv, Vector4 zoomed, float cx, float cy, int shape, float hw, float hh, float appear)
    {
        float b = Math.Min(hw, hh);
        float ring = Math.Max(3, b * 0.035f);
        Draw(psLens, srv, new ShaderParams
        {
            Rect = zoomed,
            P0 = new Vector4(cx, cy, hw, appear),
            P1 = new Vector4(ring, Math.Max(1, ring * 0.3f), b * 0.08f, b * 0.03f),
            P2 = new Vector4(hh, shape == ZoomState.Rectangle ? 1 : 0, 0, 0),
        });
    }

    /// 画面に重ねる虫めがね (8 章「この PC の画面にも出す」): target 全体を透明にし、source (取り込んだ画面を target と同じ大きさにしたもの) を
    /// (cx, cy) のまわりで scale 倍にして、虫めがねの中に出す
    public void DrawScreenLens(ID3D11RenderTargetView target, int w, int h, ID3D11ShaderResourceView source,
        float cx, float cy, float scale, int shape, float hw, float hh, float appear)
    {
        Context.ClearRenderTargetView(target, new Color4(0, 0, 0, 0));
        Context.OMSetRenderTargets(target);
        Context.RSSetViewport(new Viewport(0, 0, w, h));
        if (appear > 0.01f && hw > 1 && hh > 1)
            DrawLens(source, new Vector4(cx * (1 - scale), cy * (1 - scale), w * scale, h * scale), cx, cy, shape, hw, hh, appear);
        Context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
    }

    /// 画面に重ねる枠 (「全体」のときに、全画面出力に映っている範囲を示す): target 全体を透明にし、area の内側に沿って
    /// 白い線 (white の太さ) と、そのすぐ内側の細い黒っぽい線 (dark の太さ) を描く
    public void DrawScreenFrame(ID3D11RenderTargetView target, int w, int h, Vector4 area, float white, float dark, float appear)
    {
        Context.ClearRenderTargetView(target, new Color4(0, 0, 0, 0));
        Context.OMSetRenderTargets(target);
        Context.RSSetViewport(new Viewport(0, 0, w, h));
        if (appear > 0.01f && area.Z > 4 && area.W > 4)
            Draw(psFrame, null, new ShaderParams { Rect = area, P0 = new Vector4(white, dark, appear, 0) });
        Context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
    }

    /// 背景の画像を、target 全体に不透明で写す (大きさが違えば伸ばす)
    public void CopyOpaque(ID3D11RenderTargetView target, int w, int h, GpuImage image)
    {
        if (image.Srv == null) return;
        Context.OMSetRenderTargets(target);
        Context.RSSetViewport(new Viewport(0, 0, w, h));
        Draw(psOpaque, image.Srv, new ShaderParams { Rect = new Vector4(0, 0, w, h) });
        Context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
    }

    /// 画像 (プリマルチプライドα) を target の上に重ねる
    public void DrawImages(ID3D11RenderTargetView target, int targetW, int targetH, IReadOnlyList<(GpuImage Image, Vector4 Rect)> images)
    {
        Context.OMSetRenderTargets(target);
        Context.RSSetViewport(new Viewport(0, 0, targetW, targetH));
        Context.OMSetBlendState(blendOver);
        foreach (var (image, rect) in images) Draw(psImage, image.Srv, new ShaderParams { Rect = rect });
        Context.OMSetBlendState(null);
        Context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
    }

    /// target 全体を透明にして、人物を personRect に描く
    public void DrawPerson(ID3D11RenderTargetView target, int targetW, int targetH, Vector4 personRect, bool mirror, bool showPerson, float gain)
    {
        Context.OMSetRenderTargets(target);
        Context.RSSetViewport(new Viewport(0, 0, targetW, targetH));
        Context.PSSetShaderResource(1, hasMask ? maskSrv! : null!);
        Draw(psComposite, cameraSrv, new ShaderParams
        {
            Rect = personRect,
            P0 = new Vector4(gain, hasMask ? 1 : 0, mirror ? 1 : 0, showPerson && cameraSrv != null ? 1 : 0),
        });
        Context.PSSetShaderResource(1, null!);
        Context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
    }

    /// source を target (同じ大きさ) に写す。flip なら上下反転、straightAlpha ならプリマルチプライドからストレートαに直す
    public void CopyForSpout(ID3D11RenderTargetView target, int width, int height, ID3D11ShaderResourceView source, bool flip, bool straightAlpha)
    {
        Context.OMSetRenderTargets(target);
        Context.RSSetViewport(new Viewport(0, 0, width, height));
        Draw(psSpout, source, new ShaderParams { Rect = new Vector4(0, 0, width, height), P0 = new Vector4(flip ? 1 : 0, straightAlpha ? 1 : 0, 0, 0) });
        Context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
    }

    /// キャンバスを target に、縦横比を保って描く
    public void Present(ID3D11RenderTargetView target, int targetW, int targetH, bool checkerboard)
    {
        if (CanvasSrv == null) return;
        double scale = Math.Min((double)targetW / CanvasWidth, (double)targetH / CanvasHeight);
        float w = (float)(CanvasWidth * scale), h = (float)(CanvasHeight * scale);
        Context.OMSetRenderTargets(target);
        Context.RSSetViewport(new Viewport(0, 0, targetW, targetH));
        Draw(psPresent, CanvasSrv, new ShaderParams
        {
            Rect = new Vector4((targetW - w) / 2, (targetH - h) / 2, w, h),
            P0 = new Vector4(16, checkerboard ? 1 : 0, 0, 0),
        });
        Context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
    }

    void Draw(ID3D11PixelShader ps, ID3D11ShaderResourceView? srv, ShaderParams p)
    {
        Context.UpdateSubresource(in p, paramsBuffer);
        Context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        Context.VSSetShader(vs);
        Context.PSSetShader(ps);
        Context.PSSetConstantBuffer(0, paramsBuffer);
        Context.PSSetSampler(0, sampler);
        Context.PSSetShaderResource(0, srv!);
        Context.Draw(3, 0);
        Context.PSSetShaderResource(0, null!);
    }

    void EnsureCanvas(int w, int h)
    {
        if (canvasTex != null && CanvasWidth == w && CanvasHeight == h) return;
        CanvasSrv?.Dispose(); canvasRtv?.Dispose(); canvasTex?.Dispose();
        canvasTex = Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)w, Height = (uint)h, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
        });
        canvasRtv = Device.CreateRenderTargetView(canvasTex);
        CanvasSrv = Device.CreateShaderResourceView(canvasTex);
        CanvasWidth = w; CanvasHeight = h;
    }

    public void Dispose()
    {
        CanvasSrv?.Dispose(); canvasRtv?.Dispose(); canvasTex?.Dispose();
        cameraSrv?.Dispose(); cameraTex?.Dispose();
        maskSrv?.Dispose(); maskTex?.Dispose();
        paramsBuffer.Dispose(); sampler.Dispose(); blendOver.Dispose();
        psFrame.Dispose(); psLens.Dispose(); psSpout.Dispose(); psOpaque.Dispose(); psImage.Dispose(); psFill.Dispose(); psPresent.Dispose(); psComposite.Dispose(); vs.Dispose();
        Context.Dispose(); Device.Dispose();
    }
}

/// 描き込めるテクスチャ (BGRA)
public sealed class GpuTarget : IDisposable
{
    ID3D11Texture2D? texture;
    public ID3D11Texture2D? Texture => texture;
    public ID3D11RenderTargetView? Rtv { get; private set; }
    public ID3D11ShaderResourceView? Srv { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    public void Ensure(Gpu gpu, int width, int height)
    {
        if (texture != null && Width == width && Height == height) return;
        Dispose();
        texture = gpu.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource | BindFlags.RenderTarget,
        });
        Rtv = gpu.Device.CreateRenderTargetView(texture);
        Srv = gpu.Device.CreateShaderResourceView(texture);
        Width = width; Height = height;
    }

    public void Dispose()
    {
        Srv?.Dispose(); Rtv?.Dispose(); texture?.Dispose();
        Srv = null; Rtv = null; texture = null;
    }
}

/// 合成に重ねる画像 (BGRA、プリマルチプライドα) のテクスチャ
public sealed class GpuImage : IDisposable
{
    ID3D11Texture2D? texture;
    public ID3D11ShaderResourceView? Srv { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }

    void Ensure(Gpu gpu, int width, int height)
    {
        if (texture != null && Width == width && Height == height) return;
        Srv?.Dispose(); texture?.Dispose();
        texture = gpu.Device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.ShaderResource,
        });
        Srv = gpu.Device.CreateShaderResourceView(texture);
        Width = width; Height = height;
    }

    public unsafe void Update(Gpu gpu, byte[] pixels, int width, int height)
    {
        Ensure(gpu, width, height);
        fixed (byte* p = pixels)
            gpu.Context.UpdateSubresource(texture, 0, null, (IntPtr)p, (uint)(width * 4), 0);
    }

    /// GPU の上のテクスチャ (BGRA) の左上 width × height を写す (画面の取り込みのコマ)
    public void CopyFrom(Gpu gpu, ID3D11Texture2D source, int width, int height)
    {
        Ensure(gpu, width, height);
        gpu.Context.CopySubresourceRegion(texture!, 0, 0, 0, 0, source, 0, new Box(0, 0, 0, width, height, 1));
    }

    public void Dispose()
    {
        Srv?.Dispose(); texture?.Dispose();
        Srv = null; texture = null;
    }
}

/// ウィンドウ (HWND) に描くためのスワップチェーン。
/// transparent なら DirectComposition でウィンドウに付け、透明な部分から後ろが透けて見えるようにする (プリマルチプライドα)
public sealed class SwapChainTarget : IDisposable
{
    readonly Gpu gpu;
    readonly IDXGISwapChain1 swapChain;
    readonly IDCompositionDevice? dcomp;
    readonly IDCompositionTarget? dcompTarget;
    readonly IDCompositionVisual? dcompVisual;
    ID3D11RenderTargetView? rtv;
    public int Width { get; private set; }
    public int Height { get; private set; }

    public SwapChainTarget(Gpu gpu, IntPtr hwnd, int width, int height, bool transparent = false)
    {
        this.gpu = gpu;
        Width = Math.Max(1, width); Height = Math.Max(1, height);
        using var dxgiDevice = gpu.Device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();
        var desc = new SwapChainDescription1
        {
            Width = (uint)Width, Height = (uint)Height,
            Format = Format.B8G8R8A8_UNorm,
            BufferCount = 2,
            BufferUsage = Usage.RenderTargetOutput,
            SampleDescription = new SampleDescription(1, 0),
            SwapEffect = SwapEffect.FlipDiscard,
            Scaling = Scaling.Stretch,
            AlphaMode = transparent ? AlphaMode.Premultiplied : AlphaMode.Ignore,
        };
        if (transparent)
        {
            swapChain = factory.CreateSwapChainForComposition(gpu.Device, desc, null);
            dcomp = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
            dcomp.CreateTargetForHwnd(hwnd, true, out dcompTarget).CheckError();
            dcomp.CreateVisual(out dcompVisual).CheckError();
            dcompVisual!.SetContent(swapChain).CheckError();
            dcompTarget!.SetRoot(dcompVisual).CheckError();
            dcomp.Commit().CheckError();
        }
        else
        {
            swapChain = factory.CreateSwapChainForHwnd(gpu.Device, hwnd, desc);
            factory.MakeWindowAssociation(hwnd, WindowAssociationFlags.IgnoreAltEnter);
        }
        CreateRtv();
    }

    void CreateRtv()
    {
        using var back = swapChain.GetBuffer<ID3D11Texture2D>(0);
        rtv = gpu.Device.CreateRenderTargetView(back);
    }

    public void Resize(int width, int height)
    {
        width = Math.Max(1, width); height = Math.Max(1, height);
        if (width == Width && height == Height) return;
        gpu.Context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
        rtv?.Dispose(); rtv = null;
        gpu.Context.Flush();
        swapChain.ResizeBuffers(2, (uint)width, (uint)height, Format.B8G8R8A8_UNorm, SwapChainFlags.None).CheckError();
        Width = width; Height = height;
        CreateRtv();
    }

    /// キャンバスを描いて画面に出す
    public void Present(bool checkerboard)
    {
        if (rtv == null) return;
        gpu.Present(rtv, Width, Height, checkerboard);
        swapChain.Present(0, PresentFlags.None);
    }

    /// target 全体を透明にして人物だけを描き、画面に出す (ワイプ)
    public void PresentPerson(Vector4 personRect, bool mirror, bool showPerson, float gain)
    {
        if (rtv == null) return;
        gpu.DrawPerson(rtv, Width, Height, personRect, mirror, showPerson, gain);
        swapChain.Present(0, PresentFlags.None);
    }

    public void Dispose()
    {
        rtv?.Dispose();
        dcompVisual?.Dispose();
        dcompTarget?.Dispose();
        dcomp?.Dispose();
        swapChain.Dispose();
    }
}
