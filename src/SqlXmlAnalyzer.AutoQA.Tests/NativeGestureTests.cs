using System.Drawing;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class NativeGestureTests
{
    [Fact]
    public void DoubleClickIsOneBalancedBatchAndNextGestureWaitsPastSystemBoundary()
    {
        var clock = new Clock(); var backend = new Backend();
        var runner = new NativeGestureRunner(clock);
        NativeEvent[] Build() => NativeGestures.Click(new(0, 0), new(-100, -100, 500, 500), true);
        runner.Execute(new(1, 2, 3), Build, backend, true, 500, 1000);
        Assert.Equal(new uint[] { 0xE001, 2, 4, 2, 4 }, backend.Batches.Single().Select(e => e.Flags));
        runner.Execute(new(1, 2, 3), Build, backend, true, 500, 1000);
        Assert.Equal(501, clock.NowMilliseconds);
        Assert.Equal(2, backend.Batches.Count);
    }

    [Fact]
    public void IsolationWaitCannotExtendDeadlineOrHideFocusLoss()
    {
        var clock = new Clock(); var backend = new Backend(); var runner = new NativeGestureRunner(clock);
        NativeEvent[] Build() => NativeGestures.Keys([13]);
        runner.Execute(new(1, 2, 3), Build, backend, true, 500, 1000);
        Assert.Throws<ProbeIssue>(() => runner.Execute(new(1, 2, 3), Build, backend, true, 500, 500));
        Assert.Single(backend.Batches);
        clock.OnWait = () => backend.State = backend.State with { FocusProcessId = 99 };
        Assert.Throws<ProbeIssue>(() => runner.Execute(new(1, 2, 3), Build, backend, true, 500, 1000));
        Assert.Single(backend.Batches);
    }

    [Theory]
    [InlineData(96)] [InlineData(144)] [InlineData(192)]
    public void DragThresholdIsStrictOnEitherAxisAndConvertsOnlyDisplacement(int dpi)
    {
        var threshold = new NativeDragThreshold(4, 6, (uint)dpi);
        double x = 4 * dpi / 96d, y = 6 * dpi / 96d;
        Assert.False(threshold.Exceeded(x - 1, y - 1));
        Assert.False(threshold.Exceeded(x, y));
        Assert.True(threshold.Exceeded(x + 1, 0));
        Assert.True(threshold.Exceeded(0, -y - 1));
        Assert.True(threshold.Exceeded(-x - 1, y));
    }

    [Fact]
    public void DragKeyboardWheelAndUnicodeUseSharedBalancedSequences()
    {
        var drag = NativeGestures.Drag(new(-50, 0), new(50, 50), new(-100, -100, 500, 500));
        Assert.Equal(NativeEvent.Button(false), drag[1]); Assert.Equal(NativeEvent.Button(true), drag[^1]);
        Assert.Equal(NativeEvent.Move(new(50, 50), new(-100, -100, 500, 500)), drag[^2]);
        Assert.Equal(new[] { NativeEvent.Key(17, false), NativeEvent.Key(65, false), NativeEvent.Key(65, true), NativeEvent.Key(17, true) }, NativeGestures.Keys([17, 65]));
        Assert.Equal(new[] { NativeEvent.Unicode('中', false), NativeEvent.Unicode('中', true) }, NativeGestures.Text("中"));
        Assert.Equal(NativeEvent.Wheel(-120), NativeGestures.Wheel(new(0, 0), new(-100, -100, 500, 500), -120)[1]);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    public void PartialDoubleClickNeverRetriesAndOnlyReleasesOwnDown(uint inserted)
    {
        var backend = new Backend { Limit = inserted };
        Assert.Throws<ProbeIssue>(() => NativeInput.Execute(new(1, 2, 3), NativeGestures.Click(new(0, 0), new(-100, -100, 500, 500), true), backend));
        Assert.Single(backend.Batches);
        Assert.Equal(inserted is 2 or 4 ? new[] { NativeEvent.Button(true) } : [], backend.Cleanup);
    }

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)]
    [InlineData(5)] [InlineData(6)] [InlineData(7)] [InlineData(8)]
    public void PartialDragReleasesOwnButtonWithoutFinishingOrRepeatingGesture(uint inserted)
    {
        var backend = new Backend { Limit = inserted };
        Assert.Throws<ProbeIssue>(() => NativeInput.Execute(new(1, 2, 3), NativeGestures.Drag(new(0, 0), new(30, 30), new(-100, -100, 500, 500)), backend));
        Assert.Single(backend.Batches);
        Assert.Equal(inserted >= 2 ? new[] { NativeEvent.Button(true) } : [], backend.Cleanup);
    }
    [Fact]
    public void TargetIsResolvedAfterIsolationWaitAndFailureSendsNothing()
    {
        var clock = new Clock(); var backend = new Backend(); var runner = new NativeGestureRunner(clock);
        runner.Execute(new(1, 2, 3), () => NativeGestures.Keys([13]), backend, true, 500, 1000);
        long targetObservedAt = -1;
        Assert.Throws<ProbeIssue>(() => runner.Execute(new(1, 2, 3), () =>
        {
            targetObservedAt = clock.NowMilliseconds;
            throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "target rebuilt");
        }, backend, true, 500, 1000));
        Assert.Equal(501, targetObservedAt); Assert.Single(backend.Batches);
    }
    private sealed class Clock : INativeClock
    {
        public long NowMilliseconds { get; private set; }
        public Action? OnWait { get; set; }
        public void Wait(int milliseconds) { NowMilliseconds += milliseconds; OnWait?.Invoke(); }
    }
    private sealed class Backend : INativeInputBackend
    {
        public NativeInputState State = new(new(1, 2, 3), 3, 1, true, []);
        public uint Limit = uint.MaxValue;
        public List<NativeEvent[]> Batches = [];
        public NativeEvent[] Cleanup = [];
        public NativeInputState Observe(CaptureIdentity target) => State;
        public uint Send(NativeEvent[] events, bool cleanup) { if (cleanup) { Cleanup = events; return (uint)events.Length; } Batches.Add(events); return Math.Min(Limit, (uint)events.Length); }
        public int LastError => 5;
    }
}
