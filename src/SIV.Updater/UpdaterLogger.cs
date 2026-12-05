using System.Globalization;
using System.Text;

namespace SIV.Updater;

internal sealed class UpdaterLogger : IDisposable
{
    internal const int MaxRetainedLogs = 10;

    private StreamWriter? _writer;
    private readonly bool _writeToConsole;

    public string? LogFilePath { get; }

    private UpdaterLogger(StreamWriter? writer, string? logFilePath, bool writeToConsole)
    {
        _writer = writer;
        LogFilePath = logFilePath;
        _writeToConsole = writeToConsole;
    }

    internal static UpdaterLogger Create(
        string logDir,
        int? processId = null,
        DateTime? utcNow = null,
        int maxRetainedLogs = MaxRetainedLogs,
        bool writeToConsole = true)
    {
        try
        {
            Directory.CreateDirectory(logDir);
            PruneOldLogs(logDir, maxRetainedLogs);

            var pid = processId ?? Environment.ProcessId;
            var timestamp = (utcNow ?? DateTime.UtcNow).ToString("yyyy-MM-dd_HH-mm-ss-fff", CultureInfo.InvariantCulture);

            for (var attempt = 0; attempt < 16; attempt++)
            {
                var suffix = attempt == 0 ? string.Empty : $"-{attempt}";
                var candidate = Path.Combine(logDir, $"updater-{timestamp}-{pid}{suffix}.log");
                try
                {
                    var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                    var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                    {
                        AutoFlush = true
                    };
                    return new UpdaterLogger(writer, candidate, writeToConsole);
                }
                catch (IOException) when (attempt < 15)
                {
                    // Collision within the same millisecond/PID — retry with suffix.
                }
            }
        }
        catch
        {
            // Fall back to console-only logging so file-system issues never abort an update.
        }

        return new UpdaterLogger(null, null, writeToConsole);
    }

    internal static void PruneOldLogs(string logDir, int maxRetained)
    {
        try
        {
            if (!Directory.Exists(logDir))
                return;

            var logFiles = Directory.GetFiles(logDir, "updater-*.log")
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .ThenByDescending(info => info.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(Math.Max(0, maxRetained - 1))
                .ToArray();

            foreach (var oldLog in logFiles)
                ReleaseInstaller.TryDeleteFile(oldLog.FullName);
        }
        catch
        {
            // Best-effort log pruning.
        }
    }

    public void Log(string message)
    {
        var line = $"[{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)}] {message}";
        if (_writeToConsole)
        {
            try
            {
                Console.WriteLine(line);
            }
            catch
            {
                // Ignore console write errors in detached sessions.
            }
        }

        try
        {
            _writer?.WriteLine(line);
        }
        catch
        {
            // Never let log I/O abort an active update.
        }
    }

    public void Dispose()
    {
        var writer = Interlocked.Exchange(ref _writer, null);
        if (writer is null)
            return;

        try
        {
            writer.Dispose();
        }
        catch
        {
            // Best-effort flush/close.
        }
    }
}
