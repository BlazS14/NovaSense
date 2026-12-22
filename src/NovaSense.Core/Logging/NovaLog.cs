using System.Collections.Concurrent;
using System.IO;

namespace NovaSense.Core.Logging;

public enum LogLevel
{
    Debug,
    Info,
    Warn,
    Error
}

public sealed record LogEntry(DateTime Timestamp, LogLevel Level, string Message)
{
    public override string ToString() =>
        $"[{Timestamp:HH:mm:ss.fff}] [{Level.ToString().ToUpperInvariant(),-5}] {Message}";
}

public static class NovaLog
{
    private const int MaxRingEntries = 400;
    private const long MaxLogBytes = 4 * 1024 * 1024;

    private static readonly object FileLock = new();
    private static readonly ConcurrentQueue<LogEntry> Ring = new();
    private static string? _logFilePath;

    public static event Action<LogEntry>? EntryAdded;

    public static string DefaultLogDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NovaSense");

    public static string LogFilePath => _logFilePath ?? Path.Combine(DefaultLogDirectory, "novasense.log");

    public static void Initialize(string? customPath = null)
    {
        _logFilePath = customPath ?? Path.Combine(DefaultLogDirectory, "novasense.log");
        var dir = Path.GetDirectoryName(_logFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        lock (FileLock)
        {
            try
            {
                if (File.Exists(_logFilePath) && new FileInfo(_logFilePath).Length > MaxLogBytes)
                {
                    var old = _logFilePath + ".old";
                    File.Move(_logFilePath, old, overwrite: true);
                }
            }
            catch
            {
                // Ignore rotation errors.
            }
        }
    }

    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Warn(string message) => Write(LogLevel.Warn, message);
    public static void Error(string message) => Write(LogLevel.Error, message);
    public static void Debug(string message) => Write(LogLevel.Debug, message);

    public static void Write(LogLevel level, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, message);
        Ring.Enqueue(entry);
        while (Ring.Count > MaxRingEntries && Ring.TryDequeue(out _)) { }

        lock (FileLock)
        {
            try
            {
                var path = LogFilePath;
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.AppendAllText(path, entry + Environment.NewLine);
            }
            catch
            {
                // Never throw from logging.
            }
        }

        try
        {
            EntryAdded?.Invoke(entry);
        }
        catch
        {
            // Ignore subscriber errors.
        }
    }

    public static IReadOnlyList<LogEntry> Snapshot() => Ring.ToArray();
}
