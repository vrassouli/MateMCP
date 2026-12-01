using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MateMCP.Agent.Tools;

[McpServerToolType]
public sealed class CodeModeTools(CodeModeExecutor executor)
{
    [McpServerTool(
        Name = "codemode_execute",
        Title = "Execute a bounded JavaScript workflow",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = true)]
    [Description("Executes a bounded JavaScript program that composes an allow-listed set of existing MateMCP read/inspect tools. Use tools.list() to discover names, descriptions, and JSON input schemas; tools.call(name, arguments) to invoke one tool sequentially or conditionally; tools.parallel([{ name, arguments }]) to invoke up to four tools concurrently; and tools.include(callId) to include selected intermediate text or image content in the final response. JavaScript receives no filesystem, network, process, environment, shell, write, secret, or desktop-input APIs. Existing tool authorization, project permissions, approvals, and per-tool audit behavior remain in force. Execution and output limits apply. Jint is an in-process interpreter, not an operating-system security boundary.")]
    public Task<IEnumerable<ContentBlock>> Execute(
        [Description("JavaScript source. Use return to provide the final JSON-compatible result. Example: const projects = tools.call('project_list', {}); return projects.text;")] string code,
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default)
    {
        var user = request.User ?? throw new InvalidOperationException("Code Mode requires an authenticated MCP caller.");
        return executor.ExecuteAsync(code, user, request.Server, cancellationToken);
    }
}
