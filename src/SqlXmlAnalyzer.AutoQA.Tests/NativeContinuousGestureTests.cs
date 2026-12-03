using System.Drawing;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class NativeContinuousGestureTests
{
    private static readonly CaptureIdentity Target = new(3, 4, 5);
    private sealed class Backend : INativeInputBackend
    {
        public List<(NativeEvent[] Events, bool Cleanup)> Sent { get; } = [];
        public int FailAt { get; set; } = -1;
        public uint Partial { get; set; }
        public int[] ForeignHeld { get; set; } = [];
        public bool Down { get; private set; }
        public int LastError => 5;
        public NativeInputState Observe(CaptureIdentity target) => new(target, target.Hwnd, target.ProcessId, true,
            ForeignHeld.Concat(Down ? new[] { 1 } : []).ToArray());
        public uint Send(NativeEvent[] events, bool cleanup)
        {
            uint inserted = Sent.Count == FailAt && !cleanup ? Partial : (uint)events.Length;
            Sent.Add((events, cleanup));
            foreach (var e in events.Take((int)inserted)) if (e.Kind == "Mouse") Down = e.Flags == 2;
            return inserted;
        }
    }
    [Fact]
    public void OneHeldGestureObservesEveryMoveAndReleasesExactlyOnce()
    {
        var backend = new Backend(); var observed = new List<int>();
        NativeContinuousGesture.Execute(Target, new(100, 100), [new(90, 100), new(80, 100), new(70, 100)], new(0, 0, 500, 500), backend,
            i => { Assert.True(backend.Down); observed.Add(i); }, () => { });
        Assert.Equal(new[] { 0, 1, 2 }, observed);
        Assert.Single(backend.Sent.SelectMany(s => s.Events), e => e.Kind == "Mouse" && e.Flags == 2);
        Assert.Single(backend.Sent.SelectMany(s => s.Events), e => e.Kind == "Mouse" && e.Flags == 4);
        Assert.DoesNotContain(backend.Sent, s => s.Cleanup); Assert.False(backend.Down);
    }
    [Theory]
    [InlineData(0, 0, false)][InlineData(0, 1, false)][InlineData(1, 0, true)]
    [InlineData(2, 0, true)][InlineData(3, 0, true)][InlineData(4, 0, true)]
    public void PartialDeliveryNeverReplaysGestureAndOnlyReleasesOwnDown(int failAt, uint inserted, bool cleanup)
    {
        var backend = new Backend { FailAt = failAt, Partial = inserted };
        Assert.Throws<ProbeIssue>(() => NativeContinuousGesture.Execute(Target, new(100, 100), [new(90, 100), new(80, 100), new(70, 100)], new(0, 0, 500, 500), backend, _ => { }, () => { }));
        Assert.Equal(cleanup, backend.Sent.Any(s => s.Cleanup)); Assert.False(backend.Down);
        Assert.True(backend.Sent.SelectMany(s => s.Events).Count(e => e.Kind == "Mouse" && e.Flags == 2) <= 1);
    }
    [Fact]
    public void UserModifierDuringDragStopsAndReleasesOwnButtonOnly()
    {
        var backend = new Backend();
        Assert.Throws<ProbeIssue>(() => NativeContinuousGesture.Execute(Target, new(100, 100), [new(90, 100), new(80, 100)], new(0, 0, 500, 500), backend,
            _ => backend.ForeignHeld = [17], () => { }));
        var cleanup = Assert.Single(backend.Sent, s => s.Cleanup);
        var release = Assert.Single(cleanup.Events); Assert.Equal(NativeEvent.Button(true), release); Assert.Equal(new[] { 17 }, backend.ForeignHeld);
    }
    [Fact]
    public void DeadlineOrReadbackFailureCannotLeaveOwnedButtonDown()
    {
        var backend = new Backend();
        Assert.Throws<InvalidDataException>(() => NativeContinuousGesture.Execute(Target, new(100, 100), [new(90, 100)], new(0, 0, 500, 500), backend,
            _ => throw new InvalidDataException("actual state mismatch"), () => { }));
        Assert.False(backend.Down); Assert.Single(backend.Sent, s => s.Cleanup);
    }
}
