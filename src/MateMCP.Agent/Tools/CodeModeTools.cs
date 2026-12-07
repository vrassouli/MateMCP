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
    [Description("Use this tool when two or more supported read/inspect operations benefit from one bounded workflow: sequential composition, deterministic branching, up to four independent parallel reads, or filtering/comparison/aggregation. It reduces model/tool round-trips and returns only the result your JavaScript chooses to expose. First use tools.list() to inspect the allow-listed tool names, descriptions, and JSON schemas; use tools.call() for sequential or conditional calls, tools.parallel() for independent calls, check each result's isError before continuing, and return a compact relevant value. Prefer direct MCP calls for a simple single operation or whenever an intermediate result requires model reasoning before selecting the next action. The allow-list covers project discovery, filesystem reads, browser navigation/observation, screenshots, and visual QA only. No shell, file/project writes, secrets, browser click/fill, or desktop input APIs are available. For unsupported or mixed operations, use the appropriate traditional MCP tools; do not place writes or other unsupported actions in Code Mode. Existing tool authorization, project permissions, approvals, and per-tool audit behavior remain in force. Execution and output limits apply. By default, Jint runs inside the Agent process. Setting Mate:CodeMode:IsolatedWorkerEnabled=true opts into an OS-isolated Windows AppContainer or macOS App Sandbox worker; unsupported modes fail closed without falling back to in-process execution.")]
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
