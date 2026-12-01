using CodexDesk.Models;

namespace CodexDesk.Services;

internal static class RoslynChatCommand
{
    internal static bool TryParse(string prompt, out string request)
    {
        const string command = "/기능추가";
        var text = prompt.Trim();
        request = string.Empty;
        if (!text.StartsWith(command, StringComparison.OrdinalIgnoreCase) ||
            (text.Length > command.Length && !char.IsWhiteSpace(text[command.Length])))
            return false;

        request = text[command.Length..].Trim();
        return true;
    }

    internal static async Task<string> GenerateAsync(CodexInteractiveChatService cli, string request,
        string? previousSource, string workspacePath, string commandPath, string? model, CancellationToken token)
    {
        var instructions = """
            Generate a complete C# 12 source file for the CodexDesk in-memory Roslyn editor.
            Return the file in one csharp fenced code block. Do not edit files or run the feature.
            Implement one public concrete parameterless CodexDesk.Services.IWorkspaceFeature.
            Provide public string Id and public void Register(WorkspaceFeatureBuilder builder).
            Use builder.AddPage<TComponent>(string id, string label) for a public Blazor ComponentBase
            implemented using BuildRenderTree and optional [Inject] properties. Use
            builder.AddAction(string id, string label, Func<IServiceProvider,Task> action) for commands.
            Choose stable feature and menu IDs containing ASCII letters, digits, hyphens or underscores.
            Include all using directives. Only reference dependencies available in the host application.
            For a revision retain the original feature ID. For a distinct feature use a new ID.
            """;
        var prompt = $"{instructions}\nPrevious draft in this chat:\n{previousSource}\nUser request:\n{request}";
        var result = await cli.SendAsync(new CodexChatRequest(prompt, workspacePath, commandPath,
            model, ThreadId: null, AllowWorkspaceWrite: false) { IsRoslynDraft = true }, token);
        token.ThrowIfCancellationRequested();
        if (!result.Success) throw new InvalidOperationException(result.Message);

        var message = result.Message.Trim();
        var fence = message.IndexOf("```", StringComparison.Ordinal);
        var start = fence < 0 ? -1 : message.IndexOf('\n', fence);
        var end = start < 0 ? -1 : message.IndexOf("\n```", start, StringComparison.Ordinal);
        if (end <= start + 1 || start < 0)
            throw new InvalidOperationException("Codex가 C# 코드 블록을 반환하지 않았습니다. " + message);
        return message[(start + 1)..end].Trim();
    }
}
