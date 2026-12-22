using System.Collections.Concurrent;
using System.Text;
using BluetoothManager.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace BluetoothManager.Infrastructure.Logging;

/// <summary>
/// Thread-safe daily rolling file logger implementing ILoggerProvider and ILogManager.
/// Supports clearing logs cleanly from the Settings UI.
/// </summary>
public sealed class RollingFileLoggerProvider : ILoggerProvider, ILogManager
{
    private readonly ConcurrentDictionary<string, RollingFileLogger> _loggers = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _writeLock = new();
    private readonly LogLevel _minLevel;
    private readonly int _retentionDays;

    public string LogDirectory { get; }

    public RollingFileLoggerProvider(string logDirectory, LogLevel minLevel = LogLevel.Information, int retentionDays = 14)
    {
        LogDirectory = logDirectory;
        _minLevel = minLevel;
        _retentionDays = retentionDays;
        Directory.CreateDirectory(logDirectory);
        PruneOldLogs();
    }

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new RollingFileLogger(name, _minLevel, WriteEntry));

    private void WriteEntry(string line)
    {
        lock (_writeLock)
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                var file = Path.Combine(LogDirectory, $"btmanager-{DateTime.UtcNow:yyyy-MM-dd}.log");
                File.AppendAllText(file, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Logging must never crash the host process
            }
        }
    }

    public Task ClearLogsAsync(CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            lock (_writeLock)
            {
                if (!Directory.Exists(LogDirectory))
                {
                    return;
                }

                foreach (var file in Directory.GetFiles(LogDirectory, "*.log"))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch
                    {
                        try
                        {
                            File.WriteAllText(file, string.Empty);
                        }
                        catch
                        {
                            // Ignore locked files
                        }
                    }
                }
            }
        }, cancellationToken);
    }

    public Task<IReadOnlyList<string>> ReadRecentLogLinesAsync(int maxLines = 250, CancellationToken cancellationToken = default)
    {
        return Task.Run<IReadOnlyList<string>>(() =>
        {
            lock (_writeLock)
            {
                if (!Directory.Exists(LogDirectory))
                {
                    return Array.Empty<string>();
                }

                var latest = Directory.GetFiles(LogDirectory, "*.log")
                    .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();

                if (latest is null || !File.Exists(latest))
                {
                    return Array.Empty<string>();
                }

                var lines = File.ReadAllLines(latest);
                return lines.TakeLast(Math.Clamp(maxLines, 1, 2000)).ToList();
            }
        }, cancellationToken);
    }

    private void PruneOldLogs()
    {
        try
        {
            var cutoff = DateTime.UtcNow.AddDays(-_retentionDays);
            foreach (var file in Directory.GetFiles(LogDirectory, "btmanager-*.log"))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    public void Dispose()
    {
        _loggers.Clear();
    }

    private sealed class RollingFileLogger(
        string categoryName,
        LogLevel minLevel,
        Action<string> writeAction) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minLevel && logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var message = formatter(state, exception);
            var shortCat = categoryName.Contains('.') ? categoryName[(categoryName.LastIndexOf('.') + 1)..] : categoryName;
            var levelTag = logLevel switch
            {
                LogLevel.Trace => "TRC",
                LogLevel.Debug => "DBG",
                LogLevel.Information => "INF",
                LogLevel.Warning => "WRN",
                LogLevel.Error => "ERR",
                LogLevel.Critical => "CRT",
                _ => "LOG"
            };

            var sb = new StringBuilder();
            sb.Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"));
            sb.Append(" [").Append(levelTag).Append("] ");
            sb.Append('[').Append(shortCat).Append("] ");
            sb.Append(message);

            if (exception is not null)
            {
                sb.Append(" | ").Append(exception.GetType().Name).Append(": ").Append(exception.Message);
            }

            writeAction(sb.ToString());
        }
    }
}
