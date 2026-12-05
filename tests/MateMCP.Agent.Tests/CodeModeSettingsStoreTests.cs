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
    public void Automatic_guides_multi_step_selection_and_retains_traditional_tools()
    {
        var instructions = CodeModeServerInstructions.Build(CodeModeToolSelectionMode.Automatic);
        Assert.Contains("Choose automatically", instructions);
        Assert.Contains("codemode_execute", instructions);
        Assert.Contains("traditional MCP tools", instructions);
        Assert.Contains("does not provide shell execution", instructions);
    }

    [Fact]
    public void PreferCodeMode_only_prefers_supported_read_inspect_workflows()
    {
        var instructions = CodeModeServerInstructions.Build(CodeModeToolSelectionMode.PreferCodeMode);
        Assert.Contains("Prefer codemode_execute", instructions);
        Assert.Contains("read/inspect allow-list", instructions);
        Assert.Contains("individual MCP tools for a single straightforward operation", instructions);
    }

    [Fact]
    public void Traditional_mode_prefers_individual_tools_without_disabling_code_mode()
    {
        var instructions = CodeModeServerInstructions.Build(CodeModeToolSelectionMode.TraditionalMcp);
        Assert.Contains("Prefer individual traditional MCP tool calls", instructions);
        Assert.Contains("codemode_execute", instructions);
    }
}
