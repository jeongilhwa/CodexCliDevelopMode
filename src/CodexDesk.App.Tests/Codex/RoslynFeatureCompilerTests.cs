using System.Text.Json;
using CodexDesk.Services;
using FluentAssertions;

namespace CodexDesk.App.Tests.Codex;

[TestClass]
public sealed class RoslynFeatureCompilerTests
{
    [TestMethod]
    public async Task CompileAsync_ReportsSuccessForValidFeature()
    {
        var compiler = new RoslynFeatureCompiler();
        var arguments = JsonSerializer.SerializeToElement(new
        {
            source = "using System.Linq; public class Feature { public int Sum(int[] input) => input.Sum(); }"
        });

        var result = await compiler.CompileAsync(arguments, CancellationToken.None);

        result.Success.Should().BeTrue(result.Text);
    }

    [TestMethod]
    public async Task CompileAsync_ReturnsDiagnosticsWithSourceLocation()
    {
        var compiler = new RoslynFeatureCompiler();
        var arguments = JsonSerializer.SerializeToElement(new
        {
            source = "public class Feature { public int Run() => missing; }"
        });

        var result = await compiler.CompileAsync(arguments, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Text.Should().Contain("CS0103").And.Contain("FeatureDraft.cs(1,");
    }
}
