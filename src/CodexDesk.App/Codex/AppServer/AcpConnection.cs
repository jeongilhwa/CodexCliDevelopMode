using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace CodexDesk.AppServer;

/// <summary>One duplex stdio JSON-RPC connection. Requests from the agent have their own ID space.</summary>
internal sealed class AcpConnection : IAsyncDisposable
{
    private readonly Process _process;
    private readonly SemaphoreSlim _write = new(1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly Func<AcpConnection, JsonElement, Task> _receive;
    private readonly Task _reader;
    private long _nextId;
    private volatile bool _closed;

    public AcpConnection(ProcessStartInfo startInfo, Func<AcpConnection, JsonElement, Task> receive)
    {
        _receive = receive;
        _process = Process.Start(startInfo) ?? throw new InvalidOperationException("ACP 프로세스를 시작하지 못했습니다.");
        _process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
                Diagnostics.AppDiagnostics.LogWarning("CodexDesk.ACP", args.Data);
        };
        _process.BeginErrorReadLine();
        _reader = ReadAsync();
    }

    public bool Connected => !_closed && !_process.HasExited;

    public async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken token = default)
    {
        var response = await BeginRequestAsync(method, parameters, token).ConfigureAwait(false);
        return await response.WaitAsync(token).ConfigureAwait(false);
    }

    // The outer task finishes after the request has been written. In ACP v1 the prompt reply
    // arrives at the end of the turn, while the UI must already be able to send session/cancel.
    public async Task<Task<JsonElement>> BeginRequestAsync(string method, object parameters, CancellationToken token)
    {
        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        try
        {
            await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, token).ConfigureAwait(false);
            return completion.Task;
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    public async Task SendAsync(object message, CancellationToken token = default)
    {
        await _write.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_closed) throw new EndOfStreamException("ACP 연결이 종료되었습니다.");
            // Do not partially write a JSON-RPC frame if the caller cancels.
            await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message)).ConfigureAwait(false);
            await _process.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    private async Task ReadAsync()
    {
        Exception reason = new EndOfStreamException("ACP 프로세스가 연결을 종료했습니다.");
        try
        {
            while (await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var document = JsonDocument.Parse(line);
                var message = document.RootElement;
                if (message.TryGetProperty("method", out _))
                {
                    await _receive(this, message).ConfigureAwait(false);
                    continue;
                }
                if (!message.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number ||
                    !id.TryGetInt64(out var requestId) || !_pending.TryRemove(requestId, out var completion))
                    continue;
                if (message.TryGetProperty("error", out var error))
                {
                    var detail = error.TryGetProperty("message", out var text) ? text.ToString() : error.ToString();
                    completion.TrySetException(new InvalidOperationException($"ACP: {detail}"));
                }
                else if (message.TryGetProperty("result", out var result))
                    completion.TrySetResult(result.Clone());
                else
                    completion.TrySetException(new InvalidDataException("ACP 응답에 result 필드가 없습니다."));
            }
        }
        catch (Exception ex)
        {
            reason = ex;
        }
        finally
        {
            _closed = true;
            foreach (var request in _pending)
                if (_pending.TryRemove(request.Key, out var completion)) completion.TrySetException(reason);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _closed = true;
        try
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (_process.HasExited) { }
        finally
        {
            await _reader.ConfigureAwait(false);
            _process.Dispose();
        }
    }
}
