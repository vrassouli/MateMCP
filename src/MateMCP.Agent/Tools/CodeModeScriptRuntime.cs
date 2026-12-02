using System.Text;
using Jint;
using Jint.Runtime;

namespace MateMCP.Agent.Tools;

/// <summary>Runs a single JavaScript program with only the explicit MateMCP tool bridge available.</summary>
public sealed class CodeModeScriptRuntime(TimeSpan? engineTimeout = null, int maxStatements = 50_000)
{
    public const int MaxSourceBytes = 64 * 1024;
    public const int MaxResultBytes = 256 * 1024;
    public const int MaxConcurrentExecutions = 2;
    private static readonly SemaphoreSlim ExecutionSlots = new(MaxConcurrentExecutions, MaxConcurrentExecutions);
    private readonly TimeSpan _engineTimeout = engineTimeout ?? TimeSpan.FromSeconds(12);

    public async Task<string> ExecuteAsync(
        string source,
        string catalogJson,
        Func<string, string, string> invokeTool,
        Func<string, string> invokeParallel,
        Action<string> includeResult,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(catalogJson);
        ArgumentNullException.ThrowIfNull(invokeTool);
        ArgumentNullException.ThrowIfNull(invokeParallel);
        ArgumentNullException.ThrowIfNull(includeResult);

        if (Encoding.UTF8.GetByteCount(source) > MaxSourceBytes)
            throw new ArgumentException($"Code Mode source exceeds the {MaxSourceBytes} byte limit.", nameof(source));

        await ExecutionSlots.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                var engine = new Engine(options =>
                {
                    options.Strict = true;
                    options.Host.StringCompilationAllowed = false;
                    options.Interop.Enabled = false;
                    options.Interop.AllowGetType = false;
                    options.Interop.AllowSystemReflection = false;
                    options.Interop.AllowWrite = false;
                    options.MaxStatements(maxStatements);
                    options.LimitMemory(32 * 1024 * 1024);
                    options.TimeoutInterval(_engineTimeout);
                    options.CancellationToken(cancellationToken);

                    // Jint 4.x leaves the native-stack guard disabled by default.
                    // Code Mode executes generated scripts, so enable the guard as
                    // defense in depth and impose a deterministic recursion ceiling.
                    options.Constraints.StackOverflowGuard = true;
                    options.Constraints.MaxRecursionDepth = 64;
                    options.Constraints.MaxArraySize = 10_000;
                    options.Constraints.RegexTimeout = TimeSpan.FromSeconds(1);
                    options.Constraints.PromiseTimeout = TimeSpan.FromSeconds(1);
                    options.Constraints.MaxAtomicsPauseIterations = 100;
                });

                // Code Mode has no shared-memory or worker use case. Removing these
                // globals prevents a script from blocking the Agent thread in
                // Atomics.wait() on a SharedArrayBuffer that nobody can notify.
                engine.Execute("""
                    Object.defineProperty(globalThis, "SharedArrayBuffer", {
                        value: undefined, writable: false, configurable: false
                    });
                    Object.defineProperty(globalThis, "Atomics", {
                        value: undefined, writable: false, configurable: false
                    });
                    """);

                engine.SetValue("__mate_list", new Func<string>(() => catalogJson));
                engine.SetValue("__mate_call", new Func<string, string, string>(invokeTool));
                engine.SetValue("__mate_parallel", new Func<string, string>(invokeParallel));
                engine.SetValue("__mate_include", new Action<string>(includeResult));

                var wrappedSource = """
                    (() => {
                        const listTools = globalThis.__mate_list;
                        const callTool = globalThis.__mate_call;
                        const parallelTools = globalThis.__mate_parallel;
                        const includeResult = globalThis.__mate_include;
                        delete globalThis.__mate_list;
                        delete globalThis.__mate_call;
                        delete globalThis.__mate_parallel;
                        delete globalThis.__mate_include;
                        globalThis.tools = Object.freeze({
                            list: () => JSON.parse(listTools()),
                            call: (name, args = {}) => JSON.parse(callTool(String(name), JSON.stringify(args ?? {}))),
                            parallel: (operations) => JSON.parse(parallelTools(JSON.stringify(operations))),
                            include: (callId) => includeResult(String(callId))
                        });
                    })();
                    JSON.stringify((() => {
                    """ + source + "\n})());";

                try
                {
                    var result = engine.Evaluate(wrappedSource, "<codemode>");
                    cancellationToken.ThrowIfCancellationRequested();
                    var json = result.IsString() ? result.AsString() : "null";
                    if (Encoding.UTF8.GetByteCount(json) > MaxResultBytes)
                        throw new InvalidOperationException($"Code Mode result exceeds the {MaxResultBytes} byte limit.");
                    return json;
                }
                catch (Jint.Runtime.ExecutionCanceledException ex) when (cancellationToken.IsCancellationRequested)
                {
                    throw new OperationCanceledException("Code Mode JavaScript execution was cancelled.", ex, cancellationToken);
                }
                catch (JavaScriptException ex)
                {
                    throw new InvalidOperationException($"Code Mode JavaScript failed: {ex.Message}", ex);
                }
            }, CancellationToken.None);
        }
        finally
        {
            ExecutionSlots.Release();
        }
    }
}
