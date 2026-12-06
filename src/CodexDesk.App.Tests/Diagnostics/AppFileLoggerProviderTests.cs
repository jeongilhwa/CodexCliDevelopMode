using CodexDesk.Diagnostics;
using CodexDesk.Tests.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.Logging;

namespace CodexDesk.App.Tests.Diagnostics;

[TestClass]
public sealed class AppFileLoggerProviderTests
{
    [TestMethod]
    public void Writes_warnings_and_errors_while_ignoring_information()
    {
        using var directory = new TemporaryDirectory();
        using var provider = new AppFileLoggerProvider(directory.Path);
        var logger = provider.CreateLogger("Test.Feature");

        logger.LogInformation("normal operation");
        logger.LogWarning("recoverable issue");
        logger.LogError("failed operation");

        var log = ReadCurrentLog(directory.Path);
        log.Should().Contain("recoverable issue");
        log.Should().Contain("failed operation");
        log.Should().NotContain("normal operation");
    }

    [TestMethod]
    public void Redacts_secrets_and_url_query_values_from_messages_and_exceptions()
    {
        using var directory = new TemporaryDirectory();
        using var provider = new AppFileLoggerProvider(directory.Path);
        var logger = provider.CreateLogger("Test.Security");
        var exception = new InvalidOperationException("Authorization: Bearer exception-secret");

        logger.LogError(exception,
            "password=message-secret Authorization: Bearer message-token https://example.test/path?access_token=query-secret");

        var log = ReadCurrentLog(directory.Path);
        log.Should().Contain("[REDACTED]");
        log.Should().NotContain("message-secret");
        log.Should().NotContain("message-token");
        log.Should().NotContain("query-secret");
        log.Should().NotContain("exception-secret");
    }

    [TestMethod]
    public void Disposed_provider_does_not_write_additional_entries()
    {
        using var directory = new TemporaryDirectory();
        var provider = new AppFileLoggerProvider(directory.Path);
        var logger = provider.CreateLogger("Test.Dispose");
        provider.Dispose();

        logger.LogError("ignored after dispose");

        Directory.GetFiles(directory.Path).Should().BeEmpty();
    }

    private static string ReadCurrentLog(string directory) =>
        File.ReadAllText(Directory.GetFiles(directory, "codexdesk-*.log").Single());
}
