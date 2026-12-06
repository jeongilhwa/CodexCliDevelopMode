using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace CodexDesk.Diagnostics;

/// <summary>Writes warning and error logs to daily files in the application's local data directory.</summary>
public sealed class AppFileLoggerProvider(string logDirectory) : ILoggerProvider
{
    private const long MaximumFileSize = 5 * 1024 * 1024;
    private const int RetainedFileCount = 3;
    private static readonly Regex SensitiveValuePattern = new(
        @"(?i)(password|passwd|client_secret|access_token|refresh_token|authorization|cookie)(\s*[:=]\s*)([^\r\n]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex UrlQueryPattern = new(
        @"([?&][^=\s&]+)=([^&\s]+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly object _sync = new();
    private bool _disposed;

    /// <summary>Gets the default directory used for application logs.</summary>
    public static string DefaultLogDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexDesk", "Logs");

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
        }
    }

    private void Write(string category, LogLevel level, EventId eventId, string message, Exception? exception)
    {
        if (level < LogLevel.Warning || level == LogLevel.None)
        {
            return;
        }

        var entry = new StringBuilder()
            .Append(DateTimeOffset.Now.ToString("O"))
            .Append(" [").Append(level).Append("] [").Append(category).Append(']')
            .Append(" [Event ").Append(eventId.Id).Append("] ")
            .Append(Redact(message));

        if (exception is not null)
        {
            AppendException(entry, exception);
        }

        entry.AppendLine();
        lock (_sync)
        {
            if (_disposed) return;

            try
            {
                Directory.CreateDirectory(logDirectory);
                var path = GetCurrentLogPath();
                RotateIfNeeded(path);
                File.AppendAllText(path, entry.ToString(), Encoding.UTF8);
            }
            catch (Exception writeException)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to write CodexDesk log: {writeException}");
            }
        }
    }

    private string GetCurrentLogPath() => Path.Combine(logDirectory, $"codexdesk-{DateTime.Now:yyyyMMdd}.log");

    private static void AppendException(StringBuilder entry, Exception exception)
    {
        entry.AppendLine().Append(exception.GetType().FullName).Append(": ").Append(Redact(exception.Message));
        if (!string.IsNullOrWhiteSpace(exception.StackTrace))
        {
            entry.AppendLine().Append(Redact(exception.StackTrace));
        }

        if (exception.InnerException is not null)
        {
            entry.AppendLine("Inner exception:");
            AppendException(entry, exception.InnerException);
        }
    }

    private static string Redact(string value)
    {
        var redacted = SensitiveValuePattern.Replace(value, "$1$2[REDACTED]");
        return UrlQueryPattern.Replace(redacted, "$1=[REDACTED]");
    }

    private void RotateIfNeeded(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length < MaximumFileSize) return;

        var oldest = $"{path}.{RetainedFileCount}";
        if (File.Exists(oldest)) File.Delete(oldest);
        for (var index = RetainedFileCount - 1; index >= 1; index--)
        {
            var source = $"{path}.{index}";
            if (File.Exists(source)) File.Move(source, $"{path}.{index + 1}");
        }

        File.Move(path, $"{path}.1");
    }

    private sealed class FileLogger(AppFileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning && logLevel != LogLevel.None;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            ArgumentNullException.ThrowIfNull(formatter);
            provider.Write(category, logLevel, eventId, formatter(state, exception), exception);
        }
    }
}
