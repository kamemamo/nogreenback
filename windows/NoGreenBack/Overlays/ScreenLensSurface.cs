// 背景にしている画面にも拡大のようすを出す (SPEC.md 8 章「拡大」の「この PC の画面にも出す」。Mac 版の Sources/ScreenLens.swift)
// - 背景にしている画面を覆う、透明でクリックを通す最前面のウィンドウに、DirectComposition で絵を置く
// - 虫めがねのとき: 全画面出力と同じ形の虫めがねを、マウスの所に出す (マウスがほかの画面にあるときは、全画面出力の中心と同じ所)。
//   中身は、取り込んだ画面を同じ倍率で大きくしたもの。「全体」のときは、全画面出力に映っている範囲を枠で示す
// - 専用のスレッドで、画面の合成 (DWM) の 1 回ごとにマウスの位置を読んで描き直す (マウスにぴったり付いていくように)
// - 取り込んだ画面は、Pipeline が合成のたびに共有テクスチャに写して渡す (鍵 1 を取れたら、こちらのテクスチャに写して鍵 0 に戻す)
// - このウィンドウは画面の取り込みからいつも外す (背景・録画・全画面出力に映さない。合わせ鏡にもならない)

using System.Numerics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using NoGreenBack.Video;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;

namespace NoGreenBack.Overlays;

/// 画面に重ねる絵 (1 回分)。座標はその画面の左上を原点にした画素。
/// Lens なら虫めがね (CenterX, CenterY はマウスがほかの画面にあるときの中心。HalfW, HalfH は出てきたあとの大きさ)、
/// でなければ Area の四角を囲む枠
public sealed record ScreenLensState(DisplayInfo Display, bool Lens, float Scale, int Shape, float HalfW, float HalfH,
    float CenterX, float CenterY, Vector4 Area, float Appear);

public sealed partial class ScreenLensSurface : IDisposable
{
    readonly Dispatcher ui;
    readonly Pipeline video;
    readonly SurfaceWindow window;
    readonly object gate = new();
    readonly AutoResetEvent wake = new(false);
    Thread? thread;
    volatile bool quit;

    ScreenLensState? state;        // UI のスレッドで書き、描くスレッドで読む (gate で守る)
    DisplayInfo? placedOn;         // ウィンドウを置いている画面 (UI のスレッド)

    public IntPtr Hwnd => window.Hwnd;

    public ScreenLensSurface(Pipeline video)
    {
        this.video = video;
        ui = Dispatcher.CurrentDispatcher;
        window = new SurfaceWindow("NoGreenBack Screen Lens",
            SurfaceWindow.WS_EX_LAYERED | SurfaceWindow.WS_EX_TRANSPARENT | SurfaceWindow.WS_EX_TOPMOST
            | SurfaceWindow.WS_EX_NOACTIVATE | SurfaceWindow.WS_EX_TOOLWINDOW | SurfaceWindow.WS_EX_NOREDIRECTIONBITMAP,
            0, 0, 1, 1);
        // 画面の取り込みから外す (背景にしている画面の上に出すので、外さないと虫めがねが背景に写り込む)
        SetWindowDisplayAffinity(window.Hwnd, 0x11 /* WDA_EXCLUDEFROMCAPTURE */);
    }

    /// 出す絵を変える (null なら隠す)。UI のスレッドから 1 秒に 60 回呼ぶ
    public void Update(ScreenLensState? next)
    {
        if (next == null)
        {
            bool had;
            lock (gate) { had = state != null; state = null; }
            if (had) { window.Hide(); placedOn = null; wake.Set(); }
            return;
        }
        var d = next.Display;
        if (placedOn != d)
        {
            placedOn = d;
            window.Place(d.Left, d.Top, d.Width, d.Height);
        }
        bool wasHidden;
        lock (gate) { wasHidden = state == null; state = next; }
        if (wasHidden)
        {
            window.Show(activate: false);
            window.BringToTop();
            if (thread == null)
            {
                thread = new Thread(Run) { IsBackground = true, Name = "NoGreenBack Screen Lens", Priority = ThreadPriority.AboveNormal };
                thread.Start();
            }
            wake.Set();
        }
    }

    // ── 描くスレッド ──

    Gpu? gpu;
    IDCompositionDevice? dcomp;
    IDCompositionTarget? target;
    IDCompositionVisual? visual;
    IDXGISwapChain1? swapChain;
    ID3D11RenderTargetView? backRtv;
    ID3D11Texture2D? shared;            // Pipeline が取り込んだ画面を写す (鍵付き)
    IDXGIKeyedMutex? sharedMutex;
    ID3D11Texture2D? local;             // 受け取った画面 (描くときに使う)
    ID3D11ShaderResourceView? localSrv;
    int width, height;
    bool hasContent;
    float lineScale = 1;                // 画面の拡大率 (枠の線の太さを pt から画素にする)

    void Run()
    {
        try
        {
            gpu = new Gpu();
            using (var dxgi = gpu.Device.QueryInterface<IDXGIDevice>())
                dcomp = DComp.DCompositionCreateDevice<IDCompositionDevice>(dxgi);
            dcomp.CreateTargetForHwnd(window.Hwnd, true, out target).CheckError();
            dcomp.CreateVisual(out visual).CheckError();
            target!.SetRoot(visual).CheckError();
            dcomp.Commit().CheckError();

            DisplayInfo? setUpFor = null;
            ScreenLensState? drawn = null;
            float lastX = float.NaN, lastY = float.NaN;
            while (!quit)
            {
                ScreenLensState? st;
                lock (gate) st = state;
                if (st == null)
                {
                    // 隠した: 絵を外し、取り込んだ画面を受け取るのもやめる
                    if (setUpFor != null) { ReleaseSurfaces(); setUpFor = null; }
                    drawn = null;
                    wake.WaitOne();
                    continue;
                }
                if (setUpFor != st.Display)
                {
                    ReleaseSurfaces();
                    SetUp(st.Display);
                    setUpFor = st.Display;
                    drawn = null;
                }

                // 画面の合成の 1 回を待つ
                if (DCompositionWaitForCompositorClock(0, IntPtr.Zero, 100) == 0xFFFFFFFF) DwmFlush();

                // 新しく取り込んだ画面があれば受け取る
                bool fresh = false;
                if (sharedMutex != null && KeyedMutex.Acquire(sharedMutex, 1, 0))
                {
                    gpu.Context.CopyResource(local!, shared!);
                    KeyedMutex.Release(sharedMutex, 0);
                    hasContent = fresh = true;
                }

                // 虫めがねは、マウスがこの画面にあればマウスにぴったり合わせる (なめらかに寄せる動きは入れない)
                float cx = st.CenterX, cy = st.CenterY;
                var d = st.Display;
                if (GetCursorPos(out var m) && m.X >= d.Left && m.X < d.Left + d.Width && m.Y >= d.Top && m.Y < d.Top + d.Height)
                {
                    cx = m.X - d.Left + 0.5f;
                    cy = m.Y - d.Top + 0.5f;
                }
                // 取り込んだ画面も、絵も、マウスの位置も変わっていなければ描き直さない
                if (!fresh && drawn != null && Same(st, drawn) && cx == lastX && cy == lastY) continue;
                drawn = st; lastX = cx; lastY = cy;

                if (st.Lens)
                    gpu.DrawScreenLens(backRtv!, width, height, localSrv!, cx, cy, st.Scale, st.Shape, st.HalfW, st.HalfH,
                        hasContent ? st.Appear : 0);   // 取り込んだ画面がまだ届いていなければ、何も出さない
                else
                {
                    // 白い線 3 pt と、そのすぐ内側の細い黒っぽい線 1 pt
                    float white = MathF.Round(3 * lineScale), dark = Math.Max(1, MathF.Round(lineScale));
                    gpu.DrawScreenFrame(backRtv!, width, height, st.Area, white, dark, st.Appear);
                }
                swapChain!.Present(0, PresentFlags.None);
            }
        }
        catch (Exception e) { Log.Write($"画面に虫めがねを出せません: {e}"); }
        finally
        {
            ReleaseSurfaces();
            visual?.Dispose(); target?.Dispose(); dcomp?.Dispose();
            gpu?.Dispose();
        }
    }

    /// 描く絵が同じか (虫めがねのときの中心は、マウスの位置で決まることが多いので、比べるのは描いた中心 (lastX, lastY) の方)
    static bool Same(ScreenLensState a, ScreenLensState b) =>
        a.Lens == b.Lens && a.Display == b.Display && a.Scale == b.Scale && a.Shape == b.Shape && a.HalfW == b.HalfW && a.HalfH == b.HalfH
        && a.Appear == b.Appear && a.Area == b.Area;

    /// 画面 d の大きさで、スワップチェーンと、取り込んだ画面を受け取るテクスチャを作り、Pipeline に渡す
    void SetUp(DisplayInfo d)
    {
        width = Math.Max(1, d.Width); height = Math.Max(1, d.Height);
        lineScale = DpiScale(d);
        var dev = gpu!.Device;
        using (var dxgi = dev.QueryInterface<IDXGIDevice>())
        using (var adapter = dxgi.GetAdapter())
        using (var factory = adapter.GetParent<IDXGIFactory2>())
        {
            swapChain = factory.CreateSwapChainForComposition(dev, new SwapChainDescription1
            {
                Width = (uint)width, Height = (uint)height, Format = Format.B8G8R8A8_UNorm, BufferCount = 2,
                BufferUsage = Usage.RenderTargetOutput, SampleDescription = new SampleDescription(1, 0),
                SwapEffect = SwapEffect.FlipDiscard, Scaling = Scaling.Stretch, AlphaMode = AlphaMode.Premultiplied,
            }, null);
        }
        using (var back = swapChain.GetBuffer<ID3D11Texture2D>(0)) backRtv = dev.CreateRenderTargetView(back);
        // 最初は透明にしておく
        gpu.DrawScreenFrame(backRtv, width, height, default, 0, 0, 0);
        swapChain.Present(0, PresentFlags.None);
        visual!.SetContent(swapChain).CheckError();
        dcomp!.Commit().CheckError();

        var desc = new Texture2DDescription
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm, SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default, BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
            MiscFlags = ResourceOptionFlags.SharedKeyedMutex,
        };
        shared = dev.CreateTexture2D(desc);
        sharedMutex = shared.QueryInterface<IDXGIKeyedMutex>();
        desc.MiscFlags = ResourceOptionFlags.None;
        desc.BindFlags = BindFlags.ShaderResource;
        local = dev.CreateTexture2D(desc);
        localSrv = dev.CreateShaderResourceView(local);
        hasContent = false;
        IntPtr handle;
        using (var res = shared.QueryInterface<IDXGIResource>()) handle = res.SharedHandle;
        video.SetScreenLensTarget(handle, width, height);
    }

    void ReleaseSurfaces()
    {
        video.SetScreenLensTarget(IntPtr.Zero, 0, 0);   // 先に Pipeline に手放してもらう
        if (visual != null && swapChain != null) { visual.SetContent(null!); dcomp?.Commit(); }
        backRtv?.Dispose(); backRtv = null;
        swapChain?.Dispose(); swapChain = null;
        localSrv?.Dispose(); localSrv = null;
        local?.Dispose(); local = null;
        sharedMutex?.Dispose(); sharedMutex = null;
        shared?.Dispose(); shared = null;
        hasContent = false;
    }

    /// 画面の拡大率 (96 dpi を 1 とする)
    static float DpiScale(DisplayInfo d)
    {
        try
        {
            var mon = MonitorFromPoint(new POINT { X = d.Left + d.Width / 2, Y = d.Top + d.Height / 2 }, 2 /* MONITOR_DEFAULTTONEAREST */);
            if (GetDpiForMonitor(mon, 0 /* MDT_EFFECTIVE_DPI */, out uint dx, out _) == 0 && dx > 0) return dx / 96f;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        return 1;
    }

    public void Dispose()
    {
        quit = true;
        lock (gate) state = null;
        wake.Set();
        thread?.Join(1000);
        window.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out POINT point);

    [LibraryImport("user32.dll")]
    private static partial IntPtr MonitorFromPoint(POINT pt, uint flags);

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmFlush();

    /// 画面の合成の 1 回を待つ (Windows 11)。待てないときは 0xFFFFFFFF
    [LibraryImport("dcomp.dll")]
    private static partial uint DCompositionWaitForCompositorClock(uint count, IntPtr handles, uint timeoutMs);
}
