using System.Collections.Concurrent;

using Microsoft.Extensions.Logging;

namespace P2PSwarmMonitorPlugin.Services;

public record WarningLine(DateTime RealUtc, string Level, string Source, string Message);

/// <summary>The latest warnings and errors of this node (ring of 200), for the monitor.</summary>
public class RecentWarnings
{
    private readonly ConcurrentQueue<WarningLine> _lines = new();
    public long Total;

    public void Add(WarningLine line)
    {
        _lines.Enqueue(line);
        Interlocked.Increment(ref Total);
        while (_lines.Count > 200 && _lines.TryDequeue(out _)) { }
    }

    public List<WarningLine> Latest(int n) => _lines.Reverse().Take(n).ToList();
}

public class RecentWarningsLoggerProvider : ILoggerProvider
{
    private readonly RecentWarnings _sink;
    public RecentWarningsLoggerProvider(RecentWarnings sink) => _sink = sink;
    public ILogger CreateLogger(string categoryName) => new Logger(_sink, categoryName);
    public void Dispose() { }

    private sealed class Logger : ILogger
    {
        private readonly RecentWarnings _sink;
        private readonly string _source;
        public Logger(RecentWarnings sink, string category)
        {
            _sink = sink;
            int i = category.LastIndexOf('.');
            _source = i >= 0 ? category[(i + 1)..] : category;
        }
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel < LogLevel.Warning) return;
            string msg = formatter(state, exception);
            if (msg.Length > 400) msg = msg[..400] + "…";
            _sink.Add(new WarningLine(DateTime.UtcNow, logLevel.ToString(), _source, msg));
        }
    }

    private sealed class NullScope : IDisposable { public static readonly NullScope Instance = new(); public void Dispose() { } }
}
