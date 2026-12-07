using System.Text.Json.Nodes;
using MateMCP.Agent.Configuration;
using MateMCP.Agent.Tools;

namespace MateMCP.Agent.Tests;

public sealed class CodeModeSettingsStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matemcp-code-mode-settings-" + Guid.NewGuid().ToString("N"));
    private string ConfigurationPath => Path.Combine(_root, "appsettings.json");

    [Fact]
    public async Task Defaults_to_automatic_and_preserves_unrelated_configuration()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(ConfigurationPath, """
            {
              "Unrelated": { "Keep": true },
              "Mate": { "BindAddress": "127.0.0.1", "CodeMode": { "CustomSetting": "preserve-me" } }
            }
            """);

        var store = new CodeModeSettingsStore(ConfigurationPath);
        var defaults = await store.GetAsync();
        Assert.Equal(CodeModeToolSelectionMode.Automatic, defaults.ToolSelectionMode);
        Assert.False(defaults.IsolatedWorkerEnabled);

        await store.UpdateAsync(new CodeModeSettingsUpdate(CodeModeToolSelectionMode.PreferCodeMode, false));
        var saved = JsonNode.Parse(await File.ReadAllTextAsync(ConfigurationPath))!;
        Assert.True(saved["Unrelated"]!["Keep"]!.GetValue<bool>());
        Assert.Equal("127.0.0.1", saved["Mate"]!["BindAddress"]!.GetValue<string>());
        Assert.Equal("preserve-me", saved["Mate"]!["CodeMode"]!["CustomSetting"]!.GetValue<string>());
        Assert.Equal("PreferCodeMode", saved["Mate"]!["CodeMode"]!["ToolSelectionMode"]!.GetValue<string>());
        Assert.False(saved["Mate"]!["CodeMode"]!["IsolatedWorkerEnabled"]!.GetValue<bool>());
    }

    [Fact]
    public async Task False_environment_override_locks_isolation_without_blocking_tool_preference_updates()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(ConfigurationPath, """
            {
              "Mate": {
                "CodeMode": {
                  "ToolSelectionMode": "Automatic",
                  "IsolatedWorkerEnabled": true
                }
              }
            }
            """);

        const string variable = "MATEMCP_Mate__CodeMode__IsolatedWorkerEnabled";
        var original = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "false");
            var store = new CodeModeSettingsStore(ConfigurationPath);

            var current = await store.GetAsync();
            Assert.True(current.IsolationEnvironmentOverride);
            Assert.False(current.IsolatedWorkerEnabled);

            var saved = await store.UpdateAsync(new CodeModeSettingsUpdate(CodeModeToolSelectionMode.TraditionalMcp, false));
            Assert.True(saved.IsolationEnvironmentOverride);
            Assert.False(saved.IsolatedWorkerEnabled);
            Assert.False(saved.RestartRequired);

            var persisted = JsonNode.Parse(await File.ReadAllTextAsync(ConfigurationPath))!;
            Assert.Equal("TraditionalMcp", persisted["Mate"]!["CodeMode"]!["ToolSelectionMode"]!.GetValue<string>());
            Assert.True(persisted["Mate"]!["CodeMode"]!["IsolatedWorkerEnabled"]!.GetValue<bool>());

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                store.UpdateAsync(new CodeModeSettingsUpdate(CodeModeToolSelectionMode.Automatic, true)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    [Fact]
    public async Task Invalid_environment_override_is_visible_and_fails_closed()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(ConfigurationPath, """
            { "Mate": { "CodeMode": { "IsolatedWorkerEnabled": true } } }
            """);

        const string variable = "MATEMCP_Mate__CodeMode__IsolatedWorkerEnabled";
        var original = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "not-a-boolean");
            var store = new CodeModeSettingsStore(ConfigurationPath);

            var current = await store.GetAsync();
            Assert.True(current.IsolationEnvironmentOverride);
            Assert.False(current.IsolatedWorkerEnabled);
            Assert.Contains("not a valid boolean", current.IsolationUnavailableReason);

            var saved = await store.UpdateAsync(new CodeModeSettingsUpdate(CodeModeToolSelectionMode.PreferCodeMode, false));
            Assert.True(saved.IsolationEnvironmentOverride);
            Assert.False(saved.IsolatedWorkerEnabled);
            Assert.Contains("not a valid boolean", saved.IsolationUnavailableReason);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    [Fact]
    public async Task Rejects_unknown_tool_selection_mode_without_mutating_configuration()
    {
        Directory.CreateDirectory(_root);
        const string original = "{ \"Mate\": { \"BindAddress\": \"127.0.0.1\" } }";
        await File.WriteAllTextAsync(ConfigurationPath, original);
        var store = new CodeModeSettingsStore(ConfigurationPath);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            store.UpdateAsync(new CodeModeSettingsUpdate((CodeModeToolSelectionMode)99, false)));

        Assert.Equal(original, await File.ReadAllTextAsync(ConfigurationPath));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { }
    }
}

public sealed class CodeModeServerInstructionsTests
{
    [Fact]
    public void Automatic_selects_composed_reads_and_explains_when_to_stay_direct()
    {
        var instructions = CodeModeServerInstructions.Build(CodeModeToolSelectionMode.Automatic);
        Assert.Contains("Choose automatically", instructions);
        Assert.Contains("codemode_execute", instructions);
        Assert.Contains("two or more supported read/inspect calls", instructions);
        Assert.Contains("deterministic result-based branching", instructions);
        Assert.Contains("up to four independent parallel reads", instructions);
        Assert.Contains("model-level reasoning", instructions);
        Assert.Contains("simple single operation", instructions);
        Assert.Contains("tools.list()", instructions);
        Assert.Contains("tools.call()", instructions);
        Assert.Contains("tools.parallel()", instructions);
        Assert.Contains("isError", instructions);
        Assert.Contains("traditional MCP tools", instructions);
    }

    [Fact]
    public void PreferCodeMode_biases_supported_compositions_without_overusing_it()
    {
        var instructions = CodeModeServerInstructions.Build(CodeModeToolSelectionMode.PreferCodeMode);
        Assert.Contains("Prefer codemode_execute", instructions);
        Assert.Contains("two or more supported read/inspect calls", instructions);
        Assert.Contains("tools.list()", instructions);
        Assert.Contains("tools.parallel()", instructions);
        Assert.Contains("up to four independent calls", instructions);
        Assert.Contains("model-level reasoning", instructions);
        Assert.Contains("one simple operation", instructions);
    }

    [Fact]
    public void Traditional_mode_prefers_direct_calls_but_preserves_bounded_code_mode()
    {
        var instructions = CodeModeServerInstructions.Build(CodeModeToolSelectionMode.TraditionalMcp);
        Assert.Contains("Prefer direct traditional MCP calls", instructions);
        Assert.Contains("only when the user explicitly requests it", instructions);
        Assert.Contains("bounded supported composition", instructions);
        Assert.Contains("model-level reasoning between steps", instructions);
        Assert.Contains("codemode_execute", instructions);
    }

    [Theory]
    [InlineData(CodeModeToolSelectionMode.Automatic)]
    [InlineData(CodeModeToolSelectionMode.PreferCodeMode)]
    [InlineData(CodeModeToolSelectionMode.TraditionalMcp)]
    public void Every_preference_preserves_capability_and_security_boundaries(CodeModeToolSelectionMode mode)
    {
        var instructions = CodeModeServerInstructions.Build(mode);
        Assert.Contains("read/inspect tools", instructions);
        Assert.Contains("cannot run shell commands", instructions);
        Assert.Contains("write files or project settings", instructions);
        Assert.Contains("manage secrets", instructions);
        Assert.Contains("click/fill browser controls", instructions);
        Assert.Contains("desktop input", instructions);
        Assert.Contains("Use traditional MCP tools for every unsupported capability", instructions);
        Assert.Contains("Permissions and approvals still apply", instructions);
    }
}
public sealed class AgentRequestGuardsTests
{
    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("192.0.2.10", false)]
    [InlineData("2001:db8::10", false)]
    public void Agent_loopback_guard_rejects_non_loopback_remote_addresses(string address, bool expected)
    {
        Assert.Equal(expected, AgentRequestGuards.IsLoopback(System.Net.IPAddress.Parse(address)));
    }

    [Fact]
    public void Agent_loopback_guard_rejects_a_missing_remote_address()
    {
        Assert.False(AgentRequestGuards.IsLoopback(null));
    }
}
