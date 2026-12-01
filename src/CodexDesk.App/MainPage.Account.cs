using CodexDesk.Services;

namespace CodexDesk;

public partial class MainPage
{
    private void SetWorkspaceChrome(WorkspaceDestination destination)
    {
        var showWorkspace = destination != WorkspaceDestination.Account;
        sidebarBlazorWebView.IsVisible = headerBlazorWebView.IsVisible = showWorkspace;
        Grid.SetColumn(ChatPane, showWorkspace ? 1 : 0);
        Grid.SetColumnSpan(ChatPane, showWorkspace ? 1 : 2);
        UpdateWorkspaceHeaderHeight(showWorkspace);
    }

    private void UpdateWorkspaceHeaderHeight(bool showWorkspace)
    {
        var captionInset = headerBlazorWebView.Margin.Top;
        MainLayoutGrid.RowDefinitions[0].Height = new GridLength(captionInset + (showWorkspace ? 64 : 0));
        WindowDragRegion.HeightRequest = showWorkspace ? 48 : captionInset;
    }
}
