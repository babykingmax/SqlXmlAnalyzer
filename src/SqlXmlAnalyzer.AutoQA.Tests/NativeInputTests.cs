using System.Drawing;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class NativeInputTests
{
    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(2)]
    public void MousePartialInsertionReleasesButtonOnlyWhenDownWasInserted(uint count)
    {
        var backend = new Backend { Limit = count };
        Assert.Throws<ProbeIssue>(() => NativeInput.Execute(new(1, 2, 3),
            [NativeEvent.Move(new(0, 0), new(-1920, 0, 3840, 1080)), NativeEvent.Button(false), NativeEvent.Button(true)], backend));
        Assert.Equal(count == 2 ? new[] { NativeEvent.Button(true) } : [], backend.Cleanup);
    }

    [Theory]
    [InlineData("identity")] [InlineData("foreground")] [InlineData("focus")] [InlineData("desktop")] [InlineData("held")]
    public void UnsafeContextSendsNoInput(string kind)
    {
        var normal = new NativeInputState(new(1, 2, 3), 3, 1, true, []);
        var state = kind switch
        {
            "identity" => normal with { Identity = new(1, 9, 3) }, "foreground" => normal with { ForegroundHwnd = 10 },
            "focus" => normal with { FocusProcessId = 9 }, "desktop" => normal with { DesktopReady = false },
            _ => normal with { HeldKeys = [17] }
        };
        var backend = new Backend { State = state };
        Assert.Throws<ProbeIssue>(() => NativeInput.Execute(new(1, 2, 3), [NativeEvent.Key(13, false), NativeEvent.Key(13, true)], backend));
        Assert.Equal(0, backend.Sends);
    }

    [Fact]
    public void PhysicalCoordinatesUseVirtualDesktopOriginWithoutDpiRescaling()
    {
        var screen = new Rectangle(-1920, -1080, 3840, 2160);
        var topLeft = NativeEvent.Move(new(-1920, -1080), screen);
        var bottomRight = NativeEvent.Move(new(1919, 1079), screen);
        Assert.Equal((0, 0), (topLeft.X, topLeft.Y));
        Assert.Equal((65535, 65535), (bottomRight.X, bottomRight.Y));
        Assert.Throws<ProbeIssue>(() => NativeEvent.Move(new(1920, 0), screen));
    }

    [Fact]
    public void DeliveryDoesNotClaimFunctionalPassAndDoesNotRepeatAction()
    {
        var backend = new Backend();
        var result = NativeInput.Execute(new(1, 2, 3), [NativeEvent.Key(13, false), NativeEvent.Key(13, true)], backend);
        Assert.Equal(1, backend.Sends); Assert.StartsWith("NOT_RUN", result.StateAssertion);
    }

    [Fact]
    public void ExpectedDialogTransitionDefersAfterObservationWithoutClaimingSuccess()
    {
        var backend = new Backend();
        var result = NativeInput.Execute(new(1, 2, 3), [NativeEvent.Button(false), NativeEvent.Button(true)], backend, expectedWindowTransition: true);
        Assert.Null(result.After); Assert.StartsWith("NOT_RUN", result.StateAssertion);
        Assert.Equal(1, backend.Sends);
    }
    [Fact]
    public void UserModifierAppearingAfterDeliveryStopsWithoutRepeatingInput()
    {
        var backend = new Backend { After = new(new(1, 2, 3), 3, 1, true, [16]) };
        var error = Assert.Throws<ProbeIssue>(() => NativeInput.Execute(new(1, 2, 3),
            [NativeEvent.Key(13, false), NativeEvent.Key(13, true)], backend));
        Assert.Contains("USER_KEY_HELD", error.Message);
        Assert.Equal(1, backend.Sends);
        Assert.Empty(backend.Cleanup);
    }
    [Theory]
    [InlineData("identity")] [InlineData("foreground")] [InlineData("focus")]
    public void ContextChangeAfterInsertionNeverPassesOrRepeats(string kind)
    {
        var backend = new Backend();
        backend.After = kind switch { "identity" => backend.State with { Identity = new(1, 9, 3) },
            "foreground" => backend.State with { ForegroundHwnd = 99 }, _ => backend.State with { FocusProcessId = 99 } };
        Assert.Throws<ProbeIssue>(() => NativeInput.Execute(new(1, 2, 3), [NativeEvent.Key(13, false), NativeEvent.Key(13, true)], backend));
        Assert.Equal(1, backend.Sends); Assert.Empty(backend.Cleanup);
    }

    [Fact]
    public void PartialInsertionReleasesOnlyOwnPressedInputs()
    {
        var backend = new Backend { Limit = 2 };
        var target = new CaptureIdentity(1, 2, 3);
        var error = Assert.Throws<ProbeIssue>(() => NativeInput.Execute(target,
            [NativeEvent.Key(17, false), NativeEvent.Key(65, false), NativeEvent.Key(65, true), NativeEvent.Key(17, true)], backend));
        Assert.Contains("2/4", error.Message);
        Assert.Equal(new[] { NativeEvent.Key(65, true), NativeEvent.Key(17, true) }, backend.Cleanup);
    }

    private sealed class Backend : INativeInputBackend
    {
        public uint Limit { get; set; } = uint.MaxValue;
        public int Sends { get; private set; }
        public NativeInputState State { get; set; } = new(new(1, 2, 3), 3, 1, true, []);
        public NativeInputState? After { get; set; }
        public NativeEvent[] Cleanup { get; private set; } = [];
        public NativeInputState Observe(CaptureIdentity target) => Sends > 0 ? After ?? State : State;
        public uint Send(NativeEvent[] events, bool cleanup)
        {
            if (cleanup) { Cleanup = events; return (uint)events.Length; }
            Sends++;
            return Math.Min((uint)events.Length, Limit);
        }
        public int LastError => 5;
    }
}
