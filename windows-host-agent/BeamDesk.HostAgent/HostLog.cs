global using System.IO;
namespace BeamDesk.HostAgent;

/// <summary>
/// Opt-in diagnostics. Set BEAMDESK_HOST_LOG to a file path to record connection
/// steps. Session tokens, SDP bodies and input contents are never written.
/// </summary>
public static class HostLog
{
    private static readonly string? Path = Environment.GetEnvironmentVariable("BEAMDESK_HOST_LOG");
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        if (string.IsNullOrWhiteSpace(Path)) return;
        lock (Gate)
        {
            try { File.AppendAllText(Path, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}"); } catch { }
        }
    }
}
