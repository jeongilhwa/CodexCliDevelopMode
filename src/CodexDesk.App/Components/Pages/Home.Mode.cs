using CodexDesk.Services;

namespace CodexDesk.Components.Pages;

public partial class Home
{
    private CodexChatSessionState? _attachedState;
    private bool _changingMode;
    private string? _modeError;

    private IChatBackend CodexChat => Modes.Chat;
    private CodexChatSessionState ChatState => _attachedState ?? Modes.State;
    private string ModeName => Modes.Current.DisplayName;
    private string AppToolModes => string.Join(", ", Modes.Providers.Where(provider => provider.SupportsAppTools).Select(provider => provider.DisplayName));
    private bool IsChangingMode => _changingMode || Modes.IsSwitching || !ReferenceEquals(ChatState, Modes.State);
    private bool CanChangeMode => !IsChangingMode && Modes.CanSwitch;
    private string CliButtonLabel => Modes.Current.SupportsCodexCliResume ? "Show Current Codex CMD" : "Open Codex CLI";
    private string ChatCommandPath => Modes.Current.UsesCodexCliPath ? CommandPath.Trim() : Modes.CommandPath;

    private Task SelectModeAsync(string id) =>
        id == Modes.SelectedId ? Task.CompletedTask : ChangeConnectionAsync(() => Modes.TrySelectAsync(id));

    private Task SetModeCommandAsync(string command) =>
        command == Modes.CommandPath ? Task.CompletedTask : ChangeConnectionAsync(() => Modes.SetCommandPathAsync(command));

    private async Task ChangeConnectionAsync(Func<Task<bool>> change)
    {
        if (!CanChangeMode) return;

        _changingMode = true;
        _modeError = null;
        CloseHistory();
        try
        {
            if (!await change())
                _modeError = "진행 중인 대화가 끝나면 다시 시도하세요.";
        }
        catch (Exception exception)
        {
            _modeError = exception.Message;
        }
        finally
        {
            _changingMode = false;
        }
    }

    private void OnModeChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        _ = InvokeAsync(() =>
        {
            if (_disposed) return;
            CloseHistory();
            AttachChatState();
            StateHasChanged();
        });
    }

    private void AttachChatState()
    {
        if (ReferenceEquals(_attachedState, Modes.State)) return;
        DetachChatState();
        _attachedState = Modes.State;
        if (_tabs.Count == 0) AddNewTab();
        ChatState.AttachDispatcher(this, action => { _ = InvokeAsync(action); });
        ChatState.Changed += OnChatStateChanged;
    }

    private void DetachChatState()
    {
        if (_attachedState is null) return;
        _attachedState.DetachDispatcher(this);
        _attachedState.Changed -= OnChatStateChanged;
        _attachedState = null;
    }
}
