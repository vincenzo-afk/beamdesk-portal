using System.Runtime.InteropServices;

namespace BeamDesk.HostAgent;

public enum MouseButton { Left, Middle, Right }

/// <summary>The side-effecting half of remote input, separated so the controller can be tested.</summary>
public interface IInputSink
{
    void MoveAbsolute(int x, int y);
    void Button(MouseButton button, bool down);
    void Key(KeyStroke key, bool down);
    void Wheel(int vertical, int horizontal);
}

/// <summary>
/// Applies portal input envelopes only while the local person has granted
/// control. It tracks every held key and button so a pause, a revoke or the end
/// of a session releases them instead of leaving the desktop with a stuck key.
/// </summary>
public sealed class RemoteInputController
{
    private readonly IInputSink _sink;
    private readonly ScreenBounds _shared;
    private readonly ScreenBounds _virtualDesktop;
    private readonly HashSet<KeyStroke> _heldKeys = [];
    private readonly HashSet<MouseButton> _heldButtons = [];
    private long _lastSequence = -1;
    private bool _enabled;

    public RemoteInputController(IInputSink sink, ScreenBounds shared, ScreenBounds virtualDesktop)
    {
        _sink = sink;
        _shared = shared;
        _virtualDesktop = virtualDesktop;
    }

    public bool Enabled => _enabled;
    public int HeldCount => _heldKeys.Count + _heldButtons.Count;

    public void Enable() => _enabled = true;

    /// <summary>Stops accepting input and releases everything the operator is holding.</summary>
    public void Disable()
    {
        _enabled = false;
        ReleaseAll();
    }

    /// <returns>The number of events injected; zero when input is disabled or the batch is stale.</returns>
    public int Apply(InputEnvelope envelope)
    {
        if (!_enabled) return 0;
        if (envelope.Sequence <= _lastSequence) return 0;
        _lastSequence = envelope.Sequence;
        var applied = 0;
        foreach (var e in envelope.Events)
        {
            if (ApplyOne(e)) applied++;
        }
        return applied;
    }

    private bool ApplyOne(InputEvent e)
    {
        switch (e.Kind)
        {
            case "move" when e.X is { } x && e.Y is { } y && double.IsFinite(x) && double.IsFinite(y):
                var (ax, ay) = InputMapping.ToVirtualDesktopAbsolute(x, y, _shared, _virtualDesktop);
                _sink.MoveAbsolute(ax, ay);
                return true;
            case "button" when e.Down is { } down && TryButton(e.Button, out var button):
                if (down == _heldButtons.Contains(button)) return false;
                if (down) _heldButtons.Add(button); else _heldButtons.Remove(button);
                _sink.Button(button, down);
                return true;
            case "key" when e.Down is { } keyDown && e.Code is { } code && InputMapping.TryMapKey(code, out var stroke):
                if (!keyDown && !_heldKeys.Contains(stroke)) return false;
                if (keyDown) _heldKeys.Add(stroke); else _heldKeys.Remove(stroke);
                _sink.Key(stroke, keyDown);
                return true;
            case "wheel" when e.DeltaX is { } dx && e.DeltaY is { } dy:
                var vertical = InputMapping.ToWheelUnits(dy);
                var horizontal = -InputMapping.ToWheelUnits(dx);
                if (vertical == 0 && horizontal == 0) return false;
                _sink.Wheel(vertical, horizontal);
                return true;
            default:
                return false;
        }
    }

    private static bool TryButton(string? name, out MouseButton button)
    {
        button = name switch { "left" => MouseButton.Left, "middle" => MouseButton.Middle, "right" => MouseButton.Right, _ => (MouseButton)(-1) };
        return (int)button >= 0;
    }

    public void ReleaseAll()
    {
        foreach (var key in _heldKeys) _sink.Key(key, false);
        foreach (var button in _heldButtons) _sink.Button(button, false);
        _heldKeys.Clear();
        _heldButtons.Clear();
    }
}

/// <summary>Win32 <c>SendInput</c> into the interactive desktop of the signed-in user.</summary>
public sealed class Win32InputSink : IInputSink
{
    private const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
        MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010, MOUSEEVENTF_MIDDLEDOWN = 0x0020,
        MOUSEEVENTF_MIDDLEUP = 0x0040, MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x01000,
        MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_SCANCODE = 0x0008;

    public void MoveAbsolute(int x, int y) => SendMouse(x, y, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);

    public void Button(MouseButton button, bool down) => SendMouse(0, 0, 0, button switch
    {
        MouseButton.Left => down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP,
        MouseButton.Right => down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP,
        _ => down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP,
    });

    public void Wheel(int vertical, int horizontal)
    {
        if (vertical != 0) SendMouse(0, 0, vertical, MOUSEEVENTF_WHEEL);
        if (horizontal != 0) SendMouse(0, 0, horizontal, MOUSEEVENTF_HWHEEL);
    }

    public void Key(KeyStroke key, bool down)
    {
        var flags = KEYEVENTF_SCANCODE | (key.Extended ? KEYEVENTF_EXTENDEDKEY : 0) | (down ? 0 : KEYEVENTF_KEYUP);
        var input = new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = key.ScanCode, dwFlags = flags } } };
        Send(input);
    }

    private static void SendMouse(int x, int y, int data, uint flags)
    {
        var input = new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dx = x, dy = y, mouseData = data, dwFlags = flags } } };
        Send(input);
    }

    private static void Send(INPUT input)
    {
        if (SendInput(1, [input], Marshal.SizeOf<INPUT>()) != 1)
            throw new InvalidOperationException("Windows refused the remote input (for example a higher-privilege window has focus).");
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion u; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx; public int dy; public int mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }
}
