using System.Text.Json;
using MateMCP.Agent.Tools;

namespace MateMCP.Agent.Tests;

public sealed class CodeModeScriptRuntimeTests
{
    private const string Catalog = """
        [
          {
            "name": "project_list",
            "description": "List configured projects",
            "inputSchema": { "type": "object", "properties": {} }
          }
        ]
        """;

    [Fact]
    public async Task Exposes_catalog_and_tool_bridge_without_host_globals()
    {
        var runtime = new CodeModeScriptRuntime(TimeSpan.FromSeconds(2));
        var result = await runtime.ExecuteAsync(
            """
            const catalog = tools.list();
            const projectResult = tools.call("project_list", {});
            return {
                names: catalog.map(tool => tool.name),
                data: projectResult.text,
                hasProcess: typeof process !== "undefined",
                hasFetch: typeof fetch !== "undefined",
                bridgeVisible: typeof globalThis.__mate_call !== "undefined"
            };
            """,
            Catalog,
            (name, _) => JsonSerializer.Serialize(new
            {
                id = "call-1",
                name,
                isError = false,
                text = "project-list-result"
            }),
            _ => "[]",
            _ => { },
            CancellationToken.None);

        using var document = JsonDocument.Parse(result);
        var root = document.RootElement;
        Assert.Equal("project_list", root.GetProperty("names")[0].GetString());
        Assert.Equal("project-list-result", root.GetProperty("data").GetString());
        Assert.False(root.GetProperty("hasProcess").GetBoolean());
        Assert.False(root.GetProperty("hasFetch").GetBoolean());
        Assert.False(root.GetProperty("bridgeVisible").GetBoolean());
    }

    [Fact]
    public async Task Supports_parallel_tool_calls_through_bounded_bridge()
    {
        var runtime = new CodeModeScriptRuntime(TimeSpan.FromSeconds(3));
        var active = 0;
        var maximumActive = 0;

        async Task<string> Invoke(string name, string _, CancellationToken cancellationToken)
        {
            var current = Interlocked.Increment(ref active);
            UpdateMaximum(ref maximumActive, current);
            try
            {
                await Task.Delay(80, cancellationToken);
                return JsonSerializer.Serialize(new { id = name, name, isError = false, text = name });
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        string InvokeParallel(string operationsJson)
        {
            using var operations = JsonDocument.Parse(operationsJson);
            var pending = operations.RootElement.EnumerateArray()
                .Select(item => Invoke(
                    item.GetProperty("name").GetString()!,
                    "{}",
                    CancellationToken.None))
                .ToArray();
            return "[" + string.Join(",", Task.WhenAll(pending).GetAwaiter().GetResult()) + "]";
        }

        var result = await runtime.ExecuteAsync(
            """
            const results = tools.parallel([
                { name: "project_list", arguments: {} },
                { name: "project_list", arguments: {} }
            ]);
            return results.map(item => item.text);
            """,
            Catalog,
            (name, _) => JsonSerializer.Serialize(new { id = name, name, isError = false, text = name }),
            InvokeParallel,
            _ => { },
            CancellationToken.None);

        using var document = JsonDocument.Parse(result);
        Assert.Equal(2, document.RootElement.GetArrayLength());
        Assert.True(maximumActive >= 2, "tools.parallel should overlap the host tool operations.");
    }

    [Fact]
    public async Task Includes_selected_intermediate_result_on_request()
    {
        var runtime = new CodeModeScriptRuntime(TimeSpan.FromSeconds(2));
        string? included = null;

        var result = await runtime.ExecuteAsync(
            """
            const item = tools.call("project_list", {});
            tools.include(item.id);
            return { selected: item.id };
            """,
            Catalog,
            (_, _) => JsonSerializer.Serialize(new
            {
                id = "call-1",
                name = "project_list",
                isError = false,
                text = "selected-content"
            }),
            _ => "[]",
            id => included = id,
            CancellationToken.None);

        using var document = JsonDocument.Parse(result);
        Assert.Equal("call-1", document.RootElement.GetProperty("selected").GetString());
        Assert.Equal("call-1", included);
    }

    [Fact]
    public async Task Rejects_dynamic_code_compilation()
    {
        var runtime = new CodeModeScriptRuntime(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<Exception>(() => runtime.ExecuteAsync(
            """return new Function("return 1")();""",
            Catalog,
            (_, _) => "{}",
            _ => "[]",
            _ => { },
            CancellationToken.None));
    }

    [Fact]
    public async Task Rejects_malformed_javascript()
    {
        var runtime = new CodeModeScriptRuntime(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ExecuteAsync(
            "return {",
            Catalog,
            (_, _) => "{}",
            _ => "[]",
            _ => { },
            CancellationToken.None));
    }

    [Fact]
    public async Task Enforces_source_and_result_size_limits()
    {
        var runtime = new CodeModeScriptRuntime(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAsync<ArgumentException>(() => runtime.ExecuteAsync(
            new string(' ', CodeModeScriptRuntime.MaxSourceBytes + 1),
            Catalog,
            (_, _) => "{}",
            _ => "[]",
            _ => { },
            CancellationToken.None));

        await Assert.ThrowsAsync<InvalidOperationException>(() => runtime.ExecuteAsync(
            """return "x".repeat(300000);""",
            Catalog,
            (_, _) => "{}",
            _ => "[]",
            _ => { },
            CancellationToken.None));
    }

    [Fact]
    public async Task Enforces_synchronous_execution_timeout()
    {
        var runtime = new CodeModeScriptRuntime(TimeSpan.FromMilliseconds(250), maxStatements: 1_000_000);

        await Assert.ThrowsAnyAsync<Exception>(() => runtime.ExecuteAsync(
            "let index = 0; while (true) { index++; }",
            Catalog,
            (_, _) => "{}",
            _ => "[]",
            _ => { },
            CancellationToken.None));
    }

    private static void UpdateMaximum(ref int maximum, int candidate)
    {
        while (true)
        {
            var current = Volatile.Read(ref maximum);
            if (candidate <= current) return;
            if (Interlocked.CompareExchange(ref maximum, candidate, current) == current) return;
        }
    }
}
