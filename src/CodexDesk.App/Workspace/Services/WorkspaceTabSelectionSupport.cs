namespace CodexDesk.Services;

/// <summary>Workspace panels that can be selected from the native shell.</summary>
internal enum WorkspaceTab
{
    Codex,
    WebBrowser,
    NetworkCapture
}

/// <summary>Resolves XAML gesture command parameters to native workspace panels.</summary>
internal static class WorkspaceTabSelectionSupport
{
    public static bool TryResolve(object? commandParameter, out WorkspaceTab tab)
    {
        if (commandParameter is string name &&
            Enum.TryParse(name, ignoreCase: true, out tab) &&
            Enum.IsDefined(tab))
        {
            return true;
        }

        tab = default;
        return false;
    }
}
