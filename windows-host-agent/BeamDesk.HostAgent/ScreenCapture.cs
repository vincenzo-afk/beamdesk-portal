using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;
using WinRT;

namespace BeamDesk.HostAgent;

public sealed record DisplayInfo(IntPtr Handle, string Name, ScreenBounds Bounds, bool Primary)
{
    public override string ToString() => $"{(Primary ? "Main display" : "Display")} {Name.TrimStart('\\', '.')} — {Bounds.Width}×{Bounds.Height}";
}

/// <summary>A BGRA frame copied out of the GPU. <see cref="Pixels"/> has no row padding.</summary>
public sealed record CapturedFrame(int Width, int Height, byte[] Pixels);

public static class Displays
{
    public static IReadOnlyList<DisplayInfo> Enumerate()
    {
        var result = new List<DisplayInfo>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var r = info.rcMonitor;
                result.Add(new DisplayInfo(monitor, info.szDevice, new ScreenBounds(r.left, r.top, r.right - r.left, r.bottom - r.top), (info.dwFlags & 1) != 0));
            }
            return true;
        }, IntPtr.Zero);
        return result.OrderByDescending(d => d.Primary).ThenBy(d => d.Bounds.Left).ToList();
    }

    public static ScreenBounds VirtualDesktop() =>
        new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }
}

/// <summary>
/// Windows Graphics Capture of one display the local person selected. While it
/// runs, Windows itself draws a capture border around that display, so sharing
/// is visible outside BeamDesk's own window. Disposing stops capture at once.
/// </summary>
public sealed class DisplayCapture : IDisposable
{
    private readonly IDirect3DDevice _device;
    private readonly GraphicsCaptureItem _item;
    private readonly Direct3D11CaptureFramePool _pool;
    private readonly GraphicsCaptureSession _session;
    private readonly Action<CapturedFrame> _onFrame;
    private readonly TimeSpan _minInterval;
    private DateTime _lastFrame = DateTime.MinValue;
    private int _busy;
    private volatile bool _disposed;

    public static bool IsSupported()
    {
        try { return GraphicsCaptureSession.IsSupported(); }
        catch { return false; }
    }

    public DisplayCapture(DisplayInfo display, int maxFramesPerSecond, Action<CapturedFrame> onFrame)
    {
        _onFrame = onFrame;
        _minInterval = TimeSpan.FromSeconds(1.0 / Math.Clamp(maxFramesPerSecond, 1, 60));
        _device = Direct3DInterop.CreateDevice();
        _item = Direct3DInterop.CreateItemForMonitor(display.Handle);
        _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, _item.Size);
        _pool.FrameArrived += OnFrameArrived;
        _session = _pool.CreateCaptureSession(_item);
        _session.StartCapture();
    }

    public int Width => _item.Size.Width;
    public int Height => _item.Size.Height;

    private async void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        using var frame = sender.TryGetNextFrame();
        if (frame is null || _disposed) return;
        var now = DateTime.UtcNow;
        if (now - _lastFrame < _minInterval || Interlocked.Exchange(ref _busy, 1) == 1) return;
        _lastFrame = now;
        try
        {
            using var bitmap = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface, BitmapAlphaMode.Ignore);
            if (_disposed) return;
            var width = bitmap.PixelWidth & ~1;
            var height = bitmap.PixelHeight & ~1;
            var full = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyToBuffer(full.AsBuffer());
            var pixels = width == bitmap.PixelWidth && height == bitmap.PixelHeight ? full : Crop(full, bitmap.PixelWidth, width, height);
            _onFrame(new CapturedFrame(width, height, pixels));
        }
        catch (Exception) when (_disposed) { }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    private static byte[] Crop(byte[] source, int sourceWidth, int width, int height)
    {
        var result = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
            Buffer.BlockCopy(source, row * sourceWidth * 4, result, row * width * 4, width * 4);
        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pool.FrameArrived -= OnFrameArrived;
        _session.Dispose();
        _pool.Dispose();
        _device.Dispose();
    }
}

internal static class Direct3DInterop
{
    private static readonly Guid IID_IDXGIDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid IID_IGraphicsCaptureItemInterop = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid IID_IGraphicsCaptureItem = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    public static IDirect3DDevice CreateDevice()
    {
        const uint D3D11_CREATE_DEVICE_BGRA_SUPPORT = 0x20;
        var hr = D3D11CreateDevice(IntPtr.Zero, 1 /* hardware */, IntPtr.Zero, D3D11_CREATE_DEVICE_BGRA_SUPPORT, IntPtr.Zero, 0, 7, out var d3d, out _, out var context);
        if (hr < 0) hr = D3D11CreateDevice(IntPtr.Zero, 5 /* WARP */, IntPtr.Zero, D3D11_CREATE_DEVICE_BGRA_SUPPORT, IntPtr.Zero, 0, 7, out d3d, out _, out context);
        Marshal.ThrowExceptionForHR(hr);
        try
        {
            var iid = IID_IDXGIDevice;
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(d3d, ref iid, out var dxgi));
            try
            {
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(dxgi, out var inspectable));
                try { return MarshalInterface<IDirect3DDevice>.FromAbi(inspectable); }
                finally { Marshal.Release(inspectable); }
            }
            finally { Marshal.Release(dxgi); }
        }
        finally
        {
            if (context != IntPtr.Zero) Marshal.Release(context);
            Marshal.Release(d3d);
        }
    }

    public static unsafe GraphicsCaptureItem CreateItemForMonitor(IntPtr monitor)
    {
        var factory = ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        var factoryPtr = factory.ThisPtr;
        var iid = IID_IGraphicsCaptureItemInterop;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(factoryPtr, ref iid, out var interop));
        try
        {
            // IGraphicsCaptureItemInterop vtable: IUnknown (3), CreateForWindow, CreateForMonitor.
            var vtable = *(IntPtr**)interop;
            var createForMonitor = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)vtable[4];
            var itemIid = IID_IGraphicsCaptureItem;
            IntPtr item;
            Marshal.ThrowExceptionForHR(createForMonitor(interop, monitor, &itemIid, &item));
            try { return GraphicsCaptureItem.FromAbi(item); }
            finally { Marshal.Release(item); }
        }
        finally { Marshal.Release(interop); }
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(IntPtr adapter, int driverType, IntPtr software, uint flags, IntPtr featureLevels, uint featureLevelCount, uint sdkVersion, out IntPtr device, out int featureLevel, out IntPtr immediateContext);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);
}
