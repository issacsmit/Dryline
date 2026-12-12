using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Dryline.Core.Abstractions;

namespace Dryline.Platform.Logging;

public sealed class FileAppLogger : IAppLogger
{
    private const int FileLimitBytes = 1024 * 1024;
    private const int RetentionDays = 7;
    private readonly object _sync = new();
    private readonly string _logDirectory;
    private DateTime _lastCleanupDate;
    private volatile bool _disabled;

    public FileAppLogger(string? logDirectory = null)
    {
        _logDirectory = logDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Dryline",
            "logs");
    }

    public string LogFilePath => PathFor(DateTime.Today);

    private string PathFor(DateTime day) => Path.Combine(_logDirectory,
        day.ToString("'dryline-'yyyyMMdd'.log'", CultureInfo.InvariantCulture));

    public void Disable()
    {
        lock (_sync)
        {
            _disabled = true;
        }
    }

    public void Info(string category, string message) => Write("INFO", category, message, null);
    public void Warn(string category, string message) => Write("WARN", category, message, null);
    public void Error(string category, string message, Exception? exception = null) => Write("ERROR", category, message, exception);

    private void Write(string level, string category, string message, Exception? exception)
    {
        if (_disabled) return;
        var now = DateTimeOffset.Now;
        var sb = new StringBuilder();
        sb.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture));
        sb.Append(" [").Append(level).Append("] [").Append(category).Append("] ").Append(message);
        if (exception is not null)
        {
            sb.AppendLine();
            sb.Append(exception);
        }
        // Leave room for the trailing newline even with multi-byte characters.
        if (sb.Length > FileLimitBytes / 4)
        {
            sb.Length = FileLimitBytes / 4;
            if (char.IsHighSurrogate(sb[^1])) sb.Length--;
            sb.Append(" [truncated]");
        }
        var entry = sb.AppendLine().ToString();
        var path = PathFor(now.Date);

        lock (_sync)
        {
            if (_disabled) return;
            try
            {
                Directory.CreateDirectory(_logDirectory);
                var current = new FileInfo(path);
                if (current.Exists && current.Length + Encoding.UTF8.GetByteCount(entry) > FileLimitBytes)
                {
                    var previous = Path.ChangeExtension(path, "1.log");
                    if (File.Exists(previous))
                    {
                        File.Move(previous, Path.ChangeExtension(path, "2.log"), overwrite: true);
                    }
                    File.Move(path, previous);
                }
                File.AppendAllText(path, entry, Encoding.UTF8);

                if (_lastCleanupDate != now.Date)
                {
                    _lastCleanupDate = now.Date;
                    PruneExpiredLogs(now.Date);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Dryline could not write to {path}: {ex.Message}");
                Trace.WriteLine(entry);
            }
        }
    }

    private void PruneExpiredLogs(DateTime today)
    {
        var cutoff = today.AddDays(-RetentionDays);
        foreach (var file in Directory.EnumerateFiles(_logDirectory, "dryline-*.log"))
        {
            var name = Path.GetFileName(file);
            // Only the exact names emitted by this logger are eligible for deletion.
            if (name.Length < 20 || name[16..] is not (".log" or ".1.log" or ".2.log") ||
                !DateTime.TryParseExact(name.AsSpan(8, 8), "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var day) || day > cutoff)
            {
                continue;
            }

            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace.WriteLine($"Dryline could not prune {name}: {ex.Message}");
            }
        }
    }
}
