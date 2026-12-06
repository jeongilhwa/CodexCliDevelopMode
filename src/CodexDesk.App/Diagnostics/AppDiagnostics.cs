using Microsoft.Extensions.Logging;
using System.Runtime.CompilerServices;

namespace CodexDesk.Diagnostics;

/// <summary>Provides persistent failure logging and process-level exception capture for CodexDesk.</summary>
public static class AppDiagnostics
{
    private static readonly object Sync = new();
    private static ILoggerFactory? _loggerFactory;
    private static bool _handlersRegistered;

    /// <summary>Gets the directory containing daily application logs.</summary>
    public static string LogDirectory => AppFileLoggerProvider.DefaultLogDirectory;

    /// <summary>Connects diagnostics to the configured application logging pipeline.</summary>
    /// <param name="loggerFactory">The application's logger factory.</param>
    public static void Initialize(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        lock (Sync)
        {
            _loggerFactory = loggerFactory;
            if (_handlersRegistered) return;

            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                var exception = args.ExceptionObject as Exception
                    ?? new InvalidOperationException($"Unhandled runtime exception: {args.ExceptionObject}");
                LogFailure("Runtime", "AppDomain.UnhandledException", exception);
            };
            TaskScheduler.UnobservedTaskException += (_, args) =>
                LogFailure("Runtime", "TaskScheduler.UnobservedTaskException", args.Exception);
            _handlersRegistered = true;
        }
    }

    /// <summary>Writes an exception with its feature and operation context.</summary>
    /// <param name="category">The feature or component where the failure occurred.</param>
    /// <param name="operation">A short description of the failed operation.</param>
    /// <param name="exception">The exception to record.</param>
    public static void LogFailure(
        string category,
        string operation,
        Exception exception,
        [CallerFilePath] string sourceFile = "",
        [CallerLineNumber] int sourceLine = 0)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Write(LogLevel.Error, category, exception, "{Operation} failed at {SourceFile}:{SourceLine}.",
            operation, Path.GetFileName(sourceFile), sourceLine);
    }

    /// <summary>Writes a warning for a recoverable feature failure.</summary>
    /// <param name="category">The feature or component where the issue occurred.</param>
    /// <param name="operation">A short description of the issue.</param>
    /// <param name="exception">The exception to record, when available.</param>
    public static void LogWarning(
        string category,
        string operation,
        Exception? exception = null,
        [CallerFilePath] string sourceFile = "",
        [CallerLineNumber] int sourceLine = 0) =>
        Write(LogLevel.Warning, category, exception, "{Operation} at {SourceFile}:{SourceLine}.",
            operation, Path.GetFileName(sourceFile), sourceLine);

    private static void Write(
        LogLevel level,
        string category,
        Exception? exception,
        string message,
        string operation,
        string sourceFile,
        int sourceLine)
    {
        try
        {
            var factory = Volatile.Read(ref _loggerFactory);
            if (factory is not null)
            {
                factory.CreateLogger(category).Log(level, exception, message, operation, sourceFile, sourceLine);
                return;
            }

            System.Diagnostics.Debug.WriteLine($"[{level}] [{category}] {operation}: {exception}");
        }
        catch (Exception loggingException)
        {
            System.Diagnostics.Debug.WriteLine($"Diagnostics logging failed: {loggingException}");
        }
    }
}
