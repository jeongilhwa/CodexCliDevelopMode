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
            Page("prompts", "Prompt library", "⌘", "/prompts")
        ];
        _entries = entries.ToDictionary(entry => entry.Item.Id, StringComparer.Ordinal);
    }

    private sealed record InstalledFeature(AssemblyLoadContext Context, WorkspaceFeatureBuilder.Entry[] Entries);
    private readonly Dictionary<string, InstalledFeature> _features = new(StringComparer.Ordinal);
    private Dictionary<string, WorkspaceFeatureBuilder.Entry> _featureEntries = new(StringComparer.Ordinal);

    public event Action? Changed;

    public ReadOnlyCollection<WorkspaceMenuItem> Items
    {
        get
        {
            lock (_overrideLock)
                return Array.AsReadOnly(_entries.Values.Select(e => e.Item)
                    .Concat(_featureEntries.Values.Select(e => e.Item)).ToArray());
        }
    }

    public Type? GetPageType(string id)
    {
        lock (_overrideLock)
            return _featureEntries.GetValueOrDefault(id)?.Page;
    }

    public Task OpenAsync(string id, IServiceProvider services)
    {
        WorkspaceFeatureBuilder.Entry? entry;
        lock (_overrideLock)
            _featureEntries.TryGetValue(id, out entry);

        if (entry?.Action is { } action)
            return action(services);

        if (entry?.Page is not null)
            _navigation.RequestContentRoute(WorkspaceDestination.Codex, entry.Item.Route);
        else if (_entries.ContainsKey(id))
            Open(id);

        return Task.CompletedTask;
    }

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
                CodexDesk.Diagnostics.AppDiagnostics.LogFailure("CodexDesk.Workspace.Services.WorkspaceMenu", "Handled feature failure", exception);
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
        try
        {
            var assembly = context.LoadFromStream(stream);
            var features = assembly.GetExportedTypes()
                .Where(t => t.IsClass && !t.IsAbstract && typeof(IWorkspaceFeature).IsAssignableFrom(t)).ToArray();
            if (features.Length == 1)
            {
                var feature = (IWorkspaceFeature)Activator.CreateInstance(features[0])!;
                var id = feature.Id;
                WorkspaceFeatureBuilder.ValidateId(id);
                var builder = new WorkspaceFeatureBuilder();
                feature.Register(builder);
                var entries = builder.Build();
                if (entries.Length == 0)
                    throw new InvalidOperationException("Register at least one page or action.");

                cancellationToken.ThrowIfCancellationRequested();
                InstallFeature(id, new(context, entries));
            }
            else if (features.Length == 0 && assembly.GetType("WorkspaceMenuOverride") is { } legacy)
            {
                var method = legacy.GetMethod("Resolve", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                    binder: null, types: [typeof(string)], modifiers: null);
                var resolve = method?.CreateDelegate<Func<string, string?>>()
                    ?? throw new InvalidOperationException("Define public static string? Resolve(string id) on WorkspaceMenuOverride.");
                SetOverride(new MenuOverride(context, resolve));
            }
            else
            {
                throw new InvalidOperationException("Define one public IWorkspaceFeature or a WorkspaceMenuOverride.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            context.Unload();
            throw;
        }
        catch (Exception exception)
        {
            CodexDesk.Diagnostics.AppDiagnostics.LogFailure("CodexDesk.Workspace.Services.WorkspaceMenu", "Handled feature failure", exception);
            context.Unload();
            return new(false, exception.GetBaseException().Message);
        }

        Changed?.Invoke();
        return new(true, "Workspace changes applied in memory.");
    }

    private void InstallFeature(string id, InstalledFeature replacement)
    {
        InstalledFeature? previous;
        lock (_overrideLock)
        {
            _features.TryGetValue(id, out previous);
            var entries = _features.Where(pair => pair.Key != id)
                .SelectMany(pair => pair.Value.Entries).ToDictionary(entry => entry.Item.Id, StringComparer.Ordinal);
            foreach (var entry in replacement.Entries)
            {
                if (_entries.ContainsKey(entry.Item.Id) || !entries.TryAdd(entry.Item.Id, entry))
                    throw new InvalidOperationException($"Menu ID '{entry.Item.Id}' is already used.");
            }

            _features[id] = replacement;
            _featureEntries = entries;
        }

        previous?.Context.Unload();
    }

    internal void ResetOverride()
    {
        InstalledFeature[] features;
        MenuOverride? previous;
        lock (_overrideLock)
        {
            previous = _override;
            _override = null;
            features = _features.Values.ToArray();
            _features.Clear();
            _featureEntries.Clear();
        }
        foreach (var feature in features)
            feature.Context.Unload();
        previous?.Context.Unload();
        Changed?.Invoke();
    }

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
