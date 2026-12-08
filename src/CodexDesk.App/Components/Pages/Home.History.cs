using CodexDesk.Models;
using CodexDesk.Services;

namespace CodexDesk.Components.Pages;

public partial class Home
{
    private readonly List<CodexHistoryThread> _historyThreads = [];
    private CancellationTokenSource? _historyRequest;
    private string? _historyCursor;
    private string? _historyError;
    private bool _historyBusy;
    private bool _historyListFailed;

    private CodexChatRequest HistorySettings() =>
        new(string.Empty, WorkspacePath.Trim(), ChatCommandPath, Model, null, AllowWorkspaceWrite);

    private async Task OpenHistoryAsync()
    {
        if (IsChangingMode) return;
        CloseHistory();
        _historyRequest = new();
        _historyThreads.Clear();
        _historyCursor = null;
        await LoadHistoryPageAsync();
    }

    private void CloseHistory()
    {
        var request = _historyRequest;
        _historyRequest = null;
        request?.Cancel();
        request?.Dispose();
    }

    private async Task LoadHistoryPageAsync()
    {
        if (_historyRequest is not { } request) return;
        _historyBusy = true;
        _historyListFailed = false;
        _historyError = null;
        try
        {
            var page = await CodexChat.ListHistoryAsync(HistorySettings(), _historyCursor, request.Token);
            if (_historyRequest != request) return;
            var known = _historyThreads.Select(thread => thread.Id).ToHashSet(StringComparer.Ordinal);
            _historyThreads.AddRange(page.Threads.Where(thread => known.Add(thread.Id)));
            _historyCursor = page.NextCursor;
        }
        catch (Exception ex)
        {
            if (_historyRequest != request) return;
            _historyListFailed = true;
            _historyError = ex.Message;
        }
        finally
        {
            if (_historyRequest == request) _historyBusy = false;
        }
    }

    private async Task OpenHistoryThreadAsync(CodexHistoryThread thread)
    {
        if (_historyBusy || _historyRequest is not { } request) return;
        if (_tabs.FirstOrDefault(tab => tab.ThreadId == thread.Id) is { } existing)
        {
            SwitchTab(existing.Id);
            CloseHistory();
            return;
        }

        _historyError = null;
        _historyBusy = true;
        try
        {
            var messages = await CodexChat.ReadHistoryAsync(HistorySettings(), thread.Id, request.Token);
            if (_historyRequest != request) return;
            if (ActiveTab.IsBusy || ActiveTab.ThreadId is not null || ActiveTab.Messages.Count > 0 ||
                !string.IsNullOrEmpty(ActiveTab.DraftMessage))
                AddNewTab();
            var tab = ActiveTab;
            tab.ThreadId = thread.Id;
            tab.Title = thread.Title;
            foreach (var message in messages)
                tab.Messages.Add(message);
            CloseHistory();
        }
        catch (Exception ex)
        {
            if (_historyRequest != request) return;
            _historyError = ex.Message;
        }
        finally
        {
            if (_historyRequest == request) _historyBusy = false;
        }
    }
}
