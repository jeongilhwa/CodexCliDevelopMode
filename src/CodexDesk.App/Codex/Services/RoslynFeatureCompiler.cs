using System.Text.Json;
using CodexDesk.AppServer;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CodexDesk.Services;

/// <summary>Compiles a C# feature draft and reports diagnostics to the current Codex turn.</summary>
public sealed class RoslynFeatureCompiler
{
    internal const int MaximumSourceLength = 32_768;

    private static readonly Lazy<MetadataReference[]> References = new(() =>
    {
        var platformAssemblies = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? string.Empty;
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System.Private.CoreLib", "System.Runtime", "netstandard", "System.Collections",
            "System.Linq", "System.Text.Json", "System.Text.RegularExpressions"
        };

        return platformAssemblies.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(path => required.Contains(Path.GetFileNameWithoutExtension(path)))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToArray();
    });

    internal static CodexDynamicToolSpec Specification { get; } = new(
        "feature_compile_draft",
        "Validate a standalone C# 12 class library draft with Roslyn. Use this when the user asks to design a new CodexDesk feature. Returns compiler diagnostics. Compilation alone does not install a feature.",
        JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { source = new { type = "string", maxLength = MaximumSourceLength } },
            required = new[] { "source" },
            additionalProperties = false
        }));

    internal Task<BrowserToolResult> CompileAsync(JsonElement arguments, CancellationToken cancellationToken)
    {
        if (arguments.ValueKind != JsonValueKind.Object
            || !arguments.TryGetProperty("source", out var value)
            || value.ValueKind != JsonValueKind.String
            || value.GetString() is not { Length: > 0 and <= MaximumSourceLength } source
            || string.IsNullOrWhiteSpace(source))
        {
            return Task.FromResult(new BrowserToolResult(false, $"Provide C# source up to {MaximumSourceLength} characters."));
        }

        return Task.Run(() => Compile(source, cancellationToken), cancellationToken);
    }

    private static BrowserToolResult Compile(string source, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        return Emit(source, output, cancellationToken);
    }

    internal static BrowserToolResult Emit(string source, Stream output, CancellationToken cancellationToken)
    {
        var syntaxTree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12),
            path: "FeatureDraft.cs", cancellationToken: cancellationToken);
        var compilation = CSharpCompilation.Create("FeatureDraft", [syntaxTree], References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var result = compilation.Emit(output, cancellationToken: cancellationToken);
        var diagnostics = result.Diagnostics
            .Where(diagnostic => diagnostic.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning)
            .OrderByDescending(diagnostic => diagnostic.Severity)
            .Take(20)
            .Select(diagnostic => diagnostic.ToString());
        var summary = result.Success ? "Feature draft compiled." : "Feature draft compilation failed.";
        return new BrowserToolResult(result.Success, string.Join(Environment.NewLine, diagnostics.Prepend(summary)));
    }
}
