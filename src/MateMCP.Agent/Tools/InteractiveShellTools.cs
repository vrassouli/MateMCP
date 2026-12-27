using System.ComponentModel;
using MateMCP.Agent.Audit;
using MateMCP.Agent.Configuration;
using MateMCP.Agent.Context;
using MateMCP.Agent.Desktop;
using MateMCP.Agent.Memory;
using MateMCP.Agent.Projects;
using MateMCP.Agent.Security;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace MateMCP.Agent.Tools;

[McpServerToolType]
public sealed class InteractiveShellTools(
    ProjectRegistry projects,
    AuditLog audit,
    IApprovalService approvals,
    IOptions<MateOptions> options,
    InteractiveShellSessionManager sessions,
    ICredentialStore secrets,
    CredentialInjectionRateLimiter injectionRateLimiter,
    AgentActivityGate? activity = null,
    SkillMemoryStore? memory = null,
    AgentRequestContextAccessor? requestContextAccessor = null)
{
    private const string SendSecretTool = UserSecretInfo.ShellSessionSendSecretTool;
    private readonly AgentActivityGate _activity = activity ?? new AgentActivityGate();
    private readonly AgentRequestContextAccessor _requestContext = requestContextAccessor ?? new(new HttpContextAccessor());

    [McpServerTool(
        Name = "shell_session_start",
        Title = "Start interactive shell session",
        ReadOnly = false,
        Destructive = true,
        Idempotent = false,
        OpenWorld = true)]
    [Description("Starts any shell/command-line command in a real PTY/ConPTY and returns a session id plus initial terminal output. For project-scoped work, MateMCP may first return status=context_required with repository instructions, relevant repository Skills and global Skills & Memory, and a contextLease; read that context and retry the same call with the supplied contextLease before the process is started. Use this instead of shell_exec whenever the command may prompt, wait for terminal input, open an interactive program, or require a credential. Continue with shell_session_read, shell_session_write, shell_session_send_secret, and shell_session_close.")]
    public async Task<ShellSessionStartResult> Start(
        [Description("Shell/command-line command to run. This is intentionally generic and may be any command supported by the local shell.")] string command,
        [Description("Optional configured MateMCP project whose directory, shell policy, and project context should be used. Omit to run from the Agent user's home directory.")] string? project = null,
        [Description("Context lease previously returned by MateMCP for this project. When status=context_required is returned, read the supplied context and retry with that lease.")] string? contextLease = null,
        CancellationToken cancellationToken = default)
    {
        using var activityLease = EnterActivity();
        var (workingDirectory, scope) = ResolveWorkingDirectory(project);
        if (!string.IsNullOrWhiteSpace(project))
        {
            var bootstrap = await ProjectContextBootstrap.RequireAsync(
                projects, memory, audit, options, "shell_session_start", project, command, null, contextLease, cancellationToken);
            if (bootstrap.Required)
            {
                return ShellSessionStartResult.ContextRequired(
                    workingDirectory,
                    bootstrap.Lease!,
                    bootstrap.ContextHash,
                    bootstrap.Sources,
                    bootstrap.Context!);
            }
        }

        if (options.Value.RequireShellApproval)
        {
            var decision = await approvals.RequestAsync(
                new ActionAssessmentContext(
                    "shell.exec",
                    scope,
                    Trim(command),
                    ActionType: "shell",
                    Arguments: new Dictionary<string, string?>
                    {
                        ["workingDirectory"] = workingDirectory,
                        ["project"] = project
                    }),
                cancellationToken);
            if (decision == ApprovalDecision.Deny)
            {
                await audit.WriteAsync("shell.session.start", $"{scope}:{Trim(command)}", "denied:approval", cancellationToken, project: project);
                throw new McpException("Interactive shell execution denied by local user.");
            }
            if (decision == ApprovalDecision.Timeout)
            {
                await audit.WriteAsync("shell.session.start", $"{scope}:{Trim(command)}", "denied:approval-timeout", cancellationToken, project: project);
                throw new McpException("Interactive shell execution approval timed out.");
            }
        }

        try
        {
            var result = await sessions.StartAsync(command, workingDirectory, cancellationToken, _requestContext.Current);
            await audit.WriteAsync("shell.session.start", $"{scope}:{Trim(command)}", $"started:{result.SessionId}", cancellationToken, project: project);
            var memoryContext = string.IsNullOrWhiteSpace(project) && memory is not null
                ? await ProactiveMemoryContext.BuildAsync(memory, audit, "shell_session_start", null, command, options.Value.ProactiveMemory, cancellationToken)
                : null;
            return ShellSessionStartResult.FromSnapshot(result, memoryContext);
        }
        catch (Exception ex) when (ex is not McpException)
        {
            await audit.WriteAsync("shell.session.start", $"{scope}:{Trim(command)}", $"failed:{ex.GetType().Name}", CancellationToken.None, project: project);
            throw new McpException($"Could not start interactive shell session: {ex.Message}");
        }
    }

    [McpServerTool(
        Name = "shell_session_read",
        Title = "Read interactive shell output",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Reads terminal output produced by an interactive shell session since the supplied offset. Call this after starting a session and after each write or secret injection to observe prompts, progress, completion, or further input requests. Pass nextOffset from the previous response to receive only new output.")]
    public object Read(
        [Description("Session id returned by shell_session_start.")] string sessionId,
        [Description("Absolute output offset. Use nextOffset from the previous response; use 0 for the first read.")] int offset = 0)
    {
        try { return sessions.Read(sessionId, offset, _requestContext.Current); }
        catch (UnauthorizedAccessException ex) { throw new McpException(ex.Message); }
        catch (KeyNotFoundException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(
        Name = "shell_session_write",
        Title = "Write interactive shell input",
        ReadOnly = false,
        Destructive = true,
        Idempotent = false,
        OpenWorld = true)]
    [Description("Writes ordinary non-secret text to an existing interactive shell session. Use it for confirmations, menu choices, commands, REPL input, and other visible terminal input. Never place a password/token/secret value in this tool; use shell_session_send_secret with a credential name instead. Project-scoped sessions have already passed project context preflight at shell_session_start.")]
    public async Task<object> Write(
        [Description("Session id returned by shell_session_start.")] string sessionId,
        [Description("Ordinary non-secret terminal input.")] string text,
        [Description("Whether to press Enter after the text.")] bool submit = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var auditProject = ResolveSessionProject(sessionId);
            await sessions.WriteAsync(sessionId, text, submit, cancellationToken, _requestContext.Current);
            await audit.WriteAsync("shell.session.write", sessionId, $"chars:{text.Length};submit:{submit}", cancellationToken, auditProject);
            return new { sessionId, written = true };
        }
        catch (UnauthorizedAccessException ex) { throw new McpException(ex.Message); }
        catch (KeyNotFoundException ex) { throw new McpException(ex.Message); }
        catch (ArgumentException ex) { throw new McpException(ex.Message); }
    }

    [McpServerTool(
        Name = "shell_session_send_secret",
        Title = "Use stored secret in shell session",
        ReadOnly = false,
        Destructive = false,
        Idempotent = false,
        OpenWorld = true)]
    [Description("Injects a locally stored named credential into an existing interactive shell session without revealing the credential value to the AI. Use this only after shell_session_read shows that the exact running process is requesting that credential. Pass only the credential name/reference, never its secret value.")]
    public Task<object> SendSecret(
        [Description("Session id returned by shell_session_start.")] string sessionId,
        [Description("Name/reference of a locally stored credential. The credential value remains inside MateMCP Agent.")] string credential,
        [Description("Whether to press Enter after injecting the credential.")] bool submit = true,
        CancellationToken cancellationToken = default)
        => ShellSecretInjector.InjectAsync(sessionId, credential, submit, SendSecretTool, sessions, secrets,
            injectionRateLimiter, approvals, audit, cancellationToken, ResolveSessionProject(sessionId), _requestContext.Current);

    [McpServerTool(
        Name = "shell_session_close",
        Title = "Close interactive shell session",
        ReadOnly = false,
        Destructive = true,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Terminates and removes an interactive shell session. Use this when the command is complete or the session is no longer needed.")]
    public async Task<object> Close(
        [Description("Session id returned by shell_session_start.")] string sessionId,
        CancellationToken cancellationToken = default)
    {
        var auditProject = ResolveSessionProject(sessionId);
        bool closed;
        try { closed = sessions.Close(sessionId, _requestContext.Current); }
        catch (UnauthorizedAccessException ex) { throw new McpException(ex.Message); }
        await audit.WriteAsync("shell.session.close", sessionId, closed ? "closed" : "not-found", cancellationToken, auditProject);
        return new { sessionId, closed };
    }

    [McpServerTool(
        Name = "secret_list",
        Title = "List stored credential references",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = false)]
    [Description("Lists locally configured credential names, types, descriptions, and allowed tool metadata. Secret values are never returned.")]
    public async Task<object> ListSecrets(CancellationToken cancellationToken = default)
    {
        var list = await secrets.ListAsync(cancellationToken);
        return list.Select(x => new { x.Name, type = x.Kind.ToString(), x.Description, allowedTools = x.EffectiveAllowedTools }).ToArray();
    }

    private IDisposable EnterActivity()
    {
        if (!_activity.TryEnter(out var lease) || lease is null)
            throw new McpException("MateMCP Agent is preparing a verified Desktop update. Retry the shell command after the Agent restarts.");
        return lease;
    }

    private string? ResolveSessionProject(string sessionId)
    {
        try
        {
            var workingDirectory = sessions.GetWorkingDirectory(sessionId, _requestContext.Current);
            return projects.ResolveWorkspace(workingDirectory)?.Name;
        }
        catch
        {
            return null;
        }
    }

    private (string WorkingDirectory, string Scope) ResolveWorkingDirectory(string? project)
    {
        if (!string.IsNullOrWhiteSpace(project))
        {
            var definition = projects.Get(project);
            if (!definition.Shell) throw new McpException($"Shell access is disabled for project '{project}'.");
            return (definition.Root, $"project:{project}");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var directory = !string.IsNullOrWhiteSpace(home) && Directory.Exists(home) ? home : Environment.CurrentDirectory;
        return (directory, "agent");
    }

    private static string Trim(string value) => value.Length <= 500 ? value : value[..500] + "…";
}