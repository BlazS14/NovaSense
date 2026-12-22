using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading.Channels;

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

/// <summary>
/// Lock-free, non-blocking logger with an in-memory ring buffer and a lazy single-stream
/// background disk writer so real-time HID / USB / audio threads never perform disk I/O.
/// </summary>
public static class NovaLog
{
    private const int MaxRingEntries = 400;
    private const long MaxLogBytes = 4 * 1024 * 1024;

    private static readonly ConcurrentQueue<LogEntry> Ring = new();
    private static readonly Channel<string> DiskQueue = Channel.CreateBounded<string>(new BoundedChannelOptions(1024)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.DropOldest
    });

    private static readonly object PathLock = new();
    private static string? _logFilePath;
    private static int _writerStarted;
    private static int _pendingFlushCount;

    public static event Action<LogEntry>? EntryAdded;

    public static string DefaultLogDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NovaSense");

    public static string LogFilePath => _logFilePath ?? Path.Combine(DefaultLogDirectory, "novasense.log");

    public static void Initialize(string? customPath = null)
    {
        lock (PathLock)
        {
            _logFilePath = customPath ?? Path.Combine(DefaultLogDirectory, "novasense.log");
            var dir = Path.GetDirectoryName(_logFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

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

        EnsureWriterStarted();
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

        EnsureWriterStarted();
        Interlocked.Increment(ref _pendingFlushCount);
        if (!DiskQueue.Writer.TryWrite(entry.ToString()))
            Interlocked.Decrement(ref _pendingFlushCount);

        try
        {
            EntryAdded?.Invoke(entry);
        }
        catch
        {
            // Ignore subscriber errors.
        }
    }

    /// <summary>
    /// Drains any queued log lines to disk cleanly (called on graceful app shutdown).
    /// </summary>
    public static void Flush(int timeoutMs = 500)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Volatile.Read(ref _pendingFlushCount) > 0 && Environment.TickCount64 < deadline)
            Thread.Sleep(5);
    }

    public static IReadOnlyList<LogEntry> Snapshot() => Ring.ToArray();

    private static void EnsureWriterStarted()
    {
        if (Interlocked.Exchange(ref _writerStarted, 1) != 0)
            return;

        var thread = new Thread(DiskWriterLoop)
        {
            Name = "NovaLog-DiskWriter",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal
        };
        thread.Start();
    }

    private static void DiskWriterLoop()
    {
        var reader = DiskQueue.Reader;
        var batch = new StringBuilder(1024);

        while (true)
        {
            try
            {
                // Sleeps with 0% CPU until at least one log line arrives.
                if (!reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
                    return;

                // Small coalesce window (15ms) when bursts happen, zero CPU when idle.
                int count = 0;
                batch.Clear();
                while (reader.TryRead(out var line))
                {
                    batch.AppendLine(line);
                    count++;
                    if (count >= 64)
                        break;
                }

                if (count > 0)
                {
                    try
                    {
                        string path;
                        lock (PathLock) { path = LogFilePath; }
                        var dir = Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                            Directory.CreateDirectory(dir);
                        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite, 4096);
                        using var sw = new StreamWriter(fs, Encoding.UTF8);
                        sw.Write(batch.ToString());
                    }
                    catch
                    {
                        // Never throw from background logging.
                    }
                    finally
                    {
                        Interlocked.Add(ref _pendingFlushCount, -count);
                    }
                }
            }
            catch
            {
                Thread.Sleep(250);
            }
        }
    }
}
