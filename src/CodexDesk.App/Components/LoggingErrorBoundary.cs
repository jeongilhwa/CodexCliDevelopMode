using CodexDesk.Diagnostics;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace CodexDesk.Components;

/// <summary>Captures unhandled route and component errors in the persistent application log.</summary>
public sealed class LoggingErrorBoundary : ErrorBoundary
{
    /// <inheritdoc />
    protected override Task OnErrorAsync(Exception exception)
    {
        AppDiagnostics.LogFailure("CodexDesk.UI", "Unhandled component error", exception);
        return Task.CompletedTask;
    }
}
