using CodexDesk.Services;
using FluentAssertions;
using System.Text.Json;

namespace CodexDesk.App.Tests.Codex;

[TestClass]
public sealed class RoslynChatCommandTests
{
    [TestMethod]
    public async Task GenerateAsync_UsesFreshReadOnlyTurnAndReturnsEditorSource()
    {
        var directory = Directory.CreateTempSubdirectory("roslyn-chat-");
        try
        {
            const string source = "public sealed class Draft { }";
            var response = JsonSerializer.Serialize(new
            {
                type = "item.completed",
                item = new { type = "agent_message", text = $"```csharp\n{source}\n```" }
            });
            var command = Path.Combine(directory.FullName, "fake-codex.cmd");
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "response.json"), response);
            await File.WriteAllLinesAsync(command, [
                "@echo off", ">args.txt echo %*", "findstr /R /C:\".*\" >prompt.txt", "type response.json", "exit /b 0"]);

            var result = await RoslynChatCommand.GenerateAsync(new CodexInteractiveChatService(), "Add notes",
                "public class Previous {}", directory.FullName, command, "test-model", CancellationToken.None);

            result.Should().Be(source);
            var args = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "args.txt"));
            args.Should().StartWith("exec ").And.Contain("-s read-only").And.NotContain("resume");
            var prompt = await File.ReadAllTextAsync(Path.Combine(directory.FullName, "prompt.txt"));
            prompt.Should().Contain("Add notes").And.Contain("public class Previous {}");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    [DataRow("/기능추가", "")]
    [DataRow(" /기능추가   새 기능 ", "새 기능")]
    [DataRow("/기능추가\n첫 줄\n둘째 줄", "첫 줄\n둘째 줄")]
    public void TryParse_ExtractsTheRequest(string prompt, string expected)
    {
        RoslynChatCommand.TryParse(prompt, out var request).Should().BeTrue();
        request.Should().Be(expected);
    }

    [TestMethod]
    [DataRow("/기능추가기록 보기")]
    [DataRow("설명해줘 /기능추가")]
    [DataRow("/roslyn 새 기능")]
    public void TryParse_LeavesOrdinaryChatAlone(string prompt)
    {
        RoslynChatCommand.TryParse(prompt, out _).Should().BeFalse();
    }
}
