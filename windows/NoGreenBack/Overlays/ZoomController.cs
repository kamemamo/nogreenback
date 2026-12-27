// 背景の拡大 (SPEC.md 8 章「拡大」)
// 背景映像のマウスのまわりを大きくする。大きくするのは背景だけで、合成は Video.Gpu が行う (ここは倍率と中心を決めるだけ)。
// UI のスレッドで動く。拡大している間 (と戻っている途中) だけ 60 回/秒のタイマーで、倍率を目標になめらかに近づけ、中心をマウスについていかせる。
//
// ホイール: 修飾キー (ショートカットと同じ組み合わせ) を押しながら回すと倍率を変える。全画面出力の上ではホイールだけでよい。
// ほかのアプリを操作中でも効くよう、低レベルのマウスフック (WH_MOUSE_LL) で見る。フックは専用のスレッドに置く
// (UI のスレッドが忙しいときに、マウスの動きが遅れないように)。拡大に使ったホイールは、ほかのアプリには渡さない。
// プレビューを押す: 拡大している間、押した所を拡大の場所にする (キャプチャー機器など、マウスで直接指せない背景のため)。
// Esc: 拡大している間だけ HotKeys が登録する (ほかのアプリを操作中でも効く)。

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using NoGreenBack.Video;

namespace NoGreenBack.Overlays;

public sealed partial class ZoomController : IDisposable
{
    readonly AppModel model;
    readonly DispatcherTimer timer;
    readonly WheelHook wheelHook;
    readonly ScreenLensSurface screenLens;

    /// 背景にしている画面に重ねる虫めがねのウィンドウ (重なり順のため)
    public IntPtr ScreenLensHwnd => screenLens.Hwnd;

    /// 目指す倍率 (ホイールで変わる) と、いまの倍率 (目指す倍率になめらかに近づける)
    float target = 1, scale = 1;
    /// 虫めがねの出てくる途中の濃さ (拡大している間は 1 に、やめたら 0 になめらかに近づける)
    float appear;
    /// 拡大の中心 (合成した映像の座標)。マウスになめらかについていく
    Point? center;
    /// プレビューを押して選んだ拡大の場所 (合成した映像の座標)。離しても、その場所に残す
    Point? pressed;
    /// プレビューの映像の上で押し始めたか (黒い余白で押し始めたときは、動かしても何もしない)
    bool pressing;
    /// 「全体」でプレビューを押している間の、直前のマウスの位置と、もう動かし始めたか
    (Point Last, bool Moved)? grab;
    /// ホイールで拡大を始めたときの倍率 (「拡大の倍率」の代わりに使う)
    float? startScale;

    public ZoomController(AppModel model)
    {
        this.model = model;
        timer = new DispatcherTimer(TimeSpan.FromMilliseconds(1000.0 / 60), DispatcherPriority.Input, (_, _) => Tick(), Dispatcher.CurrentDispatcher);
        screenLens = new ScreenLensSurface(model.Video);

        var dispatcher = Dispatcher.CurrentDispatcher;
        wheelHook = new WheelHook(delta => dispatcher.BeginInvoke(() => Wheel(delta)));
        wheelHook.Modifiers = model.Settings.HotKeyModifiers;

        model.State.PropertyChanged += OnChanged;
        model.Settings.PropertyChanged += OnChanged;
        model.Outputs.Changed += UpdateFullRect;
        model.Displays.Changed += _ => UpdateFullRect();
        UpdateFullRect();
    }

    void OnChanged(object? sender, PropertyChangedEventArgs e)
    {
        var s = model.Settings;
        switch (e.PropertyName)
        {
            case nameof(AppState.ZoomOn):
                if (model.State.ZoomOn)
                {
                    if (scale <= 1.001f) center = pressed = null;   // 前の中心から動かずに、今のマウスの所から寄る
                    target = startScale ?? (float)s.ZoomLevel;
                }
                else target = 1;
                startScale = null;
                Start();
                break;
            case nameof(Settings.ZoomLevel):
                if (model.State.ZoomOn) { target = (float)s.ZoomLevel; Start(); }
                break;
            case nameof(Settings.ZoomShape) or nameof(Settings.LensSize):
                if (model.State.ZoomOn) Start();
                break;
            case nameof(Settings.ZoomOnScreen):
                if (timer.IsEnabled) Tick();
                break;
            case nameof(Settings.HotKeyModifiers):
                wheelHook.Modifiers = s.HotKeyModifiers;
                break;
        }
    }

    /// 全画面出力の画面 (ホイールだけで倍率を変えられる所) をフックに教える
    void UpdateFullRect()
    {
        var d = model.Outputs.FullDisplay;
        wheelHook.FullRect = d == null ? null : new Int32Rect(d.Left, d.Top, d.Width, d.Height);
    }

    void Start()
    {
        if (!timer.IsEnabled) timer.Start();
        Tick();
    }

    /// 1 秒に 60 回: 倍率を目指す倍率に近づけ、中心をマウスについていかせる
    void Tick()
    {
        bool on = model.State.ZoomOn;
        scale += (target - scale) * 0.2f;
        if (Math.Abs(target - scale) < 0.002f) scale = target;
        float appearTarget = on ? 1 : 0;
        appear += (appearTarget - appear) * 0.2f;
        if (Math.Abs(appearTarget - appear) < 0.01f) appear = appearTarget;
        if (!on && scale <= 1.001f && appear <= 0)
        {
            // 戻り終わった
            scale = 1;
            timer.Stop();
            model.Video.Zoom = null;
            screenLens.Update(null);
            return;
        }
        if (model.Video.BackgroundFrame is not { } frame)   // 背景がない
        {
            model.Video.Zoom = null;
            screenLens.Update(null);
            return;
        }
        if (MouseCenter(frame) is { } p)
            center = center is { } c ? new Point(c.X + (p.X - c.X) * 0.35, c.Y + (p.Y - c.Y) * 0.35) : p;
        var cc = center ?? new Point(frame.X + frame.Width / 2, frame.Y + frame.Height / 2);
        var s = model.Settings;
        var z = new ZoomState(scale, (float)cc.X, (float)cc.Y, s.ZoomShape, (float)s.LensSize, appear);
        model.Video.Zoom = z;
        screenLens.Update(ScreenLens(z, frame));
    }

    /// 背景にしている画面に重ねる絵 (8 章「この PC の画面にも出す」)。
    /// 背景がこの PC の画面でないとき・全画面出力がその画面に出ているとき・「この PC の画面にも出す」を切ったときは null (出さない)
    ScreenLensState? ScreenLens(ZoomState z, BackgroundFrame frame)
    {
        if (!model.Settings.ZoomOnScreen || model.Video.Canvas is not { } canvas || frame.Width <= 0 || frame.Height <= 0) return null;
        if (model.Displays.Find(model.Video.Background.ScreenName) is not { } d) return null;
        if (model.Outputs.FullDisplay?.Name == d.Name) return null;
        // 合成した映像の座標 → その画面の画素 (背景の場所に、画面全体をそのまま縮めて置いている)
        double kx = d.Width / frame.Width, ky = d.Height / frame.Height;
        if (z.Lens)
        {
            // 大きさは全画面出力の虫めがねと同じ (背景のうち同じ範囲を囲む)
            var (hw, hh) = Gpu.LensHalf(canvas.Width, canvas.Height, z.LensShape, z.LensSize);
            return new ScreenLensState(d, true, z.Scale, z.LensShape, (float)Math.Round(hw * ky), (float)Math.Round(hh * ky),
                (float)((z.CenterX - frame.X) * kx), (float)((z.CenterY - frame.Y) * ky), default, z.LensAppear);
        }
        // 全体: 拡大したあとの映像に入る範囲 (中心 c のまわりを z 倍すると、映像の 1/z の広さが見える) を、背景の場所で切る
        if (z.Scale <= 1.01f) return null;
        double s = z.Scale;
        var seen = new Rect(z.CenterX - z.CenterX / s, z.CenterY - z.CenterY / s, canvas.Width / s, canvas.Height / s);
        seen.Intersect(new Rect(frame.X, frame.Y, frame.Width, frame.Height));
        if (seen.IsEmpty) return null;
        var area = new System.Numerics.Vector4((float)((seen.X - frame.X) * kx), (float)((seen.Y - frame.Y) * ky),
            (float)(seen.Width * kx), (float)(seen.Height * ky));
        return new ScreenLensState(d, false, z.Scale, 0, 0, 0, 0, 0, area, z.LensAppear);
    }

    /// 拡大している間に、操作ウィンドウのプレビューを押して拡大の場所を動かす (m と size はプレビューの画素)。
    /// 虫めがね: 押した所・動かした先に虫めがねが来る。
    /// 全体: 押したまま動かすと、絵をつかんだように、動かした向きに背景が動く。動かさずに離すと、押した所を拡大する
    public void PreviewPressed(HostPress press, Point m, Size size)
    {
        if (press == HostPress.Cancel || model.Video.Canvas is not { } canvas || CanvasFromFitted(m, size, canvas) is not { } p)
        {
            pressing = false;
            grab = null;
            return;
        }
        if (press == HostPress.Down) pressing = p.X >= 0 && p.Y >= 0 && p.X < canvas.Width && p.Y < canvas.Height;
        if (!pressing) return;
        if (press == HostPress.Up) pressing = false;
        if (!model.State.ZoomOn || model.Video.BackgroundFrame is not { } frame) { grab = null; return; }

        if (model.Settings.IsLens)
        {
            grab = null;
            if (press != HostPress.Up) pressed = p;
            return;
        }
        switch (press)
        {
            case HostPress.Down:
                grab = (p, false);
                break;
            case HostPress.Drag when grab is { } g:
                var d = p - g.Last;
                // 手がわずかに動いただけなら、押しただけとみなす
                if (!g.Moved && d.Length <= 8) break;
                grab = (p, true);
                // 中心を c だけ動かすと、背景は c × (1 − 倍率) だけ動く。背景がマウスと同じだけ動くように、その逆を使う
                double k = Math.Max(target - 1, 0.1);
                var c = (g.Moved ? pressed : null) ?? center ?? new Point(frame.X + frame.Width / 2, frame.Y + frame.Height / 2);
                pressed = ClampTo(frame, c - d / k);
                break;
            case HostPress.Up:
                if (grab is { Moved: false }) pressed = p;
                grab = null;
                break;
        }
    }

    /// 映像を size に収まるように拡大・縮小して真ん中に出しているとき (プレビューと全画面出力)、
    /// その中の点 m を、合成した映像の座標に直す
    static Point? CanvasFromFitted(Point m, Size size, CanvasInfo canvas)
    {
        if (canvas.Width <= 0 || canvas.Height <= 0 || size.Width <= 0 || size.Height <= 0) return null;
        double sc = Math.Min(size.Width / canvas.Width, size.Height / canvas.Height);
        double tx = (size.Width - canvas.Width * sc) / 2, ty = (size.Height - canvas.Height * sc) / 2;
        return new Point((m.X - tx) / sc, (m.Y - ty) / sc);
    }

    static Point ClampTo(BackgroundFrame frame, Point p) =>
        new(Math.Clamp(p.X, frame.X, frame.X + frame.Width), Math.Clamp(p.Y, frame.Y, frame.Y + frame.Height));

    /// 拡大の中心にするマウスの位置 (合成した映像の座標)。
    /// マウスが全画面出力の画面か、背景にしている画面の上にあるときは、マウスの所。
    /// ほかの画面にあるときは、プレビューを押して選んだ場所 (選んでいなければ null = 中心を動かさない)
    Point? MouseCenter(BackgroundFrame frame)
    {
        if (!GetCursorPos(out var m)) return null;
        var d = model.Displays.All.FirstOrDefault(x => m.X >= x.Left && m.X < x.Left + x.Width && m.Y >= x.Top && m.Y < x.Top + x.Height);
        if (d == null) return null;
        Point p;
        if (model.Outputs.FullDisplay?.Name == d.Name)
        {
            // 全画面出力は、映像を画面に収まるように拡大して真ん中に出しているので、その逆をたどる (指し棒と同じ)
            if (model.Video.Canvas is not { } canvas
                || CanvasFromFitted(new Point(m.X - d.Left, m.Y - d.Top), new Size(d.Width, d.Height), canvas) is not { } c) return null;
            p = c;
            pressed = null;   // 次にほかの画面へ移ったとき、前に押した場所へ戻らないように
        }
        else if (model.Video.Background.ScreenName == d.Name && CanvasFromBackground(model.Video, d, m.X, m.Y, zoomed: false) is { } b)
        {
            p = b;
            pressed = null;
        }
        else if (pressed is { } chosen) p = chosen;
        else return null;
        // 背景の外 (比率が違うときの黒い余り) を中心にすると、拡大したときに黒い所が出るので、背景の中に収める
        return ClampTo(frame, p);
    }

    /// 背景にしている画面 d の上の点 (画面全体の座標) を、合成した映像の座標に直す
    /// (その画面全体を、背景を置いた場所にそのまま縮めて置いている)。背景がなければ null。
    /// zoomed なら、拡大しているときに、その点が映像の中で実際に見えている場所に直す
    /// (全体のときは拡大したあとの場所。虫めがねのときは、拡大したあとの場所が虫めがねの中に入る点だけ、その場所)
    public static Point? CanvasFromBackground(Pipeline video, DisplayInfo d, double mx, double my, bool zoomed)
    {
        if (video.BackgroundFrame is not { } frame || d.Width <= 0 || d.Height <= 0) return null;
        var p = new Point(frame.X + (mx - d.Left) / d.Width * frame.Width, frame.Y + (my - d.Top) / d.Height * frame.Height);
        if (!zoomed || video.Zoom is not { } z) return p;
        var q = new Point(z.CenterX + (p.X - z.CenterX) * z.Scale, z.CenterY + (p.Y - z.CenterY) * z.Scale);
        if (!z.Lens) return z.Scale > 1.001f ? q : p;
        // 虫めがねの大きさは、合成のときと同じ決め方 (出てくる途中は小さい)
        if (z.LensAppear <= 0.01f || video.Canvas is not { } canvas || canvas.Height <= 0) return p;
        double k = 0.8 + 0.2 * z.LensAppear;
        double hh = Math.Round(canvas.Height * z.LensSize / 2);
        double hw = z.LensShape == ZoomState.Rectangle ? Math.Round(hh * canvas.Width / canvas.Height) : hh;
        hh *= k; hw *= k;
        double dx = q.X - z.CenterX, dy = q.Y - z.CenterY;
        bool inside = z.LensShape == ZoomState.Rectangle ? Math.Abs(dx) <= hw && Math.Abs(dy) <= hh : dx * dx + dy * dy <= hw * hw;
        return inside ? q : p;
    }

    /// ホイールで倍率を変える (delta は Windows のホイールの量。1 目盛り 120、奥へ回すと正)。
    /// 1 目盛りで約 1.1 倍。拡大していないときに大きくする向きに回すと拡大を始め、1 倍近くまで戻すと拡大をやめる
    void Wheel(int delta)
    {
        bool on = model.State.ZoomOn;
        float next = Math.Clamp((on ? target : 1) * MathF.Exp(delta / 120f * 0.1f), 1, 8);
        if (next <= 1.02f)
        {
            if (on) model.State.ZoomOn = false;
        }
        else if (on)
        {
            target = next;
            Start();
        }
        else
        {
            startScale = next;
            model.State.ZoomOn = true;
        }
    }

    public void Dispose()
    {
        timer.Stop();
        wheelHook.Dispose();
        screenLens.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out POINT point);
}

/// ほかのアプリを操作中でも、拡大のためのホイールを受け取る低レベルのマウスフック (専用のスレッドで動かす)。
/// 修飾キー (Modifiers の組み合わせ) を全部押しているか、マウスが全画面出力の画面 (FullRect) の上にあるときのホイールだけを取り、
/// ほかのアプリには渡さない
sealed partial class WheelHook : IDisposable
{
    const int WH_MOUSE_LL = 14, WM_MOUSEWHEEL = 0x020A, WM_QUIT = 0x0012;

    readonly Action<int> onWheel;
    readonly HookProc proc;   // GC に回収されないように持っておく
    readonly Thread thread;
    uint threadId;
    readonly ManualResetEventSlim started = new();

    /// ショートカットの修飾キー (Settings.HotKeyModifiers: 0 Ctrl+Alt+Shift, 1 Ctrl+Alt+Win)
    public volatile int Modifiers;
    Int32Rect? fullRect;
    /// 全画面出力の画面 (なければ null)
    public Int32Rect? FullRect { get { lock (this) return fullRect; } set { lock (this) fullRect = value; } }

    public WheelHook(Action<int> onWheel)
    {
        this.onWheel = onWheel;
        proc = Proc;
        thread = new Thread(Run) { IsBackground = true, Name = "NoGreenBack wheel hook" };
        thread.Start();
        started.Wait(2000);
    }

    void Run()
    {
        threadId = GetCurrentThreadId();
        var hook = SetWindowsHookExW(WH_MOUSE_LL, Marshal.GetFunctionPointerForDelegate(proc), GetModuleHandleW(null), 0);
        if (hook == IntPtr.Zero) Log.Write($"拡大のホイールを見られません ({Marshal.GetLastPInvokeError()})");
        started.Set();
        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(in msg); DispatchMessageW(in msg); }
        if (hook != IntPtr.Zero) UnhookWindowsHookEx(hook);
    }

    IntPtr Proc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && (int)wParam == WM_MOUSEWHEEL)
        {
            var info = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if (Wants(info.X, info.Y))
            {
                onWheel((short)(info.MouseData >> 16));
                return 1;   // ほかのアプリには渡さない
            }
        }
        return CallNextHookEx(IntPtr.Zero, code, wParam, lParam);
    }

    bool Wants(int x, int y)
    {
        static bool Down(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;
        bool mods = Down(0x11) && Down(0x12) && (Modifiers == 1 ? Down(0x5B) || Down(0x5C) : Down(0x10));   // Ctrl+Alt + Shift か Win
        if (mods) return true;
        return FullRect is { } r && x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height;
    }

    public void Dispose()
    {
        if (threadId != 0) PostThreadMessageW(threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        thread.Join(1000);
    }

    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct MSLLHOOKSTRUCT { public int X, Y; public uint MouseData, Flags, Time; public IntPtr ExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr Hwnd; public uint Message; public IntPtr WParam, LParam; public uint Time; public int X, Y; }

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr SetWindowsHookExW(int idHook, IntPtr proc, IntPtr module, uint threadId);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnhookWindowsHookEx(IntPtr hook);

    [LibraryImport("user32.dll")]
    private static partial IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(in MSG msg);

    [LibraryImport("user32.dll")]
    private static partial IntPtr DispatchMessageW(in MSG msg);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostThreadMessageW(uint threadId, int msg, IntPtr wParam, IntPtr lParam);

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int vk);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr GetModuleHandleW(string? name);
}
