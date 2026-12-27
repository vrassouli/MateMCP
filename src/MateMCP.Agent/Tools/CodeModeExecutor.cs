using System.Diagnostics;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MateMCP.Agent.Audit;
using MateMCP.Agent.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MateMCP.Agent.Tools;

public interface ICodeModeExecutor
{
    Task<IEnumerable<ContentBlock>> ExecuteAsync(
        string source,
        ClaimsPrincipal user,
        McpServer server,
        IServiceProvider requestServices,
        CancellationToken cancellationToken);
}

/// <summary>Composes existing MCP tools through the SDK's own argument binding and invocation path.</summary>
public sealed class CodeModeExecutor(AuditLog audit, IConfiguration configuration, CodeModeAdmission? admission = null) : ICodeModeExecutor
{
    public const int MaxToolCalls = 32;
    public const int MaxConcurrentToolCalls = 4;
    public const int MaxArgumentsBytes = 64 * 1024;
    public const int MaxSingleToolResultBytes = 2 * 1024 * 1024;
    public const int MaxIntermediateBytes = 6 * 1024 * 1024;
    private static readonly TimeSpan MaxExecutionTime = TimeSpan.FromSeconds(90);

    private static readonly string[] AllowedToolNameArray =
    [
        "project_list", "project_get", "project_resolve",
        "filesystem_projects", "filesystem_list", "filesystem_stat", "filesystem_read",
        "browser_open", "browser_snapshot", "browser_screenshot", "browser_set_viewport",
        "browser_reload", "browser_back", "browser_forward", "browser_diagnostics", "browser_wait_for",
        "visual_viewports", "visual_capture", "visual_compare"
    ];

    public static IReadOnlyList<string> AllowedToolNames { get; } = Array.AsReadOnly(AllowedToolNameArray);
    private static readonly HashSet<string> AllowedTools = new(AllowedToolNames, StringComparer.Ordinal);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly CodeModeScriptRuntime _runtime = new();

    public async Task<IEnumerable<ContentBlock>> ExecuteAsync(
        string source,
        ClaimsPrincipal user,
        McpServer server,
        IServiceProvider requestServices,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(requestServices);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var limits = requestServices.GetService<AgentRuntimeLimitsProvider>()?.Current.Operational;
        timeout.CancelAfter(limits is null ? MaxExecutionTime : TimeSpan.FromSeconds(limits.CodeModeTimeoutSeconds));
        var ct = timeout.Token;
        using var executionLease = admission is null ? null : await admission.AcquireAsync(ct);
        var parallelLimit = limits?.MaxCodeModeParallelCalls ?? MaxConcurrentToolCalls;
        var stopwatch = Stopwatch.StartNew();
        var internalCalls = 0;
        var failures = 0;
        long argumentBytes = 0;
        long intermediateBytes = 0;
        var calls = new Dictionary<string, ToolCallRecord>(StringComparer.Ordinal);
        var selectedContent = new List<ContentBlock>();
        var selectedIds = new HashSet<string>(StringComparer.Ordinal);
        var contentLock = new object();
        using var concurrency = new SemaphoreSlim(parallelLimit, parallelLimit);

        // Reuse the incoming MCP request scope. Creating a second scope here would
        // give internal tool calls different scoped dependencies from the outer call.
        var tools = CreateToolCatalog(requestServices);
        var catalogJson = JsonSerializer.Serialize(tools.Values
            .OrderBy(tool => tool.Name, StringComparer.Ordinal)
            .Select(tool => new
            {
                name = tool.Name,
                description = tool.Tool.ProtocolTool.Description,
                inputSchema = tool.Tool.ProtocolTool.InputSchema
            }), JsonOptions);

        async Task<string> InvokeToolAsync(string name, string argumentsJson, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!tools.TryGetValue(name, out var registered))
                throw new InvalidOperationException($"Tool '{name}' is not available in Code Mode.");

            var callNumber = 0;
            var callStopwatch = Stopwatch.StartNew();
            var concurrencyAcquired = false;
            try
            {
                callNumber = ReserveToolCall(ref internalCalls);

                var argumentSize = Encoding.UTF8.GetByteCount(argumentsJson);
                if (argumentSize > MaxArgumentsBytes)
                    throw new CodeModeLimitExceededException($"Arguments for '{name}' exceed the {MaxArgumentsBytes} byte limit.");
                Interlocked.Add(ref argumentBytes, argumentSize);

                using var argumentDocument = JsonDocument.Parse(argumentsJson);
                if (argumentDocument.RootElement.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Tool arguments must be a JSON object.", nameof(argumentsJson));

                var argumentMap = argumentDocument.RootElement.EnumerateObject()
                    .ToDictionary(property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal);
                var parameters = new CallToolRequestParams
                {
                    Name = name,
                    Arguments = argumentMap
                };

                await concurrency.WaitAsync(token);
                concurrencyAcquired = true;

                var rpcRequest = new JsonRpcRequest
                {
                    Method = "tools/call",
                    Params = JsonSerializer.SerializeToNode(parameters, JsonOptions)
                };
                var requestContext = new RequestContext<CallToolRequestParams>(server, rpcRequest, parameters)
                {
                    Services = requestServices,
                    User = user,
                    MatchedPrimitive = registered.Tool
                };

                var result = await registered.Tool.InvokeAsync(requestContext, token);
                var content = result.Content?.ToArray() ?? [];
                var contentBytes = GetContentBytes(content);
                var structuredJson = result.StructuredContent is null
                    ? null
                    : JsonSerializer.Serialize(result.StructuredContent, JsonOptions);
                contentBytes = checked(contentBytes + (structuredJson is null ? 0 : Encoding.UTF8.GetByteCount(structuredJson)));

                if (contentBytes > MaxSingleToolResultBytes)
                    throw new CodeModeLimitExceededException($"Tool '{name}' returned more than the {MaxSingleToolResultBytes} byte result limit.");

                ReserveIntermediateBytes(ref intermediateBytes, contentBytes);

                var text = string.Join("\n", content.OfType<TextContentBlock>().Select(block => block.Text));
                if (structuredJson is not null)
                    text = string.IsNullOrEmpty(text) ? structuredJson : text + "\n" + structuredJson;

                var isError = result.IsError == true;
                var id = $"call-{callNumber}";
                var record = new ToolCallRecord(id, name, isError, text, content, contentBytes);
                lock (contentLock) calls.Add(id, record);
                if (isError) Interlocked.Increment(ref failures);

                await audit.WriteAsync(
                    "codemode.tool",
                    name,
                    $"{(isError ? "error" : "ok")}:durationMs={callStopwatch.ElapsedMilliseconds}:bytes={contentBytes}",
                    token);

                return JsonSerializer.Serialize(new
                {
                    id,
                    name,
                    isError,
                    text,
                    contentBlocks = content.Length,
                    imageBlocks = content.Count(block => block is ImageContentBlock)
                }, JsonOptions);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Interlocked.Increment(ref failures);
                await audit.WriteAsync("codemode.tool", name, "cancelled", CancellationToken.None);
                throw;
            }
            catch (CodeModeLimitExceededException ex)
            {
                Interlocked.Increment(ref failures);
                await audit.WriteAsync(
                    "codemode.tool",
                    name,
                    $"limit:{ex.Message}:durationMs={callStopwatch.ElapsedMilliseconds}",
                    CancellationToken.None);
                throw;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref failures);
                var errorText = string.IsNullOrWhiteSpace(ex.Message)
                    ? $"Tool '{name}' failed ({ex.GetType().Name})."
                    : ex.Message;
                if (errorText.Length > 8_000) errorText = errorText[..8_000] + "…";

                var content = new ContentBlock[] { new TextContentBlock { Text = errorText } };
                var contentBytes = Encoding.UTF8.GetByteCount(errorText);
                if (contentBytes > MaxSingleToolResultBytes)
                    throw new CodeModeLimitExceededException($"Tool '{name}' error details exceed the {MaxSingleToolResultBytes} byte result limit.");

                try
                {
                    ReserveIntermediateBytes(ref intermediateBytes, contentBytes);
                }
                catch (CodeModeLimitExceededException limit)
                {
                    await audit.WriteAsync(
                        "codemode.tool",
                        name,
                        $"limit:{limit.Message}:durationMs={callStopwatch.ElapsedMilliseconds}",
                        CancellationToken.None);
                    throw;
                }

                var id = $"call-{callNumber}";
                lock (contentLock)
                    calls.Add(id, new ToolCallRecord(id, name, true, errorText, content, contentBytes));

                await audit.WriteAsync(
                    "codemode.tool",
                    name,
                    $"error:{ex.GetType().Name}:durationMs={callStopwatch.ElapsedMilliseconds}:bytes={contentBytes}",
                    CancellationToken.None);

                // Preserve normal MCP tool-call semantics: a tool failure is a result the
                // program can inspect and branch on, not a failure of the whole Code Mode run.
                return JsonSerializer.Serialize(new
                {
                    id,
                    name,
                    isError = true,
                    text = errorText,
                    contentBlocks = 1,
                    imageBlocks = 0
                }, JsonOptions);
            }
            finally
            {
                callStopwatch.Stop();
                if (concurrencyAcquired) concurrency.Release();
            }
        }

        async Task<string> InvokeParallelAsync(string operationsJson, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var operationsDocument = JsonDocument.Parse(operationsJson);
            if (operationsDocument.RootElement.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("Parallel operations must be a JSON array.", nameof(operationsJson));

            var operations = operationsDocument.RootElement.EnumerateArray().ToArray();
            if (operations.Length < 1 || operations.Length > parallelLimit)
                throw new CodeModeLimitExceededException($"A parallel batch must contain between 1 and {parallelLimit} operations.");

            if (Volatile.Read(ref internalCalls) + operations.Length > MaxToolCalls)
                throw new CodeModeLimitExceededException($"Code Mode exceeded the limit of {MaxToolCalls} internal tool calls.");

            var pendingCalls = new List<PendingToolCall>(operations.Length);
            foreach (var operation in operations)
            {
                if (operation.ValueKind != JsonValueKind.Object ||
                    !operation.TryGetProperty("name", out var nameElement) ||
                    nameElement.ValueKind != JsonValueKind.String)
                    throw new ArgumentException("Each parallel operation requires a string name.", nameof(operationsJson));

                var name = nameElement.GetString()!;
                if (!tools.ContainsKey(name))
                    throw new InvalidOperationException($"Tool '{name}' is not available in Code Mode.");

                var argumentsJson = operation.TryGetProperty("arguments", out var argumentElement)
                    ? argumentElement.GetRawText()
                    : "{}";
                if (Encoding.UTF8.GetByteCount(argumentsJson) > MaxArgumentsBytes)
                    throw new CodeModeLimitExceededException($"Arguments for '{name}' exceed the {MaxArgumentsBytes} byte limit.");

                using var argumentDocument = JsonDocument.Parse(argumentsJson);
                if (argumentDocument.RootElement.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException("Tool arguments must be a JSON object.", nameof(operationsJson));

                pendingCalls.Add(new PendingToolCall(name, argumentsJson));
            }

            var pending = pendingCalls
                .Select(operation => InvokeToolAsync(operation.Name, operation.ArgumentsJson, token))
                .ToArray();
            var results = await Task.WhenAll(pending).ConfigureAwait(false);
            return "[" + string.Join(",", results) + "]";
        }
        void IncludeResult(string callId)
        {
            lock (contentLock)
            {
                if (!calls.TryGetValue(callId, out var record))
                    throw new InvalidOperationException($"Tool result '{callId}' does not exist or has not completed.");
                if (!selectedIds.Add(callId)) return;
                selectedContent.AddRange(record.Content);
            }
        }

        try
        {
            var resultJson = await ExecuteScriptAsync(source, catalogJson, InvokeToolAsync, InvokeParallelAsync, IncludeResult, ct);
            using var resultDocument = JsonDocument.Parse(resultJson);
            var result = resultDocument.RootElement.Clone();
            stopwatch.Stop();

            var imageCount = selectedContent.Count(block => block is ImageContentBlock);
            var scriptResultBytes = Encoding.UTF8.GetByteCount(resultJson);
            var selectedContentBytes = GetContentBytes(selectedContent);
            var metrics = new
            {
                modelVisibleCalls = 1,
                internalToolInvocations = internalCalls,
                inputArgumentBytes = argumentBytes,
                intermediateOutputBytes = intermediateBytes,
                resultBytes = checked(scriptResultBytes + selectedContentBytes),
                scriptResultBytes,
                selectedContentBytes,
                wallClockMilliseconds = stopwatch.ElapsedMilliseconds,
                toolFailures = failures,
                selectedToolResults = selectedIds.Count,
                selectedImageBlocks = imageCount
            };
            await audit.WriteAsync(
                "codemode.execute",
                "javascript",
                $"ok:calls={internalCalls}:failures={failures}:intermediateBytes={intermediateBytes}:durationMs={stopwatch.ElapsedMilliseconds}",
                CancellationToken.None);

            var output = new List<ContentBlock>
            {
                new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(new { status = "completed", result, metrics }, JsonOptions)
                }
            };
            lock (contentLock) output.AddRange(selectedContent);
            return output;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            stopwatch.Stop();
            await audit.WriteAsync(
                "codemode.execute",
                "javascript",
                $"cancelled:calls={internalCalls}:durationMs={stopwatch.ElapsedMilliseconds}",
                CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            await audit.WriteAsync(
                "codemode.execute",
                "javascript",
                $"failed:{ex.GetType().Name}:calls={internalCalls}:durationMs={stopwatch.ElapsedMilliseconds}",
                CancellationToken.None);
            throw;
        }
    }

    private async Task<string> ExecuteScriptAsync(
        string source,
        string catalogJson,
        Func<string, string, CancellationToken, Task<string>> invokeToolAsync,
        Func<string, CancellationToken, Task<string>> invokeParallelAsync,
        Action<string> includeResult,
        CancellationToken cancellationToken)
    {
        if (!bool.TryParse(configuration["Mate:CodeMode:IsolatedWorkerEnabled"], out var isolatedWorkerEnabled) ||
            !isolatedWorkerEnabled)
        {
            return await _runtime.ExecuteAsync(
                source,
                catalogJson,
                (name, argumentsJson) => invokeToolAsync(name, argumentsJson, cancellationToken).GetAwaiter().GetResult(),
                operationsJson => invokeParallelAsync(operationsJson, cancellationToken).GetAwaiter().GetResult(),
                includeResult,
                cancellationToken);
        }

        ICodeModeWorkerSession session;
        if (OperatingSystem.IsWindowsVersionAtLeast(6, 2))
        {
            var workerAssemblyPath = typeof(CodeModeWorkerEntryPoint).Assembly.Location;
            session = WindowsAppContainerWorkerSession.Start(workerAssemblyPath);
        }
        else if (OperatingSystem.IsMacOS())
        {
            if (string.Equals(Environment.UserName, "root", StringComparison.Ordinal))
            {
                throw new PlatformNotSupportedException(
                    "Isolated Code Mode is not enabled for Elevated macOS Agent mode until root-mode sandbox behavior is validated.");
            }

            var workerBundlePath = Path.Combine(AppContext.BaseDirectory, MacOSAppSandboxWorkerSession.WorkerBundleName);
            session = MacOSAppSandboxWorkerSession.Start(workerBundlePath);
        }
        else
        {
            throw new PlatformNotSupportedException(
                "Isolated Code Mode is supported only on Windows and macOS. No in-process fallback is permitted when isolation is enabled.");
        }
        return await new CodeModeWorkerSupervisor().ExecuteAsync(
            session,
            source,
            catalogJson,
            invokeToolAsync,
            invokeParallelAsync,
            (callId, token) =>
            {
                token.ThrowIfCancellationRequested();
                includeResult(callId);
                return Task.CompletedTask;
            },
            cancellationToken);
    }
    private static Dictionary<string, RegisteredTool> CreateToolCatalog(IServiceProvider services)
    {
        var result = new Dictionary<string, RegisteredTool>(StringComparer.Ordinal);
        foreach (var type in typeof(CodeModeExecutor).Assembly.GetTypes().OrderBy(type => type.FullName, StringComparer.Ordinal))
        {
            var methods = type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
                .Where(method =>
                {
                    var attribute = method.GetCustomAttribute<McpServerToolAttribute>();
                    return attribute?.Name is not null && AllowedTools.Contains(attribute.Name);
                })
                .ToArray();
            if (methods.Length == 0) continue;

            var instance = ActivatorUtilities.CreateInstance(services, type);
            foreach (var method in methods)
            {
                var tool = McpServerTool.Create(method, instance, new McpServerToolCreateOptions
                {
                    Services = services
                });
                var name = tool.ProtocolTool.Name;
                if (!result.TryAdd(name, new RegisteredTool(name, tool)))
                    throw new InvalidOperationException($"Duplicate MCP tool name '{name}' found while building the Code Mode catalog.");
            }
        }

        if (result.Count == 0)
            throw new InvalidOperationException("No approved MCP tools were found for Code Mode.");
        return result;
    }

    private static int GetContentBytes(IEnumerable<ContentBlock> content)
    {
        var total = 0;
        foreach (var block in content)
        {
            var bytes = block is TextContentBlock text
                ? Encoding.UTF8.GetByteCount(text.Text)
                : JsonSerializer.SerializeToUtf8Bytes(block, block.GetType(), JsonOptions).Length;
            total = checked(total + bytes);
        }
        return total;
    }

    private static int ReserveToolCall(ref int current)
    {
        while (true)
        {
            var observed = Volatile.Read(ref current);
            if (observed >= MaxToolCalls)
                throw new CodeModeLimitExceededException($"Code Mode exceeded the limit of {MaxToolCalls} internal tool calls.");

            var requested = observed + 1;
            if (Interlocked.CompareExchange(ref current, requested, observed) == observed)
                return requested;
        }
    }
    private static long ReserveIntermediateBytes(ref long current, int bytes)
    {
        while (true)
        {
            var observed = Volatile.Read(ref current);
            var requested = checked(observed + bytes);
            if (requested > MaxIntermediateBytes)
                throw new CodeModeLimitExceededException($"Code Mode exceeded the {MaxIntermediateBytes} byte intermediate-output limit.");
            if (Interlocked.CompareExchange(ref current, requested, observed) == observed)
                return requested;
        }
    }

    private sealed class CodeModeLimitExceededException : InvalidOperationException
    {
        public CodeModeLimitExceededException(string message) : base(message) { }
    }

    private sealed record PendingToolCall(string Name, string ArgumentsJson);
    private sealed record RegisteredTool(string Name, McpServerTool Tool);
    private sealed record ToolCallRecord(string Id, string Name, bool IsError, string Text, IReadOnlyList<ContentBlock> Content, int Bytes);
}
