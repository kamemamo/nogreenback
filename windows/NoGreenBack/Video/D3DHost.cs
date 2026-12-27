// WPF の中に Direct3D で描く場所を作る (子ウィンドウを置き、そこにスワップチェーンを作る)
// WPF の要素はこの上に重ねて描けない (airspace) ので、お知らせなどはこの外に出す。

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace NoGreenBack.Video;

/// マウスの左ボタンを押した・押したまま動かした・離した・途中で取り上げられた (ほかのウィンドウに切り替わったときなど)
public enum HostPress { Down, Drag, Up, Cancel }

public sealed partial class D3DHost : HwndHost
{
    /// この場所の上で押したとき・押したまま動かしたとき・離したとき (マウスの位置と、この場所の大きさ。どちらも画素)
    public event Action<HostPress, Point, Size>? Pressed;
    /// 押している間 (外へ出ても離すまで受け取れるよう、マウスをつかんでいる)
    bool pressing;

    /// 子ウィンドウができた・大きさ (画素) が変わった
    public event Action<IntPtr, int, int>? PixelSizeChanged;

    public IntPtr Hwnd { get; private set; }

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        const int WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_CLIPSIBLINGS = 0x04000000, SS_BLACKRECT = 0x4;
        Hwnd = CreateWindowExW(0, "static", "", WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | SS_BLACKRECT,
            0, 0, 1, 1, hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        return new HandleRef(this, Hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd) => DestroyWindow(hwnd.Handle);

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_NCHITTEST = 0x84, WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_LBUTTONUP = 0x202, WM_LBUTTONDBLCLK = 0x203,
            WM_CAPTURECHANGED = 0x215, HTCLIENT = 1;
        switch (msg)
        {
            case WM_NCHITTEST:
                // "static" は、そのままではマウスを親のウィンドウに素通しする
                handled = true;
                return HTCLIENT;
            case WM_LBUTTONDOWN or WM_LBUTTONDBLCLK:   // 続けて押すと、2 回目はダブルクリックとして届く
                SetCapture(hwnd);   // もうつかんでいると、この中で WM_CAPTURECHANGED が届くので、pressing は後で上げる
                pressing = true;
                Press(HostPress.Down, lParam);
                handled = true;
                break;
            case WM_MOUSEMOVE when pressing:
                Press(HostPress.Drag, lParam);
                handled = true;
                break;
            case WM_LBUTTONUP when pressing:
                pressing = false;   // 先に下ろす (ReleaseCapture の中で WM_CAPTURECHANGED が届く)
                ReleaseCapture();
                Press(HostPress.Up, lParam);
                handled = true;
                break;
            case WM_CAPTURECHANGED when pressing:
                pressing = false;
                Press(HostPress.Cancel, IntPtr.Zero);
                break;
        }
        return handled ? IntPtr.Zero : base.WndProc(hwnd, msg, wParam, lParam, ref handled);
    }

    void Press(HostPress press, IntPtr lParam)
    {
        if (!GetClientRect(Hwnd, out var r)) return;
        int v = (int)(long)lParam;   // 下の 16 ビットが横、上の 16 ビットが縦 (外へ出ると負になる)
        Pressed?.Invoke(press, new Point((short)v, (short)(v >> 16)), new Size(r.Right - r.Left, r.Bottom - r.Top));
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        base.OnWindowPositionChanged(rcBoundingBox);
        if (Hwnd != IntPtr.Zero && GetClientRect(Hwnd, out var r))
            PixelSizeChanged?.Invoke(Hwnd, r.Right - r.Left, r.Bottom - r.Top);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr CreateWindowExW(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    private static partial IntPtr SetCapture(IntPtr hwnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ReleaseCapture();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetClientRect(IntPtr hwnd, out RECT rect);
}
