using System.Text.Json.Serialization;

namespace BeamDesk.HostAgent;

/// <summary>One validated remote-input batch relayed by the portal's host-only <c>input</c> event.</summary>
public sealed record InputEnvelope(
    [property: JsonPropertyName("sequence")] long Sequence,
    [property: JsonPropertyName("events")] IReadOnlyList<InputEvent> Events);

public sealed record InputEvent(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("x")] double? X = null,
    [property: JsonPropertyName("y")] double? Y = null,
    [property: JsonPropertyName("button")] string? Button = null,
    [property: JsonPropertyName("down")] bool? Down = null,
    [property: JsonPropertyName("code")] string? Code = null,
    [property: JsonPropertyName("deltaX")] double? DeltaX = null,
    [property: JsonPropertyName("deltaY")] double? DeltaY = null);

public readonly record struct ScreenBounds(int Left, int Top, int Width, int Height);

public readonly record struct KeyStroke(ushort ScanCode, bool Extended);

/// <summary>
/// Pure translation rules for remote input. They contain no Win32 calls so that
/// the mapping, clamping and allow-list can be unit tested on any machine.
/// </summary>
public static class InputMapping
{
    public const int MaxWheelNotches = 10;
    private const int WheelDelta = 120;
    private const double PixelsPerNotch = 100.0;

    /// <summary>
    /// Maps a normalized point on the shared display to SendInput absolute
    /// coordinates (0..65535 across the virtual desktop). Values are clamped to the
    /// shared display, so the operator can never reach another monitor.
    /// </summary>
    public static (int X, int Y) ToVirtualDesktopAbsolute(double x, double y, ScreenBounds shared, ScreenBounds virtualDesktop)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y)) throw new ArgumentOutOfRangeException(nameof(x), "Pointer coordinates must be finite.");
        if (shared.Width <= 0 || shared.Height <= 0 || virtualDesktop.Width <= 0 || virtualDesktop.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(shared), "Display bounds must be positive.");
        x = Math.Clamp(x, 0, 1);
        y = Math.Clamp(y, 0, 1);
        var pixelX = shared.Left + x * (shared.Width - 1);
        var pixelY = shared.Top + y * (shared.Height - 1);
        var absX = (pixelX - virtualDesktop.Left) * 65535.0 / Math.Max(1, virtualDesktop.Width - 1);
        var absY = (pixelY - virtualDesktop.Top) * 65535.0 / Math.Max(1, virtualDesktop.Height - 1);
        return ((int)Math.Round(Math.Clamp(absX, 0, 65535)), (int)Math.Round(Math.Clamp(absY, 0, 65535)));
    }

    /// <summary>Converts browser wheel pixels into bounded Windows wheel units (positive = away from user).</summary>
    public static int ToWheelUnits(double browserDelta)
    {
        if (!double.IsFinite(browserDelta) || browserDelta == 0) return 0;
        var notches = Math.Clamp(browserDelta / PixelsPerNotch, -MaxWheelNotches, MaxWheelNotches);
        var units = (int)Math.Round(-notches * WheelDelta);
        if (units == 0) units = browserDelta > 0 ? -WheelDelta / 4 : WheelDelta / 4;
        return units;
    }

    /// <summary>
    /// Allow-listed <c>KeyboardEvent.code</c> values mapped to Set-1 scan codes.
    /// Codes outside this list are refused rather than guessed. Windows-logo keys
    /// are deliberately absent so the operator cannot open the Start menu or lock
    /// shortcuts; Ctrl+Alt+Del cannot be synthesized by SendInput at all.
    /// </summary>
    public static bool TryMapKey(string code, out KeyStroke stroke)
    {
        stroke = default;
        if (string.IsNullOrEmpty(code)) return false;
        if (code.Length == 4 && code.StartsWith("Key", StringComparison.Ordinal) && code[3] is >= 'A' and <= 'Z')
        {
            stroke = new KeyStroke(LetterScanCodes[code[3] - 'A'], false);
            return true;
        }
        if (code.Length == 6 && code.StartsWith("Digit", StringComparison.Ordinal) && code[5] is >= '0' and <= '9')
        {
            stroke = new KeyStroke(code[5] == '0' ? (ushort)0x0B : (ushort)(0x02 + (code[5] - '1')), false);
            return true;
        }
        if (NamedKeys.TryGetValue(code, out var named)) { stroke = named; return true; }
        return false;
    }

    private static readonly ushort[] LetterScanCodes =
    [
        0x1E, 0x30, 0x2E, 0x20, 0x12, 0x21, 0x22, 0x23, 0x17, 0x24, 0x25, 0x26, 0x32,
        0x31, 0x18, 0x19, 0x10, 0x13, 0x1F, 0x14, 0x16, 0x2F, 0x11, 0x2D, 0x15, 0x2C,
    ];

    private static readonly Dictionary<string, KeyStroke> NamedKeys = new(StringComparer.Ordinal)
    {
        ["Escape"] = new(0x01, false), ["Minus"] = new(0x0C, false), ["Equal"] = new(0x0D, false),
        ["Backspace"] = new(0x0E, false), ["Tab"] = new(0x0F, false), ["BracketLeft"] = new(0x1A, false),
        ["BracketRight"] = new(0x1B, false), ["Enter"] = new(0x1C, false), ["ControlLeft"] = new(0x1D, false),
        ["Semicolon"] = new(0x27, false), ["Quote"] = new(0x28, false), ["Backquote"] = new(0x29, false),
        ["ShiftLeft"] = new(0x2A, false), ["Backslash"] = new(0x2B, false), ["Comma"] = new(0x33, false),
        ["Period"] = new(0x34, false), ["Slash"] = new(0x35, false), ["ShiftRight"] = new(0x36, false),
        ["NumpadMultiply"] = new(0x37, false), ["AltLeft"] = new(0x38, false), ["Space"] = new(0x39, false),
        ["CapsLock"] = new(0x3A, false), ["F1"] = new(0x3B, false), ["F2"] = new(0x3C, false),
        ["F3"] = new(0x3D, false), ["F4"] = new(0x3E, false), ["F5"] = new(0x3F, false),
        ["F6"] = new(0x40, false), ["F7"] = new(0x41, false), ["F8"] = new(0x42, false),
        ["F9"] = new(0x43, false), ["F10"] = new(0x44, false), ["NumLock"] = new(0x45, false),
        ["ScrollLock"] = new(0x46, false), ["Numpad7"] = new(0x47, false), ["Numpad8"] = new(0x48, false),
        ["Numpad9"] = new(0x49, false), ["NumpadSubtract"] = new(0x4A, false), ["Numpad4"] = new(0x4B, false),
        ["Numpad5"] = new(0x4C, false), ["Numpad6"] = new(0x4D, false), ["NumpadAdd"] = new(0x4E, false),
        ["Numpad1"] = new(0x4F, false), ["Numpad2"] = new(0x50, false), ["Numpad3"] = new(0x51, false),
        ["Numpad0"] = new(0x52, false), ["NumpadDecimal"] = new(0x53, false), ["IntlBackslash"] = new(0x56, false),
        ["F11"] = new(0x57, false), ["F12"] = new(0x58, false),
        ["NumpadEnter"] = new(0x1C, true), ["ControlRight"] = new(0x1D, true), ["NumpadDivide"] = new(0x35, true),
        ["AltRight"] = new(0x38, true), ["Home"] = new(0x47, true), ["ArrowUp"] = new(0x48, true),
        ["PageUp"] = new(0x49, true), ["ArrowLeft"] = new(0x4B, true), ["ArrowRight"] = new(0x4D, true),
        ["End"] = new(0x4F, true), ["ArrowDown"] = new(0x50, true), ["PageDown"] = new(0x51, true),
        ["Insert"] = new(0x52, true), ["Delete"] = new(0x53, true), ["ContextMenu"] = new(0x5D, true),
    };
}
