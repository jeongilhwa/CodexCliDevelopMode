using Microsoft.AspNetCore.Components;

namespace CodexDesk.Services;

/// <summary>Entry point for a runtime feature compiled from the user's reviewed C# source.</summary>
public interface IWorkspaceFeature
{
    string Id { get; }
    void Register(WorkspaceFeatureBuilder builder);
}

public sealed class WorkspaceFeatureBuilder
{
    internal sealed record Entry(WorkspaceMenuItem Item, Type? Page, Func<IServiceProvider, Task>? Action);
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    internal WorkspaceFeatureBuilder() { }
    internal Entry[] Build() => _entries.Values.ToArray();

    public void AddPage<TComponent>(string id, string label) where TComponent : IComponent
    {
        var type = typeof(TComponent);
        if (!type.IsClass || type.IsAbstract || !type.IsVisible || type.ContainsGenericParameters)
            throw new ArgumentException("The page must be a public, concrete Blazor component.");

        Add(new(new(id, label, "◇", "/runtime-feature/" + id), type, null));
    }

    public void AddAction(string id, string label, Func<IServiceProvider, Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        Add(new(new(id, label, "▷", "#"), null, action));
    }

    private void Add(Entry entry)
    {
        ValidateId(entry.Item.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry.Item.Label);
        if (!_entries.TryAdd(entry.Item.Id, entry))
            throw new ArgumentException($"Duplicate menu ID '{entry.Item.Id}'.");
    }

    internal static void ValidateId(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("Use letters A-Z, numbers, hyphens or underscores for IDs.");
    }
}
