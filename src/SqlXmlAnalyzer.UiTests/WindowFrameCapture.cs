using System.Diagnostics;
using System.Runtime.InteropServices;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Graphics.Imaging;

namespace SqlXmlAnalyzer.UiTests;

// Independent evidence: WGC's HWND-bound compositor surface, NOT visible desktop pixels.
public static class WindowFrameCapture
{
    public const string Kind = "Windows.Graphics.Capture/IGraphicsCaptureItemInterop.CreateForWindow";
    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICaptureInterop
    {
        nint CreateForWindow(nint window, in Guid iid);
        nint CreateForMonitor(nint monitor, in Guid iid);
    }
    [DllImport("combase.dll", CharSet = CharSet.Unicode)] private static extern int WindowsCreateString(string value, int length, out nint text);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint text);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint name, in Guid iid, out nint factory);
    [DllImport("d3d11.dll")] private static extern int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags, nint levels, uint count, uint sdk, out nint device, out int level, out nint context);
    [DllImport("d3d11.dll")] private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, out nint device);

    public static long QpcTicks() => (long)((decimal)Stopwatch.GetTimestamp() * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
    public static bool IsFresh(long frameTicks, long operationTicks) => frameTicks > operationTicks;

    public static CaptureIdentity Identity(nint hwnd, int pid)
    {
        NativeDesktop.GetWindowThreadProcessId(hwnd, out uint actual);
        if (hwnd == 0 || actual != pid) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "CAPTURE_HWND_PID");
        using var process = Process.GetProcessById(pid);
        return new(pid, process.StartTime.ToUniversalTime().Ticks, hwnd.ToInt64());
    }

    public static object Capture(nint hwnd, int pid, string path, long operationTicks)
    {
        var identity = Identity(hwnd, pid);
        string trace = path + ".stages.jsonl";
        var deadline = RunDeadline.Within(TimeSpan.FromSeconds(12));
        return Task.Run(() => CapturePipeline.CaptureAsync(
            (token, stage) => Task.FromResult<IWindowFrameSource>(new WgcSource(hwnd, token, stage)),
            () => Identity(hwnd, pid), identity, path, operationTicks, deadline,
            observation => File.AppendAllText(trace, System.Text.Json.JsonSerializer.Serialize(observation) + Environment.NewLine)))
            .GetAwaiter().GetResult();
    }

    private sealed class WgcSource : IWindowFrameSource
    {
        private nint _nativeDevice, _nativeContext, _dxgi, _inspectable, _name, _factory, _itemPtr;
        private object? _factoryObject;
        private IDirect3DDevice? _device;
        private Direct3D11CaptureFramePool? _pool;
        private GraphicsCaptureSession? _session;
        private GraphicsCaptureItem? _item;
        public Size PoolSize { get; private set; }

        public WgcSource(nint hwnd, CancellationToken token, Action<string> stage)
        {
            try
            {
                stage("Support");
                if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362) || !GraphicsCaptureSession.IsSupported())
                    throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "WGC_UNSUPPORTED");
                stage("Device");
                Marshal.ThrowExceptionForHR(D3D11CreateDevice(0, 1, 0, 0x20, 0, 0, 7, out _nativeDevice, out _, out _nativeContext));
                var dxgiId = new Guid("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
                Marshal.ThrowExceptionForHR(Marshal.QueryInterface(_nativeDevice, in dxgiId, out _dxgi));
                Marshal.ThrowExceptionForHR(CreateDirect3D11DeviceFromDXGIDevice(_dxgi, out _inspectable));
                _device = WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(_inspectable);
                stage("CaptureItem");
                const string className = "Windows.Graphics.Capture.GraphicsCaptureItem";
                Marshal.ThrowExceptionForHR(WindowsCreateString(className, className.Length, out _name));
                var factoryId = typeof(ICaptureInterop).GUID;
                Marshal.ThrowExceptionForHR(RoGetActivationFactory(_name, in factoryId, out _factory));
                _factoryObject = Marshal.GetObjectForIUnknown(_factory);
                var itemId = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
                _itemPtr = ((ICaptureInterop)_factoryObject).CreateForWindow(hwnd, in itemId);
                _item = WinRT.MarshalInspectable<GraphicsCaptureItem>.FromAbi(_itemPtr);
                var size = _item.Size;
                if (size.Width <= 0 || size.Height <= 0) throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "WGC_EMPTY_ITEM");
                PoolSize = new(size.Width, size.Height);
                stage("FramePool");
                _pool = Direct3D11CaptureFramePool.CreateFreeThreaded(_device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, size);
                _session = _pool.CreateCaptureSession(_item);
                stage("StartCapture"); token.ThrowIfCancellationRequested(); _session.StartCapture();
            }
            catch { Dispose(); throw; }
        }
        public IWindowFrame? Next()
        {
            var frame = _pool!.TryGetNextFrame();
            return frame == null ? null : new WgcFrame(frame);
        }
        public void Resize(Size size)
        {
            _pool!.Recreate(_device!, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2,
                new Windows.Graphics.SizeInt32 { Width = size.Width, Height = size.Height });
            PoolSize = size;
        }
        public void Dispose()
        {
            _session?.Dispose(); _session = null;
            _pool?.Dispose(); _pool = null;
            _device?.Dispose(); _device = null;
            _item = null;
            if (_factoryObject != null) { Marshal.ReleaseComObject(_factoryObject); _factoryObject = null; }
            foreach (nint pointer in new[] { _itemPtr, _factory, _inspectable, _dxgi, _nativeContext, _nativeDevice })
                if (pointer != 0) Marshal.Release(pointer);
            _itemPtr = _factory = _inspectable = _dxgi = _nativeContext = _nativeDevice = 0;
            if (_name != 0) { WindowsDeleteString(_name); _name = 0; }
        }
    }

    private sealed class WgcFrame(Direct3D11CaptureFrame frame) : IWindowFrame
    {
        private bool _disposed;
        public long Timestamp => frame.SystemRelativeTime.Ticks;
        public Size ContentSize => new(frame.ContentSize.Width, frame.ContentSize.Height);
        public async Task SaveAsync(string path, CancellationToken token, Action<string> stage)
        {
            stage("SurfaceCopy");
            using var software = await SoftwareBitmap.CreateCopyFromSurfaceAsync(frame.Surface).AsTask(token).ConfigureAwait(false);
            stage("Encode");
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            using var randomAccess = file.AsRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, randomAccess).AsTask(token).ConfigureAwait(false);
            encoder.SetSoftwareBitmap(software);
            encoder.BitmapTransform.Bounds = new BitmapBounds { Width = (uint)ContentSize.Width, Height = (uint)ContentSize.Height };
            await encoder.FlushAsync().AsTask(token).ConfigureAwait(false);
            stage("Flush"); file.Flush(true);
        }
        public void Dispose() { if (!_disposed) { _disposed = true; frame.Dispose(); } }
    }
    public static object CompareFrames(string before, string after)
    {
        using var a = new Bitmap(before);
        using var b = new Bitmap(after);
        if (a.Size != b.Size) throw new ProbeIssue("FAIL", "UNCONFIRMED", "Window frame dimensions changed during theme assertion");
        int changed = 0, samples = 0;
        var colors = new HashSet<int>();
        for (int y = 0; y < a.Height; y += 8)
            for (int x = 0; x < a.Width; x += 8)
            {
                var first = a.GetPixel(x, y); var second = b.GetPixel(x, y);
                colors.Add(second.ToArgb()); samples++;
                if (Math.Abs(first.R - second.R) + Math.Abs(first.G - second.G) + Math.Abs(first.B - second.B) > 60) changed++;
            }
        if (colors.Count < 16 || changed < samples / 20)
            throw new ProbeIssue("NEEDS_REVIEW", "UNCONFIRMED", $"Theme state changed but frame change is insufficient: {changed}/{samples}, colors={colors.Count}");
        return new { a.Width, a.Height, ChangedSamples = changed, TotalSamples = samples, DistinctColors = colors.Count,
            BeforeSHA256 = EvidenceBundle.Hash(before), AfterSHA256 = EvidenceBundle.Hash(after), Criterion = "Fresh frame after state observation; nonblank; >5% sampled positions change by RGB L1 >60. Supports theme transition only." };
    }
}
