using System.Text;
using System.Text.Json;

namespace MateMCP.Agent.Tools;

public interface ICodeModeWorkerSession : IAsyncDisposable
{
    Stream HostToWorker { get; }
    Stream WorkerToHost { get; }
    Task KillAsync();
}

/// <summary>
/// Dispatches worker IPC requests back into the trusted Agent host.
/// The session must be created by a platform launcher that enforces OS isolation.
/// </summary>
public sealed class CodeModeWorkerSupervisor
{
    public const long ExecutionId = 1;

    private const int MaxSourceBytes = 64 * 1024;
    private const int MaxCatalogBytes = 1024 * 1024;
    private const int MaxToolNameLength = 128;
    private const int MaxArgumentsBytes = 64 * 1024;
    private const int MaxBatchBytes = 256 * 1024;
    private const int MaxBatchOperations = CodeModeExecutor.MaxConcurrentToolCalls;
    private const int MaxCallIdLength = 256;
    private const int MaxResultBytes = 6 * 1024 * 1024;
    private const int MaxErrorMessageLength = 4_000;

    public async Task<string> ExecuteAsync(
        ICodeModeWorkerSession session,
        string source,
        string catalogJson,
        Func<string, string, CancellationToken, Task<string>> invokeToolAsync,
        Func<string, CancellationToken, Task<string>> invokeBatchAsync,
        Func<string, CancellationToken, Task> includeResultAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);

        var completed = false;
        var lastRequestId = ExecutionId;

        try
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(catalogJson);
            ArgumentNullException.ThrowIfNull(invokeToolAsync);
            ArgumentNullException.ThrowIfNull(invokeBatchAsync);
            ArgumentNullException.ThrowIfNull(includeResultAsync);

            if (Encoding.UTF8.GetByteCount(source) > MaxSourceBytes)
                throw new InvalidDataException($"Code Mode source exceeds the {MaxSourceBytes} byte limit.");

            var allowedTools = ParseToolCatalog(catalogJson);
            var request = CodeModeWorkerProtocol.SerializeMessage(
                "execute",
                ExecutionId,
                new { source, catalogJson });

            await CodeModeWorkerProtocol.WriteFrameAsync(
                session.HostToWorker,
                request,
                cancellationToken);

            while (true)
            {
                var frame = await CodeModeWorkerProtocol.ReadFrameAsync(
                    session.WorkerToHost,
                    cancellationToken: cancellationToken);
                if (frame is null)
                {
                    if (session is MacOSAppSandboxWorkerSession macOSSession && macOSSession.PhysicalFootprintLimitExceeded)
                        throw new CodeModeWorkerException("resource_limit", "The macOS Code Mode Worker exceeded its physical-memory budget and was terminated.");
                    if (session is MacOSAppSandboxWorkerSession failedMonitorSession && failedMonitorSession.PhysicalFootprintMonitorFailed)
                        throw new CodeModeWorkerException("resource_monitor", "The macOS Code Mode Worker resource monitor failed; the Worker was terminated.");
                    throw new EndOfStreamException("Code Mode worker exited before sending a terminal message.");
                }

                var message = CodeModeWorkerProtocol.DeserializeMessage(frame);
                switch (message.Type)
                {
                    case "invoke":
                        {
                            ValidateRequestId(message.Id, ref lastRequestId);
                            var name = GetRequiredString(message.Payload, "name");
                            var argumentsJson = GetRequiredString(message.Payload, "argumentsJson");
                            ValidateToolName(name, allowedTools);
                            ValidateArguments(argumentsJson);

                            var result = await invokeToolAsync(name, argumentsJson, cancellationToken);
                            await WriteInvokeResultAsync(session, message.Id, result, cancellationToken);
                            break;
                        }

                    case "invoke_batch":
                        {
                            ValidateRequestId(message.Id, ref lastRequestId);
                            var operationsJson = GetRequiredString(message.Payload, "operationsJson");
                            ValidateBatch(operationsJson, allowedTools);

                            var result = await invokeBatchAsync(operationsJson, cancellationToken);
                            await WriteInvokeResultAsync(session, message.Id, result, cancellationToken);
                            break;
                        }

                    case "include":
                        {
                            ValidateRequestId(message.Id, ref lastRequestId);
                            var callId = GetRequiredString(message.Payload, "callId");
                            if (callId.Length is < 1 or > MaxCallIdLength)
                                throw new InvalidDataException("Worker result reference is invalid.");

                            await includeResultAsync(callId, cancellationToken);
                            await WriteInvokeResultAsync(session, message.Id, string.Empty, cancellationToken);
                            break;
                        }

                    case "completed":
                        {
                            if (message.Id != ExecutionId)
                                throw new InvalidDataException("Worker completion has an unexpected execution ID.");

                            var resultJson = GetRequiredString(message.Payload, "resultJson");
                            ValidateResultJson(resultJson);
                            completed = true;
                            return resultJson;
                        }

                    case "failed":
                        {
                            if (message.Id != ExecutionId)
                                throw new InvalidDataException("Worker failure has an unexpected execution ID.");

                            var category = GetRequiredString(message.Payload, "category");
                            var errorMessage = GetRequiredString(message.Payload, "message");
                            if (category.Length is < 1 or > 64)
                                throw new InvalidDataException("Worker failure category is invalid.");
                            if (errorMessage.Length > MaxErrorMessageLength)
                                errorMessage = errorMessage[..MaxErrorMessageLength];

                            throw new CodeModeWorkerException(category, errorMessage);
                        }

                    default:
                        throw new InvalidDataException("Worker sent an unexpected IPC message type.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await TrySendCancellationAsync(session);
            await TryKillAsync(session);
            throw;
        }
        catch
        {
            if (!completed)
                await TryKillAsync(session);
            throw;
        }
        finally
        {
            await session.DisposeAsync();
        }
    }

    private static void ValidateRequestId(long id, ref long lastRequestId)
    {
        if (id <= lastRequestId)
            throw new InvalidDataException("Worker IPC request IDs must increase strictly.");
        lastRequestId = id;
    }
    private static HashSet<string> ParseToolCatalog(string catalogJson)
    {
        if (Encoding.UTF8.GetByteCount(catalogJson) > MaxCatalogBytes)
            throw new InvalidDataException("Worker tool catalog exceeds the IPC limit.");

        using var document = JsonDocument.Parse(catalogJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Worker tool catalog must be a JSON array.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in document.RootElement.EnumerateArray())
        {
            if (tool.ValueKind != JsonValueKind.Object ||
                !tool.TryGetProperty("name", out var nameElement) ||
                nameElement.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException("Worker tool catalog contains an invalid entry.");
            }

            var name = nameElement.GetString()!;
            if (name.Length is < 1 or > MaxToolNameLength || !names.Add(name))
                throw new InvalidDataException("Worker tool catalog contains an invalid or duplicate tool name.");
        }

        if (names.Count == 0)
            throw new InvalidDataException("Worker tool catalog cannot be empty.");

        return names;
    }

    private static void ValidateToolName(string name, HashSet<string> allowedTools)
    {
        if (name.Length is < 1 or > MaxToolNameLength || !allowedTools.Contains(name))
            throw new InvalidDataException("Worker requested a tool outside the supplied catalog.");
    }

    private static void ValidateArguments(string argumentsJson)
    {
        if (Encoding.UTF8.GetByteCount(argumentsJson) > MaxArgumentsBytes)
            throw new InvalidDataException("Worker tool arguments exceed the IPC limit.");

        using var arguments = JsonDocument.Parse(argumentsJson);
        if (arguments.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Worker tool arguments must be a JSON object.");
    }

    private static void ValidateBatch(string operationsJson, HashSet<string> allowedTools)
    {
        if (Encoding.UTF8.GetByteCount(operationsJson) > MaxBatchBytes)
            throw new InvalidDataException("Worker batch arguments exceed the IPC limit.");

        using var document = JsonDocument.Parse(operationsJson);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Worker batch must be a JSON array.");

        var count = 0;
        foreach (var operation in document.RootElement.EnumerateArray())
        {
            count++;
            if (count > MaxBatchOperations ||
                operation.ValueKind != JsonValueKind.Object ||
                !operation.TryGetProperty("name", out var nameElement) ||
                nameElement.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException("Worker batch contains an invalid or excessive operation.");
            }

            ValidateToolName(nameElement.GetString()!, allowedTools);
            if (operation.TryGetProperty("arguments", out var arguments) &&
                (arguments.ValueKind != JsonValueKind.Object ||
                 Encoding.UTF8.GetByteCount(arguments.GetRawText()) > MaxArgumentsBytes))
            {
                throw new InvalidDataException("Worker batch arguments must be bounded JSON objects when supplied.");
            }
        }

        if (count == 0)
            throw new InvalidDataException("Worker batch must contain at least one operation.");
    }

    private static void ValidateResultJson(string resultJson)
    {
        if (Encoding.UTF8.GetByteCount(resultJson) > MaxResultBytes)
            throw new InvalidDataException("Worker result exceeds the aggregate result limit.");

        using var result = JsonDocument.Parse(resultJson);
    }

    private static string GetRequiredString(JsonElement payload, string propertyName)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty(propertyName, out var value) ||
            value.ValueKind != JsonValueKind.String)
        {
            throw new InvalidDataException($"Worker IPC property '{propertyName}' is required.");
        }

        return value.GetString()!;
    }

    private static async Task WriteInvokeResultAsync(
        ICodeModeWorkerSession session,
        long requestId,
        string result,
        CancellationToken cancellationToken)
    {
        if (Encoding.UTF8.GetByteCount(result) > MaxResultBytes)
            throw new InvalidDataException("Host tool result exceeds the worker IPC result limit.");

        var response = CodeModeWorkerProtocol.SerializeMessage(
            "invoke_result",
            requestId,
            new { result });
        await CodeModeWorkerProtocol.WriteFrameAsync(session.HostToWorker, response, cancellationToken);
    }

    private static async Task TrySendCancellationAsync(ICodeModeWorkerSession session)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            var message = CodeModeWorkerProtocol.SerializeMessage(
                "cancelled",
                ExecutionId,
                new { reason = "host_cancelled" });
            await CodeModeWorkerProtocol.WriteFrameAsync(
                session.HostToWorker,
                message,
                timeout.Token);
        }
        catch (Exception)
        {
            // Process termination remains the authoritative cancellation mechanism.
        }
    }

    private static async Task TryKillAsync(ICodeModeWorkerSession session)
    {
        try
        {
            await session.KillAsync();
        }
        catch (Exception)
        {
            // Preserve the primary execution/protocol failure.
        }
    }
}

public sealed class CodeModeWorkerException(string category, string message) : Exception(message)
{
    public string Category { get; } = category;
}
