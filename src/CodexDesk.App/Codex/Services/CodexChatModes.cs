using Microsoft.Maui.Storage;

namespace CodexDesk.Services;

/// <summary>Remembers the selected DI provider and hands idle connections off between providers.</summary>
public sealed class CodexChatModes
{
    private const string SelectedProviderKey = "chat.provider";
    private readonly IPreferences? _preferences;
    private readonly Dictionary<string, IChatProvider> _byId;
    private readonly Dictionary<string, string> _commandPaths = [];
    private bool _switching;

    public CodexChatModes(IEnumerable<IChatProvider> providers, IPreferences? preferences = null)
    {
        Providers = providers.ToArray();
        if (Providers.Count == 0) throw new InvalidOperationException("Register at least one chat provider.");
        _byId = Providers.ToDictionary(provider => provider.Id, StringComparer.Ordinal);
        _preferences = preferences;
        var saved = preferences?.Get(SelectedProviderKey, Providers[0].Id);
        Current = saved is not null && _byId.TryGetValue(saved, out var provider) ? provider : Providers[0];
    }

    public event EventHandler? Changed;
    public bool IsSwitching => _switching;
    public IReadOnlyList<IChatProvider> Providers { get; }
    public IChatProvider Current { get; private set; }
    public string SelectedId => Current.Id;
    public IChatBackend Chat => Current.Chat;
    public CodexChatSessionState State => Current.State;
    public bool CanSwitch => !_switching && Providers.All(provider => !provider.Chat.HasActiveTurns && provider.State.Tabs.All(tab => !tab.IsBusy));
    public string CommandPath => _commandPaths.TryGetValue(Current.Id, out var path)
        ? path
        : _preferences?.Get(CommandKey(Current), Current.DefaultCommandPath) ?? Current.DefaultCommandPath;

    /// <summary>Activates a registered provider, preserving each provider's open tabs.</summary>
    public async Task<bool> TrySelectAsync(string id)
    {
        if (!_byId.TryGetValue(id, out var next) || !CanSwitch) return false;
        if (Current == next) return true;
        _switching = true;
        try
        {
            await Current.Chat.DisconnectAsync();
            _preferences?.Set(SelectedProviderKey, next.Id);
            Current = next;
            return true;
        }
        finally { _switching = false; Changed?.Invoke(this, EventArgs.Empty); }
    }

    /// <summary>Changes the executable for the selected provider and reconnects on its next use.</summary>
    public async Task<bool> SetCommandPathAsync(string path)
    {
        if (!CanSwitch) return false;
        var command = string.IsNullOrWhiteSpace(path) ? Current.DefaultCommandPath : path.Trim();
        if (command == CommandPath) return true;
        _switching = true;
        try
        {
            await Current.Chat.DisconnectAsync();
            _preferences?.Set(CommandKey(Current), command);
            _commandPaths[Current.Id] = command;
            return true;
        }
        finally { _switching = false; Changed?.Invoke(this, EventArgs.Empty); }
    }

    private static string CommandKey(IChatProvider provider) => $"chat.provider.{provider.Id}.command";
}
