using System.Drawing;
using System.Drawing.Imaging;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class CapturePipelineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "AutoQA.CaptureTests", Guid.NewGuid().ToString("N"));
    private static readonly CaptureIdentity Identity = new(123, 456, 789);
    public CapturePipelineTests() => Directory.CreateDirectory(_root);
    [Fact]
    public async Task EachStartedCaptureStageHasAnEndOrFailure()
    {
        var records = new List<CaptureObservation>();
        await Run(new Source(new Frame(20, new(8, 8))), records);
        Assert.All(records.Where(r => r.Outcome == "START"), start =>
            Assert.Contains(records, r => r.Stage == start.Stage && r.Outcome is "END" or "ERROR"));
    }

    [Fact]
    public async Task Capture_DiscardsStaleFramesAndPublishesOnlyFreshCompletePng()
    {
        var stale = new Frame(10, new(8, 8)); var fresh = new Frame(11, new(8, 8));
        var source = new Source(stale, fresh);
        var result = await Run(source);
        Assert.Equal(11, result.FrameQpcTicks);
        Assert.Equal(1, result.DiscardedStaleFrames);
        Assert.Equal("NEEDS_REVIEW", result.VisualReview);
        Assert.True(stale.Disposed && fresh.Disposed && source.Disposed);
        using var image = new Bitmap(Path.Combine(_root, "image.png"));
        Assert.Equal(new Size(8, 8), image.Size);
    }

    [Fact]
    public async Task Capture_ResizeRequiresAnotherFrameInsteadOfPublishingClippedSurface()
    {
        var resize = new Frame(20, new(12, 10)); var next = new Frame(30, new(12, 10));
        var source = new Source(resize, next);
        var result = await Run(source);
        Assert.Equal(1, result.Resizes); Assert.Equal(30, result.FrameQpcTicks);
        Assert.Equal(12, result.ContentWidth); Assert.True(resize.Disposed);
    }

    [Fact]
    public async Task Capture_NoFrameDeadlineIsNotReportedAsEncoderFailure()
    {
        var records = new List<CaptureObservation>(); var source = new Source();
        var error = await Assert.ThrowsAsync<ProbeIssue>(() => Run(source, records, milliseconds: 70));
        Assert.Contains("WaitFrame", error.Message);
        Assert.Contains(records, r => r.Outcome == "ERROR" && r.CancellationReason == "RunDeadline");
        Assert.True(source.Disposed); Assert.False(File.Exists(Path.Combine(_root, "image.png")));
    }

    [Theory]
    [InlineData("SurfaceCopy")]
    [InlineData("Encode")]
    public async Task Capture_CopyAndEncodeTimeoutsHaveDistinctStages(string phase)
    {
        var frame = new Frame(20, new(8, 8), stall: phase);
        var error = await Assert.ThrowsAsync<ProbeIssue>(() => Run(new Source(frame), milliseconds: 70));
        Assert.Contains("Stage=" + phase, error.Message); Assert.True(frame.Disposed);
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task Capture_ReusedHwndOrChangedProcessCannotPublishImage()
    {
        int reads = 0;
        var error = await Assert.ThrowsAsync<ProbeIssue>(() => CapturePipeline.CaptureAsync(
            (_, _) => Task.FromResult<IWindowFrameSource>(new Source(new Frame(20, new(8, 8)))),
            () => ++reads < 3 ? Identity : Identity with { ProcessStartTicks = 999 }, Identity,
            Path.Combine(_root, "image.png"), 10, DateTimeOffset.UtcNow.AddSeconds(2), _ => { }));
        Assert.Contains("IDENTITY_CHANGED", error.Message); Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task Capture_DeviceLossIsNotCalledNoFrameTimeout()
    {
        var records = new List<CaptureObservation>();
        var error = await Assert.ThrowsAsync<ProbeIssue>(() => CapturePipeline.CaptureAsync(
            (_, stage) => { stage("Device"); throw new System.Runtime.InteropServices.COMException("removed", unchecked((int)0x887A0005)); },
            () => Identity, Identity, Path.Combine(_root, "image.png"), 10, DateTimeOffset.UtcNow.AddSeconds(2), records.Add));
        Assert.Contains("0x887A0005", error.Message); Assert.Contains("Stage=Device", error.Message);
        Assert.Equal("ENVIRONMENT", error.Classification);
        Assert.Contains("DeviceRemoved", error.Message);
    }

    [Theory]
    [InlineData(unchecked((int)0x80070005), "AccessDenied")]
    [InlineData(unchecked((int)0x80070070), "DiskFull")]
    [InlineData(unchecked((int)0x887A0007), "DeviceReset")]
    public async Task Capture_KnownEnvironmentFailuresKeepSpecificCause(int hresult, string expected)
    {
        var error = await Assert.ThrowsAsync<ProbeIssue>(() => CapturePipeline.CaptureAsync(
            (_, stage) => { stage("Device"); throw new System.Runtime.InteropServices.COMException("synthetic", hresult); },
            () => Identity, Identity, Path.Combine(_root, "image.png"), 10, DateTimeOffset.UtcNow.AddSeconds(2), _ => { }));
        Assert.Equal("BLOCKED", error.Outcome); Assert.Equal("ENVIRONMENT", error.Classification); Assert.Contains(expected, error.Message);
    }

    [Fact]
    public async Task Capture_CorruptedPngCannotBecomePublishedEvidence()
    {
        var error = await Assert.ThrowsAsync<ProbeIssue>(() => Run(new Source(new Frame(20, new(8, 8), corrupt: true))));
        Assert.Contains("ValidatePng", error.Message); Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task Capture_UnknownExceptionPropagatesToFatalBoundary()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => CapturePipeline.CaptureAsync(
            (_, _) => throw new InvalidOperationException("unknown invariant violation"), () => Identity, Identity,
            Path.Combine(_root, "image.png"), 10, DateTimeOffset.UtcNow.AddSeconds(2), _ => { }));
    }

    private Task<CapturedWindow> Run(Source source, List<CaptureObservation>? records = null, int milliseconds = 2000) =>
        CapturePipeline.CaptureAsync((_, _) => Task.FromResult<IWindowFrameSource>(source), () => Identity, Identity,
            Path.Combine(_root, "image.png"), 10, DateTimeOffset.UtcNow.AddMilliseconds(milliseconds), r => records?.Add(r));

    [Fact]
    public async Task Capture_EncodingFailureDoesNotPublishPartialImageAndReportsFailingStage()
    {
        var records = new List<CaptureObservation>();
        var frame = new Frame(20, new(8, 8), fail: true);
        var source = new Source(frame);
        string target = Path.Combine(_root, "failure.png");
        var error = await Assert.ThrowsAsync<ProbeIssue>(() => CapturePipeline.CaptureAsync(
            (_, _) => Task.FromResult<IWindowFrameSource>(source), () => Identity, Identity,
            target, 10, DateTimeOffset.UtcNow.AddSeconds(2), records.Add));
        Assert.Contains("Encode", error.Message);
        Assert.False(File.Exists(target));
        Assert.Empty(Directory.GetFiles(_root, "*.partial-*"));
        Assert.True(source.Disposed);
        Assert.True(frame.Disposed);
        Assert.Contains(records, r => r.Stage == "Encode" && r.Outcome == "ERROR");
    }

    private sealed class Source(params Frame[] frames) : IWindowFrameSource
    {
        private readonly Queue<Frame> _frames = new(frames);
        public bool Disposed { get; private set; }
        public Size PoolSize { get; private set; } = new(8, 8);
        public IWindowFrame? Next() => _frames.TryDequeue(out var frame) ? frame : null;
        public void Resize(Size size) => PoolSize = size;
        public void Dispose() => Disposed = true;
    }

    private sealed class Frame(long timestamp, Size size, bool fail = false, string? stall = null, bool corrupt = false) : IWindowFrame
    {
        public long Timestamp => timestamp;
        public Size ContentSize => size;
        public bool Disposed { get; private set; }
        public async Task SaveAsync(string path, CancellationToken token, Action<string> stage)
        {
            stage("SurfaceCopy");
            if (stall == "SurfaceCopy") await Task.Delay(Timeout.Infinite, token);
            stage("Encode");
            if (stall == "Encode") await Task.Delay(Timeout.Infinite, token);
            if (fail) { File.WriteAllText(path, "partial"); throw new IOException("synthetic encoder failure"); }
            if (corrupt) { File.WriteAllText(path, "not a png"); return; }
            using var bitmap = new Bitmap(size.Width, size.Height);
            bitmap.Save(path, ImageFormat.Png);
        }
        public void Dispose() => Disposed = true;
    }

    public void Dispose() => Directory.Delete(_root, true);
}
