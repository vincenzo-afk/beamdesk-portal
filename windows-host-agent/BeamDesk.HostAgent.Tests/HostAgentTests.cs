using System.Text.Json;
using BeamDesk.HostAgent;
using Xunit;

namespace BeamDesk.HostAgent.Tests;

internal sealed class RecordingSink : IInputSink
{
    public readonly List<string> Calls = [];
    public void MoveAbsolute(int x, int y) => Calls.Add($"move {x},{y}");
    public void Button(MouseButton button, bool down) => Calls.Add($"button {button} {(down ? "down" : "up")}");
    public void Key(KeyStroke key, bool down) => Calls.Add($"key {key.ScanCode:X2}{(key.Extended ? "e" : "")} {(down ? "down" : "up")}");
    public void Wheel(int vertical, int horizontal) => Calls.Add($"wheel {vertical},{horizontal}");
}

public class RemoteInputControllerTests
{
    private static readonly ScreenBounds Primary = new(0, 0, 1920, 1080);

    private static (RemoteInputController, RecordingSink) Create(ScreenBounds? shared = null, ScreenBounds? desktop = null)
    {
        var sink = new RecordingSink();
        return (new RemoteInputController(sink, shared ?? Primary, desktop ?? Primary), sink);
    }

    private static InputEnvelope Batch(long sequence, params InputEvent[] events) => new(sequence, events);

    [Fact]
    public void IgnoresInputUntilLocallyEnabled()
    {
        var (controller, sink) = Create();
        Assert.Equal(0, controller.Apply(Batch(0, new InputEvent("move", X: 0.5, Y: 0.5))));
        Assert.Empty(sink.Calls);
    }

    [Fact]
    public void RejectsStaleAndReplayedSequences()
    {
        var (controller, sink) = Create();
        controller.Enable();
        Assert.Equal(1, controller.Apply(Batch(5, new InputEvent("move", X: 0, Y: 0))));
        Assert.Equal(0, controller.Apply(Batch(5, new InputEvent("move", X: 1, Y: 1))));
        Assert.Equal(0, controller.Apply(Batch(4, new InputEvent("move", X: 1, Y: 1))));
        Assert.Single(sink.Calls);
    }

    [Fact]
    public void DisableReleasesHeldKeysAndButtons()
    {
        var (controller, sink) = Create();
        controller.Enable();
        controller.Apply(Batch(0,
            new InputEvent("key", Code: "ShiftLeft", Down: true),
            new InputEvent("key", Code: "ArrowUp", Down: true),
            new InputEvent("button", Button: "left", Down: true)));
        Assert.Equal(3, controller.HeldCount);
        sink.Calls.Clear();
        controller.Disable();
        Assert.Contains("key 2A up", sink.Calls);
        Assert.Contains("key 48e up", sink.Calls);
        Assert.Contains("button Left up", sink.Calls);
        Assert.Equal(0, controller.HeldCount);
        Assert.Equal(0, controller.Apply(Batch(1, new InputEvent("key", Code: "KeyA", Down: true))));
    }

    [Fact]
    public void RefusesUnknownKeysButtonsAndUnmatchedReleases()
    {
        var (controller, sink) = Create();
        controller.Enable();
        var applied = controller.Apply(Batch(0,
            new InputEvent("key", Code: "MetaLeft", Down: true),
            new InputEvent("key", Code: "OSLeft", Down: true),
            new InputEvent("key", Code: "KeyQ", Down: false),
            new InputEvent("button", Button: "back", Down: true),
            new InputEvent("teleport")));
        Assert.Equal(0, applied);
        Assert.Empty(sink.Calls);
    }

    [Fact]
    public void WheelIsBoundedAndDirectionCorrect()
    {
        var (controller, sink) = Create();
        controller.Enable();
        controller.Apply(Batch(0, new InputEvent("wheel", DeltaX: 0, DeltaY: 100)));
        controller.Apply(Batch(1, new InputEvent("wheel", DeltaX: 0, DeltaY: 100000)));
        Assert.Equal("wheel -120,0", sink.Calls[0]);
        Assert.Equal($"wheel {-120 * InputMapping.MaxWheelNotches},0", sink.Calls[1]);
    }
}

public class InputMappingTests
{
    [Fact]
    public void MapsCornersOfSinglePrimaryDisplay()
    {
        var display = new ScreenBounds(0, 0, 1920, 1080);
        Assert.Equal((0, 0), InputMapping.ToVirtualDesktopAbsolute(0, 0, display, display));
        Assert.Equal((65535, 65535), InputMapping.ToVirtualDesktopAbsolute(1, 1, display, display));
    }

    [Fact]
    public void ClampsToTheSharedDisplayOnAMultiMonitorDesktop()
    {
        // Secondary display to the left of the primary one.
        var desktop = new ScreenBounds(-1280, 0, 3200, 1080);
        var secondary = new ScreenBounds(-1280, 0, 1280, 1024);
        var (left, _) = InputMapping.ToVirtualDesktopAbsolute(-5, 0.5, secondary, desktop);
        var (right, bottom) = InputMapping.ToVirtualDesktopAbsolute(9, 9, secondary, desktop);
        Assert.Equal(0, left);
        // Right edge of the secondary display (pixel -1) must stay left of the primary (pixel 0).
        Assert.True(right < 1280 * 65535 / 3199);
        Assert.True(bottom < 65535);
    }

    [Fact]
    public void RejectsNonFiniteCoordinates() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => InputMapping.ToVirtualDesktopAbsolute(double.NaN, 0, new(0, 0, 10, 10), new(0, 0, 10, 10)));

    [Theory]
    [InlineData("KeyA", 0x1E, false)]
    [InlineData("KeyZ", 0x2C, false)]
    [InlineData("Digit1", 0x02, false)]
    [InlineData("Digit0", 0x0B, false)]
    [InlineData("Enter", 0x1C, false)]
    [InlineData("NumpadEnter", 0x1C, true)]
    [InlineData("Delete", 0x53, true)]
    [InlineData("ControlRight", 0x1D, true)]
    public void MapsAllowListedKeys(string code, int scan, bool extended)
    {
        Assert.True(InputMapping.TryMapKey(code, out var stroke));
        Assert.Equal((ushort)scan, stroke.ScanCode);
        Assert.Equal(extended, stroke.Extended);
    }

    [Theory]
    [InlineData("MetaLeft")]
    [InlineData("MetaRight")]
    [InlineData("Keya")]
    [InlineData("KeyAA")]
    [InlineData("")]
    [InlineData("PrintScreen")]
    public void RefusesKeysOutsideTheAllowList(string code) => Assert.False(InputMapping.TryMapKey(code, out _));
}

public class PortalProtocolTests
{
    [Fact]
    public void ParsesServerSentEvents()
    {
        var parser = new SseParser();
        Assert.Null(parser.Feed(": beamdesk-keepalive"));
        Assert.Null(parser.Feed(""));
        Assert.Null(parser.Feed("event: signal"));
        Assert.Null(parser.Feed("data: {\"a\":1}"));
        var evt = parser.Feed("");
        Assert.Equal(new SseEvent("signal", "{\"a\":1}"), evt);
        parser.Feed("data: x");
        Assert.Equal("message", parser.Feed("")!.Event);
    }

    [Fact]
    public void DeserializesPortalInputEnvelope()
    {
        const string json = "{\"sequence\":3,\"events\":[{\"kind\":\"move\",\"x\":0.25,\"y\":1},{\"kind\":\"key\",\"code\":\"KeyB\",\"down\":true},{\"kind\":\"wheel\",\"deltaX\":0,\"deltaY\":-50}]}";
        var envelope = JsonSerializer.Deserialize<InputEnvelope>(json, PortalClient.JsonOptions)!;
        Assert.Equal(3, envelope.Sequence);
        Assert.Equal(0.25, envelope.Events[0].X);
        Assert.Equal("KeyB", envelope.Events[1].Code);
        Assert.Equal(-50, envelope.Events[2].DeltaY);
    }

    [Theory]
    [InlineData("https://support.example.test/", true)]
    [InlineData("http://127.0.0.1:4173/", true)]
    [InlineData("http://localhost:4173/", true)]
    [InlineData("http://support.example.test/", false)]
    [InlineData("ftp://support.example.test/", false)]
    public void RequiresHttpsExceptForLoopback(string url, bool allowed) =>
        Assert.Equal(allowed, PortalClient.IsAllowedPortal(new Uri(url)));
}

public class CompatibilityTests
{
    [Fact]
    public void RefusesNonInteractiveAndOldWindows()
    {
        Assert.False(WindowsHostCompatibility.Evaluate(true, false, new Version(10, 0, 19045), true, true).CanJoinSupport);
        Assert.False(WindowsHostCompatibility.Evaluate(true, true, new Version(6, 3), true, true).CanJoinSupport);
    }

    [Fact]
    public void WithoutCaptureSupportViewAndControlAreRefused()
    {
        var result = WindowsHostCompatibility.Evaluate(true, true, new Version(10, 0, 19045), false, true);
        Assert.True(result.CanJoinSupport);
        Assert.False(result.CanStartView);
        Assert.False(result.CanStartControl);
    }

    [Fact, Trait("Category", "Desktop")]
    public void ThisMachineSupportsGraphicsCapture() => Assert.True(DisplayCapture.IsSupported());
}

public class CaptureIntegrationTests
{
    [Fact, Trait("Category", "Desktop")]
    public async Task CapturesAndEncodesTheInteractiveDisplay()
    {
        var display = Displays.Enumerate().FirstOrDefault();
        if (display is null || !DisplayCapture.IsSupported()) return; // no interactive desktop (e.g. a service)
        var received = new TaskCompletionSource<CapturedFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (new DisplayCapture(display, 15, frame => received.TrySetResult(frame)))
        {
            var frame = await received.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(frame.Width > 0 && frame.Width % 2 == 0);
            Assert.Equal(frame.Width * frame.Height * 4, frame.Pixels.Length);
            using var encoder = new SIPSorceryMedia.Encoders.VpxVideoEncoder();
            var encoded = encoder.EncodeVideo(frame.Width, frame.Height, frame.Pixels, SIPSorceryMedia.Abstractions.VideoPixelFormatsEnum.Bgra, SIPSorceryMedia.Abstractions.VideoCodecsEnum.VP8);
            Assert.NotNull(encoded);
            Assert.NotEmpty(encoded);
        }
    }
}
