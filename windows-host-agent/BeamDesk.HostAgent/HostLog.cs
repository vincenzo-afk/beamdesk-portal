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

/// <summary>Forwards SIPSorcery's ICE/DTLS logging to the host log when BEAMDESK_HOST_LOG_VERBOSE=1.</summary>
public sealed class HostLogLoggerFactory : Microsoft.Extensions.Logging.ILoggerFactory
{
    public static void InstallIfRequested()
    {
        if (Environment.GetEnvironmentVariable("BEAMDESK_HOST_LOG_VERBOSE") == "1")
            SIPSorcery.LogFactory.Set(new HostLogLoggerFactory());
    }

    public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => new Logger(categoryName);
    public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider) { }
    public void Dispose() { }

    private sealed class Logger(string category) : Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => level >= Microsoft.Extensions.Logging.LogLevel.Debug;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = formatter(state, exception);
            // Never record SDP bodies or credentials even in verbose mode.
            if (text.Contains("a=ice-pwd", StringComparison.Ordinal) || text.Contains("credential", StringComparison.OrdinalIgnoreCase)) return;
            HostLog.Write($"[{level}] {category.Split('.').Last()}: {text}");
        }
    }
}
