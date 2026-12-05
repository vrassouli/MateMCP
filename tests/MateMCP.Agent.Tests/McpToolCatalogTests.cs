using MateMCP.Agent.Tools;

namespace MateMCP.Agent.Tests;

public sealed class McpToolCatalogTests
{
    [Fact]
    public void Catalog_exposes_only_generic_shell_session_tools()
    {
        var expectedShellTools = new[]
        {
            "shell_exec",
            "shell_session_start",
            "shell_session_read",
            "shell_session_write",
            "shell_session_send_secret",
            "shell_session_close",
            "secret_list"
        };

        foreach (var tool in expectedShellTools)
            Assert.Contains(tool, McpToolCatalog.Names);

        Assert.DoesNotContain(McpToolCatalog.Names, name => name.StartsWith("ssh_", StringComparison.Ordinal));
        Assert.Equal(McpToolCatalog.Names.Count, McpToolCatalog.Names.Distinct(StringComparer.Ordinal).Count());
        Assert.Matches("^[0-9a-f]{16}$", McpToolCatalog.Revision);
    }

    [Fact]
    public void Code_mode_entry_point_is_registered()
    {
        Assert.Contains("codemode_execute", McpToolCatalog.Names);
    }

    [Fact]
    public void Code_mode_allowlist_contains_only_registered_inspection_tools()
    {
        var allowed = CodeModeExecutor.AllowedToolNames;

        Assert.NotEmpty(allowed);
        Assert.Equal(allowed.Count, allowed.Distinct(StringComparer.Ordinal).Count());

        foreach (var tool in allowed)
            Assert.Contains(tool, McpToolCatalog.Names);

        var prohibited = new[]
        {
            "shell_exec",
            "shell_session_start",
            "shell_session_write",
            "filesystem_write",
            "project_register",
            "project_update",
            "project_unregister",
            "memory_create",
            "memory_update",
            "memory_delete",
            "secret_list",
            "browser_click",
            "browser_fill",
            "browser_fill_secret",
            "mouse_click",
            "keyboard_type"
        };

        foreach (var tool in prohibited)
            Assert.DoesNotContain(tool, allowed);
    }
}
