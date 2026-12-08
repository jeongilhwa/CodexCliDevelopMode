using Microsoft.Extensions.DependencyInjection;

namespace CodexDesk.Services;

/// <summary>Registers a backend and a separate tab state for each chat provider.</summary>
public static class ChatProviderRegistration
{
    /// <summary>The first registered provider is the default for a new installation.</summary>
    public static IServiceCollection AddChatProvider(this IServiceCollection services,
        string id, string displayName, string defaultCommandPath, Func<IServiceProvider, IChatBackend> createBackend,
        bool usesCodexCliPath = false, bool supportsAppTools = false, bool supportsCodexCliResume = false)
    {
        services.AddKeyedSingleton<IChatBackend>(id, (sp, _) => createBackend(sp));
        services.AddKeyedSingleton<CodexChatSessionState>(id, (sp, _) => new CodexChatSessionState(sp.GetRequiredKeyedService<IChatBackend>(id)));
        services.AddSingleton<IChatProvider>(sp => new ChatProvider(id, displayName, defaultCommandPath,
            usesCodexCliPath, supportsAppTools, supportsCodexCliResume,
            sp.GetRequiredKeyedService<IChatBackend>(id), sp.GetRequiredKeyedService<CodexChatSessionState>(id)));
        return services;
    }
}
