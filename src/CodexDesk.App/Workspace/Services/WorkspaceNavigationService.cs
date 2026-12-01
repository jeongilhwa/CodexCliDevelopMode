namespace CodexDesk.Services;

/// <summary>Coordinates workspace requests raised by the Blazor shell and handled by the native MAUI host.</summary>
public sealed class WorkspaceNavigationService
{
    private string? _pendingSettingsTab;
    private string _workspaceRoute = "/";
    private (WorkspaceDestination Destination, string Route)? _accountReturn;

    internal const string AccountRoute = "/login";

    /// <summary>Gets the workspace most recently requested by the shell.</summary>
    public WorkspaceDestination CurrentDestination { get; private set; } = WorkspaceDestination.Codex;

    /// <summary>Occurs when the Blazor shell requests a native workspace panel.</summary>
    public event EventHandler<WorkspaceDestination>? DestinationRequested;

    /// <summary>Occurs when the sidebar requests navigation in the main Blazor content view.</summary>
    public event EventHandler<string>? ContentRouteRequested;

    /// <summary>Occurs when the main content view should open its settings dialog.</summary>
    public event EventHandler? SettingsRequested;

    /// <summary>Requests that the native host display a workspace destination.</summary>
    /// <param name="destination">The destination to display.</param>
    public void Request(WorkspaceDestination destination)
    {
        CurrentDestination = destination;
        DestinationRequested?.Invoke(this, destination);
    }

    /// <summary>Requests a destination and navigation in the separate main BlazorWebView.</summary>
    /// <param name="destination">The workspace destination to display.</param>
    /// <param name="route">The route to load in the main content view.</param>
    public void RequestContentRoute(WorkspaceDestination destination, string route)
    {
        Request(destination);
        ContentRouteRequested?.Invoke(this, route);
    }

    /// <summary>Opens the account page and remembers the workspace to return to.</summary>
    public void OpenAccount()
    {
        if (CurrentDestination != WorkspaceDestination.Account)
            _accountReturn = (CurrentDestination, _workspaceRoute);
        RequestContentRoute(WorkspaceDestination.Account, AccountRoute);
    }

    /// <summary>Returns from the account page to the previous workspace and content route.</summary>
    public void ReturnFromAccount()
    {
        var previous = _accountReturn ?? (WorkspaceDestination.Codex, "/");
        _accountReturn = null;
        RequestContentRoute(previous.Destination, previous.Route);
    }

    internal static bool IsAccountRoute(string route) =>
        string.Equals(route.Split('?', '#')[0].TrimEnd('/'), AccountRoute, StringComparison.OrdinalIgnoreCase);

    // The content WebView can navigate independently through links and browser history.
    internal void ObserveContentRoute(string route)
    {
        if (IsAccountRoute(route))
        {
            if (CurrentDestination != WorkspaceDestination.Account)
            {
                _accountReturn = (CurrentDestination, _workspaceRoute);
                Request(WorkspaceDestination.Account);
            }
            return;
        }
        _workspaceRoute = route;
        if (CurrentDestination == WorkspaceDestination.Account)
        {
            _accountReturn = null;
            Request(WorkspaceDestination.Codex);
        }
    }

    /// <summary>Shows the chat workspace and requests a settings tab there.</summary>
    /// <param name="tab">Settings tab to open.</param>
    public void RequestSettings(string tab)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tab);
        Interlocked.Exchange(ref _pendingSettingsTab, tab);
        RequestContentRoute(WorkspaceDestination.Codex, "/chat");
        SettingsRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Takes the most recently requested settings tab once.</summary>
    /// <returns>The requested tab, or null when there is no pending request.</returns>
    public string? TakePendingSettingsTab() => Interlocked.Exchange(ref _pendingSettingsTab, null);
}

/// <summary>Native workspace panels available from the Blazor shell.</summary>
public enum WorkspaceDestination
{
    /// <summary>The Blazor Codex workspace.</summary>
    Codex,

    /// <summary>The native WebView2 browser workspace.</summary>
    Browser,

    /// <summary>The native network-capture workspace.</summary>
    NetworkCaptures,

    /// <summary>The full-window account page in the main content WebView.</summary>
    Account
}
