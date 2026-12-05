using MateMCP.Agent.Configuration;

namespace MateMCP.Agent.Tools;

public static class CodeModeServerInstructions
{
    public static string Build(CodeModeToolSelectionMode mode)
    {
        const string common = "MateMCP exposes traditional MCP tools and codemode_execute. Code Mode is restricted to read/inspect operations: project discovery, filesystem reads, browser observation, screenshots, and visual QA. It does not provide shell execution, file writes, secret access, browser click/fill, or desktop input. Always use traditional MCP tools for capabilities not exposed by Code Mode.";
        var selection = mode switch
        {
            CodeModeToolSelectionMode.PreferCodeMode => " Prefer codemode_execute for multi-step, dependent, conditional, or parallel workflows that use only its read/inspect allow-list. Use individual MCP tools for a single straightforward operation, or whenever a requested capability is not available in Code Mode.",
            CodeModeToolSelectionMode.TraditionalMcp => " Prefer individual traditional MCP tool calls. Use codemode_execute only when the user explicitly asks for it or when a bounded composition is necessary to complete the task efficiently.",
            _ => " Choose automatically: use codemode_execute for multi-step, dependent, conditional, or parallel read/inspect workflows within its allow-list; use individual traditional MCP tools for simple single operations and for unsupported capabilities."
        };
        return common + selection;
    }
}
