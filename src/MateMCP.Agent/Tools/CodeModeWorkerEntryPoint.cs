using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace MateMCP.Agent.Tools;

/// <summary>
/// Runs Code Mode as a dedicated stdin/stdout protocol worker.
/// The caller is responsible for launching this mode inside an OS sandbox.
/// </summary>
public static class CodeModeWorkerEntryPoint
{
    private const int MaxCatalogBytes = 1024 * 1024;

    public static async Task<bool> TryRunAsync(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Length == 0 || !string.Equals(args[0], "--codemode-worker", StringComparison.Ordinal))
            return false;

        if (args.Length != 1)
        {
            Console.Error.WriteLine("Invalid Code Mode worker arguments.");
            Environment.ExitCode = 2;
            return true;
        }

        if (OperatingSystem.IsMacOS())
        {
            try
            {
                MacOSCodeModeWorkerProcessGroup.JoinOwnProcessGroup();
                MacOSCodeModeWorkerLimits.Apply();
            }
            catch (Exception ex)
            {
                await WriteDiagnosticAsync(Console.Error, $"macOS Code Mode Worker resource limits could not be applied ({ex.GetType().Name}: {ex.Message}).");
                Environment.ExitCode = 78;
                return true;
            }
        }

        Environment.ExitCode = await RunAsync(
            Console.OpenStandardInput(),
            Console.OpenStandardOutput(),
            Console.Error,
            CancellationToken.None);
        return true;
    }

    public static async Task<int> RunAsync(
        Stream input,
        Stream output,
        TextWriter error,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        CodeModeWorkerMessage request;
        try
        {
            var frame = await CodeModeWorkerProtocol.ReadFrameAsync(input, cancellationToken: cancellationToken);
            if (frame is null)
                return 2;

            request = CodeModeWorkerProtocol.DeserializeMessage(frame);
            if (request.Type != "execute")
                throw new InvalidDataException("The first worker message must be execute.");
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or JsonException)
        {
            await WriteDiagnosticAsync(error, "Invalid worker request.");
            return 2;
        }

        string source;
        string catalogJson;
        try
        {
            source = GetRequiredString(request.Payload, "source");
            catalogJson = GetRequiredString(request.Payload, "catalogJson");
            if (Encoding.UTF8.GetByteCount(catalogJson) > MaxCatalogBytes)
                throw new InvalidDataException("Worker tool catalog exceeds its size limit.");

            using var catalog = JsonDocument.Parse(catalogJson);
            if (catalog.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Worker tool catalog must be a JSON array.");
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or KeyNotFoundException)
        {
            await WriteTerminalMessageAsync(output, "failed", request.Id,
                new { category = "invalid_request", message = "Invalid Code Mode worker execution payload." },
                cancellationToken);
            return 2;
        }

        using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        await using var client = new CodeModeWorkerIpcClient(input, output, request.Id, executionCancellation);
        client.Start();

        try
        {
            var runtime = new CodeModeScriptRuntime();
            var result = await runtime.ExecuteAsync(
                source,
                catalogJson,
                (name, argumentsJson) => client.InvokeTool(name, argumentsJson, executionCancellation.Token),
                operationsJson => client.InvokeBatch(operationsJson, executionCancellation.Token),
                callId => client.IncludeResult(callId, executionCancellation.Token),
                executionCancellation.Token);

            await client.SendTerminalMessageAsync(
                "completed",
                new { resultJson = result },
                cancellationToken);
            return 0;
        }
        catch (OperationCanceledException) when (executionCancellation.IsCancellationRequested)
        {
            try
            {
                await client.SendTerminalMessageAsync(
                    "failed",
                    new { category = "cancelled", message = "Code Mode execution was cancelled." },
                    CancellationToken.None);
            }
            catch (Exception) { /* The supervisor may already have closed the pipe. */ }

            return 3;
        }
        catch (Exception ex)
        {
            var message = ex.Message;
            if (string.IsNullOrWhiteSpace(message))
                message = "Code Mode worker execution failed.";
            if (message.Length > 4_000)
                message = message[..4_000];

            try
            {
                await client.SendTerminalMessageAsync(
                    "failed",
                    new { category = "execution", message },
                    CancellationToken.None);
            }
            catch (Exception) { /* Preserve the original execution failure. */ }

            return 1;
        }
    }

    private static string GetRequiredString(JsonElement payload, string propertyName)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty(propertyName, out var value) ||
            value.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException($"Worker request property '{propertyName}' is required.");
        }

        return value.GetString()!;
    }

    private static async Task WriteTerminalMessageAsync<T>(
        Stream output,
        string type,
        long id,
        T payload,
        CancellationToken cancellationToken)
    {
        var bytes = CodeModeWorkerProtocol.SerializeMessage(type, id, payload);
        await CodeModeWorkerProtocol.WriteFrameAsync(output, bytes, cancellationToken);
    }

    private static async Task WriteDiagnosticAsync(TextWriter error, string message)
    {
        try
        {
            await error.WriteLineAsync(message);
            await error.FlushAsync();
        }
        catch (Exception) { /* Diagnostics must not mask worker failure. */ }
    }
}

internal sealed class CodeModeWorkerIpcClient : IAsyncDisposable
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly long _executionId;
    private readonly CancellationTokenSource _executionCancellation;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private long _nextMessageId;
    private Task? _readerTask;

    public CodeModeWorkerIpcClient(
        Stream input,
        Stream output,
        long executionId,
        CancellationTokenSource executionCancellation)
    {
        _input = input;
        _output = output;
        _executionId = executionId;
        _nextMessageId = executionId;
        _executionCancellation = executionCancellation;
    }

    public void Start() => _readerTask = Task.Run(ReadLoopAsync);

    public string InvokeTool(string name, string argumentsJson, CancellationToken cancellationToken)
        => SendRequest("invoke", new { name, argumentsJson }, cancellationToken);

    public string InvokeBatch(string operationsJson, CancellationToken cancellationToken)
        => SendRequest("invoke_batch", new { operationsJson }, cancellationToken);

    public void IncludeResult(string callId, CancellationToken cancellationToken)
        => _ = SendRequest("include", new { callId }, cancellationToken);

    public async Task SendTerminalMessageAsync<T>(
        string type,
        T payload,
        CancellationToken cancellationToken)
    {
        await WriteMessageAsync(type, _executionId, payload, cancellationToken);
    }

    private string SendRequest<T>(string type, T payload, CancellationToken cancellationToken)
        => SendRequestAsync(type, payload, cancellationToken).GetAwaiter().GetResult();

    private async Task<string> SendRequestAsync<T>(
        string type,
        T payload,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var id = Interlocked.Increment(ref _nextMessageId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, completion))
            throw new InvalidOperationException("Worker IPC request ID collision.");

        try
        {
            await WriteMessageAsync(type, id, payload, cancellationToken);
            var response = await completion.Task.WaitAsync(cancellationToken);
            if (!response.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Worker IPC response is missing its string result.");

            return result.GetString()!;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task WriteMessageAsync<T>(
        string type,
        long id,
        T payload,
        CancellationToken cancellationToken)
    {
        var bytes = CodeModeWorkerProtocol.SerializeMessage(type, id, payload);
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await CodeModeWorkerProtocol.WriteFrameAsync(_output, bytes, cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_executionCancellation.IsCancellationRequested)
            {
                var frame = await CodeModeWorkerProtocol.ReadFrameAsync(
                    _input,
                    cancellationToken: _executionCancellation.Token);
                if (frame is null)
                {
                    _executionCancellation.Cancel();
                    FailPending(new EndOfStreamException("Code Mode host closed the worker IPC channel."));
                    return;
                }

                var message = CodeModeWorkerProtocol.DeserializeMessage(frame);
                if (message.Type == "cancelled")
                {
                    if (message.Id != _executionId)
                        throw new InvalidDataException("Worker cancellation message has an unexpected execution ID.");

                    _executionCancellation.Cancel();
                    FailPending(new OperationCanceledException("Code Mode host cancelled the worker."));
                    return;
                }

                if (message.Type != "invoke_result")
                    throw new InvalidDataException("Worker received an unexpected IPC message type.");

                if (!_pending.TryRemove(message.Id, out var completion))
                    throw new InvalidDataException("Worker received an unknown or duplicate IPC response ID.");

                completion.TrySetResult(message.Payload);
            }
        }
        catch (OperationCanceledException) when (_executionCancellation.IsCancellationRequested)
        {
            // Normal worker cancellation.
        }
        catch (Exception ex)
        {
            _executionCancellation.Cancel();
            FailPending(ex);
        }
    }

    private void FailPending(Exception exception)
    {
        foreach (var item in _pending)
        {
            if (_pending.TryRemove(item.Key, out var completion))
                completion.TrySetException(exception);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_executionCancellation.IsCancellationRequested)
            _executionCancellation.Cancel();

        if (_readerTask is not null)
        {
            try { await _readerTask; }
            catch (OperationCanceledException) { }
        }

        _writeLock.Dispose();
    }
}
