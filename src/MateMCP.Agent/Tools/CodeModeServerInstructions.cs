using MateMCP.Agent.Configuration;

namespace MateMCP.Agent.Tools;

public static class CodeModeServerInstructions
{
    public static string Build(CodeModeToolSelectionMode mode)
    {
        const string common =
            "MateMCP exposes traditional MCP tools and codemode_execute. Code Mode runs one bounded JavaScript program over an allow-list of read/inspect tools: project discovery, filesystem list/stat/read, browser navigation and observation, screenshots, and visual QA. It can reduce model/tool round-trips, branch on structured tool results, run independent reads in parallel, and aggregate a compact result. It cannot run shell commands, write files or project settings, manage secrets, click/fill browser controls, or send desktop input. Use traditional MCP tools for every unsupported capability; for mixed tasks, keep the Code Mode portion read-only and use the appropriate traditional tools for the rest. Permissions and approvals still apply.";

        var selection = mode switch
        {
            CodeModeToolSelectionMode.PreferCodeMode =>
                " Prefer codemode_execute when a task needs two or more supported read/inspect calls, especially sequential composition, deterministic branching, parallel reads, or filtering/comparison/aggregation. Use tools.list() to inspect the available names and schemas first; use tools.call() for sequential or conditional calls, tools.parallel() for up to four independent calls, check isError before continuing, and return only relevant results. Prefer a direct MCP call for one simple operation or when an intermediate result requires model-level reasoning before choosing the next action.",
            CodeModeToolSelectionMode.TraditionalMcp =>
                " Prefer direct traditional MCP calls. Use codemode_execute only when the user explicitly requests it or when a bounded supported composition clearly avoids excessive separate tool calls. Do not use it for simple single operations, unsupported capabilities, or workflows that need model-level reasoning between steps.",
            _ =>
                " Choose automatically: use codemode_execute when two or more supported read/inspect calls benefit from one bounded workflow—especially deterministic result-based branching, up to four independent parallel reads, or result filtering/comparison/aggregation. Use tools.list() to inspect names and schemas, tools.call() for sequential or conditional calls, tools.parallel() for independent calls, check isError, and return a compact relevant result. Use direct MCP for a simple single operation, unsupported capabilities, or when an intermediate result needs model-level reasoning before the next action."
        };

        return common + selection;
    }
}
