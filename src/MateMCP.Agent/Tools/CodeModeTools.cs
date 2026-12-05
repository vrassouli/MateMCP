using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MateMCP.Agent.Tools;

[McpServerToolType]
public sealed class CodeModeTools(ICodeModeExecutor executor, IHttpContextAccessor httpContextAccessor)
{
    [McpServerTool(
        Name = "codemode_execute",
        Title = "Execute a bounded JavaScript workflow",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = true)]
    [Description("Executes a bounded JavaScript program that composes an allow-listed set of existing MateMCP read/inspect tools. Use tools.list() to discover names, descriptions, and JSON input schemas; tools.call(name, arguments) to invoke one tool sequentially or conditionally; tools.parallel([{ name, arguments }]) to invoke up to four tools concurrently; and tools.include(callId) to include selected intermediate text or image content in the final response. JavaScript receives no filesystem, network, process, environment, shell, write, secret, or desktop-input APIs. Existing tool authorization, project permissions, approvals, and per-tool audit behavior remain in force. Execution and output limits apply. By default, Jint runs inside the Agent process. Setting Mate:CodeMode:IsolatedWorkerEnabled=true opts into an OS-isolated Windows AppContainer or macOS App Sandbox worker; unsupported modes fail closed without falling back to in-process execution.")]
    public Task<IEnumerable<ContentBlock>> Execute(
        [Description("JavaScript source. Use return to provide the final JSON-compatible result. Example: const projects = tools.call('project_list', {}); return projects.text;")] string code,
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken = default)
    {
        // Some Streamable HTTP SDK versions do not copy HttpContext.User into the
        // RequestContext.User property for stateless requests. Prefer the SDK principal
        // when present, then fall back to the principal created by BearerTokenMiddleware.
        var user = request.User?.Identity?.IsAuthenticated == true
            ? request.User
            : httpContextAccessor.HttpContext?.User;

        if (user?.Identity?.IsAuthenticated != true)
            throw new InvalidOperationException("Code Mode requires an authenticated local MCP caller.");

        var requestServices = request.Services
            ?? throw new InvalidOperationException("Code Mode requires the active MCP request service provider.");
        return executor.ExecuteAsync(code, user, request.Server, requestServices, cancellationToken);
    }
}
