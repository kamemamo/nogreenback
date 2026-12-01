// 共有テクスチャの鍵 (IDXGIKeyedMutex) を取る・放す。
// Vortice の AcquireSync は結果を返さず、待ちきれなかった (WAIT_TIMEOUT) ことがわからないので、COM の表を直接呼ぶ。
// 表の並び: IUnknown (3) → IDXGIObject (4) → IDXGIDeviceSubObject (1) → AcquireSync (8 番目), ReleaseSync (9 番目)

using Vortice.DXGI;

namespace NoGreenBack.Video;

static class KeyedMutex
{
    /// key の鍵を取る。ms ミリ秒待っても取れなければ false
    public static unsafe bool Acquire(IDXGIKeyedMutex mutex, ulong key, uint ms)
    {
        var vtbl = *(IntPtr**)mutex.NativePointer;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, ulong, uint, int>)vtbl[8])(mutex.NativePointer, key, ms);
        return hr == 0;   // S_OK だけ。WAIT_TIMEOUT (0x102) や WAIT_ABANDONED (0x80) は取れていない
    }

    /// 鍵を key にして放す
    public static unsafe void Release(IDXGIKeyedMutex mutex, ulong key)
    {
        var vtbl = *(IntPtr**)mutex.NativePointer;
        ((delegate* unmanaged[Stdcall]<IntPtr, ulong, int>)vtbl[9])(mutex.NativePointer, key);
    }
}
