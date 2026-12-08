using System.Diagnostics;
using System.Text;

namespace CodexDesk.AppServer;

internal sealed class CodexAcpProcessStartInfoFactory : ICodexAppServerProcessStartInfoFactory
{
    public ProcessStartInfo Create(CodexAppServerOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.CommandPath);
        var command = options.CommandPath.Trim();
        var start = new ProcessStartInfo
        {
            WorkingDirectory = Path.GetFullPath(options.WorkspacePath),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true
        };

        var path = ResolveCommand(command);
        if (Path.GetExtension(path).ToLowerInvariant() is ".cmd" or ".ps1")
        {
            // npm shims are shell scripts. Invoke the published Node entry directly.
            var directory = Path.GetDirectoryName(path)!;
            var entry = Path.Combine(directory, "node_modules", "@agentclientprotocol", "codex-acp", "dist", "index.js");
            if (!File.Exists(entry))
                entry = Path.GetFullPath(Path.Combine(directory, "..", "@agentclientprotocol", "codex-acp", "dist", "index.js"));
            if (!File.Exists(entry)) throw new FileNotFoundException("codex-acp npm 패키지의 dist/index.js를 찾을 수 없습니다.", path);
            path = entry;
        }

        if (Path.GetExtension(path).ToLowerInvariant() is ".js" or ".cjs" or ".mjs")
        {
            start.FileName = ResolveCommand("node");
            start.ArgumentList.Add(path);
        }
        else
            start.FileName = path;

        foreach (var (key, value) in options.EnvironmentVariables) start.Environment[key] = value;
        return start;
    }

    private static string ResolveCommand(string command)
    {
        var suffixes = OperatingSystem.IsWindows() && Path.GetExtension(command).Length == 0
            ? new[] { ".exe", ".cmd" } : new[] { string.Empty };
        var directories = command == Path.GetFileName(command)
            ? (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];
        foreach (var directory in directories)
        {
            foreach (var suffix in suffixes)
            {
                var path = Path.Combine(directory.Trim('"'), command + suffix);
                if (File.Exists(path)) return Path.GetFullPath(path);
            }
        }

        throw new FileNotFoundException($"실행 파일 '{command}'을(를) 찾을 수 없습니다. ACP 모드는 @agentclientprotocol/codex-acp 설치 또는 실행 파일 경로 지정이 필요합니다.", command);
    }
}
