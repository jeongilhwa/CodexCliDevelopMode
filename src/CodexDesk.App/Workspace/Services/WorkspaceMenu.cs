using System.Collections.ObjectModel;
using System.Runtime.Loader;

namespace CodexDesk.Services;

/// <summary>Describes a workspace action displayed by the sidebar.</summary>
internal sealed record WorkspaceMenuItem(string Id, string Label, string Icon, string Route, int? Count = null);

/// <summary>Owns the sidebar's built-in actions and the handlers used to open them.</summary>
internal sealed class WorkspaceMenu
{
    private sealed record Entry(WorkspaceMenuItem Item, Action<WorkspaceNavigationService> Open);

    private readonly WorkspaceNavigationService _navigation;
    private readonly Dictionary<string, Entry> _entries;
    private readonly object _overrideLock = new();
    private MenuOverride? _override;

    private sealed record MenuOverride(AssemblyLoadContext Context, Func<string, string?> Resolve);

    public WorkspaceMenu(WorkspaceNavigationService navigation)
    {
        _navigation = navigation;
        Entry[] entries =
        [
            Page("overview", "Overview", "⌂", "/"),
            Page("chat", "Codex chat", "◌", "/chat", count: 3),
            new(new("browser", "Browser", "◫", "/browser"), service => service.Request(WorkspaceDestination.Browser)),
            Page("network-captures", "Network captures", "⌁", "/network-captures", WorkspaceDestination.NetworkCaptures),
            Page("prompts", "Prompt library", "⌘", "/prompts"),
            Page("login", "로그인", "↪", "/login")
        ];
        Items = Array.AsReadOnly(entries.Select(entry => entry.Item).ToArray());
        _entries = entries.ToDictionary(entry => entry.Item.Id, StringComparer.Ordinal);
    }

    public ReadOnlyCollection<WorkspaceMenuItem> Items { get; }

    public void Open(string id)
    {
        var entry = _entries[id];
        MenuOverride? current;
        lock (_overrideLock)
        {
            current = _override;
        }

        if (current is not null)
        {
            try
            {
                var target = current.Resolve(id);
                if (target is { Length: 0 })
                {
                    return;
                }

                if (target is not null && _entries.TryGetValue(target, out var replacement))
                {
                    entry = replacement;
                }
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine(exception);
            }
        }

        entry.Open(_navigation);
    }

    internal async Task<BrowserToolResult> ApplyOverrideAsync(string source, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > RoslynFeatureCompiler.MaximumSourceLength)
        {
            return new(false, $"Enter C# source up to {RoslynFeatureCompiler.MaximumSourceLength} characters.");
        }

        using var stream = new MemoryStream();
        var result = await Task.Run(() => RoslynFeatureCompiler.Emit(source, stream, cancellationToken), cancellationToken);
        if (!result.Success)
        {
            return result;
        }

        cancellationToken.ThrowIfCancellationRequested();
        stream.Position = 0;
        var context = new AssemblyLoadContext("CodexDesk.WorkspaceMenu", isCollectible: true);
        Func<string, string?> resolve;
        try
        {
            var assembly = context.LoadFromStream(stream);
            var type = assembly.GetType("WorkspaceMenuOverride", throwOnError: true)!;
            var method = type.GetMethod("Resolve", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                binder: null, types: [typeof(string)], modifiers: null);
            resolve = method?.CreateDelegate<Func<string, string?>>()
                ?? throw new InvalidOperationException("Define public static string? Resolve(string id) on WorkspaceMenuOverride.");
        }
        catch (Exception exception)
        {
            context.Unload();
            return new(false, exception.Message);
        }

        SetOverride(new MenuOverride(context, resolve));
        return new(true, "Menu override applied in memory.");
    }

    internal void ResetOverride() => SetOverride(null);

    private void SetOverride(MenuOverride? replacement)
    {
        MenuOverride? previous;
        lock (_overrideLock)
        {
            previous = _override;
            _override = replacement;
        }

        previous?.Context.Unload();
    }

    private static Entry Page(string id, string label, string icon, string route,
        WorkspaceDestination destination = WorkspaceDestination.Codex, int? count = null) =>
        new(new(id, label, icon, route, count), service => service.RequestContentRoute(destination, route));
}
