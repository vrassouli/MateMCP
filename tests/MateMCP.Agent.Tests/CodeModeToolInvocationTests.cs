using System.Security.Claims;
using System.Text.Json;
using System.Threading.Channels;
using MateMCP.Agent.Audit;
using MateMCP.Agent.Configuration;
using MateMCP.Agent.Desktop;
using MateMCP.Agent.Memory;
using MateMCP.Agent.Projects;
using MateMCP.Agent.Security;
using MateMCP.Agent.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MateMCP.Agent.Tests;

public sealed class CodeModeToolInvocationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "matemcp-codemode-invocation-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Filesystem_read_permission_is_enforced_and_original_tool_audit_is_written()
    {
        var deniedRoot = Path.Combine(_root, "denied");
        var allowedRoot = Path.Combine(_root, "allowed");
        Directory.CreateDirectory(deniedRoot);
        Directory.CreateDirectory(allowedRoot);
        await File.WriteAllTextAsync(Path.Combine(deniedRoot, "secret.txt"), "denied-content");
        await File.WriteAllTextAsync(Path.Combine(allowedRoot, "visible.txt"), "allowed-content");

        var options = new MateOptions
        {
            Projects =
            [
                new ProjectOptions { Name = "Denied", Root = deniedRoot, Read = false, Write = false, Shell = false },
                new ProjectOptions { Name = "Allowed", Root = allowedRoot, Read = true, Write = false, Shell = false }
            ]
        };
        var monitor = new StaticOptionsMonitor<MateOptions>(options);
        var auditPath = Path.Combine(_root, "audit.jsonl");
        var audit = new AuditLog(auditPath);
        var registry = new ProjectRegistry(monitor);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton<IOptionsMonitor<MateOptions>>(monitor);
        services.AddSingleton<IOptions<MateOptions>>(Options.Create(options));
        services.AddSingleton(registry);
        services.AddSingleton(audit);
        services.AddSingleton(new SkillMemoryStore(registry, Path.Combine(_root, "skills-memory.json")));
        services.AddSingleton(new ProjectConfigurationService(new ConfigurationBuilder().AddInMemoryCollection().Build()));
        services.AddSingleton<AgentCredentialStore>();
        services.AddSingleton(new ApprovalPolicyStore(Path.Combine(_root, "approval-policies.json")));
        services.AddSingleton(new AgentAccessModeStore(Path.Combine(_root, "agent-access-mode.json")));
        services.AddSingleton<CompanionNotificationPresence>();
        services.AddSingleton<LocalNotificationService>();
        services.AddSingleton<ICredentialStore>(new UserSecretStore(Path.Combine(_root, "secrets", "index.json")));
        services.AddSingleton(new CredentialInjectionRateLimiter(Options.Create(options)));
        services.AddSingleton<ApprovalService>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Mate:CodeMode:IsolatedWorkerEnabled"] = OperatingSystem.IsWindows() ? "true" : "false" }).Build());
        services.AddSingleton<ICodeModeExecutor, CodeModeExecutor>();

        using var rootServices = services.BuildServiceProvider();
        await using var requestScope = rootServices.CreateAsyncScope();
        var requestServices = requestScope.ServiceProvider;
        var transport = new TestTransport();
        await using var server = McpServer.Create(transport, new McpServerOptions(), NullLoggerFactory.Instance, requestServices);
        var executor = requestServices.GetRequiredService<ICodeModeExecutor>();
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "local-mcp-client")],
            authenticationType: "MateMCP.LocalBearer"));

        var execution = await executor.ExecuteAsync(
            "const denied = tools.call('filesystem_stat', { project: 'Denied', path: 'secret.txt' }); " +
            "const allowed = tools.call('filesystem_stat', { project: 'Allowed', path: 'visible.txt' }); " +
            "tools.include(allowed.id); " +
            "return { denied: { isError: denied.isError, text: denied.text }, allowed: { isError: allowed.isError, text: allowed.text } };",
            user, server, requestServices, CancellationToken.None);
        var executionText = Assert.IsType<TextContentBlock>(execution.First()).Text;
        using (var document = JsonDocument.Parse(executionText))
        {
            var result = document.RootElement.GetProperty("result");
            var denied = result.GetProperty("denied");
            Assert.True(denied.GetProperty("isError").GetBoolean());
            Assert.Contains("does not allow reads", denied.GetProperty("text").GetString(), StringComparison.OrdinalIgnoreCase);

            var allowed = result.GetProperty("allowed");
            Assert.False(allowed.GetProperty("isError").GetBoolean());
            Assert.Contains("visible.txt", allowed.GetProperty("text").GetString(), StringComparison.Ordinal);

            Assert.Equal(1, document.RootElement.GetProperty("metrics").GetProperty("toolFailures").GetInt32());
            Assert.Equal(2, document.RootElement.GetProperty("metrics").GetProperty("internalToolInvocations").GetInt32());
            var metrics = document.RootElement.GetProperty("metrics");
            Assert.True(metrics.GetProperty("selectedContentBytes").GetInt64() > 0);
            Assert.Equal(metrics.GetProperty("scriptResultBytes").GetInt64() + metrics.GetProperty("selectedContentBytes").GetInt64(), metrics.GetProperty("resultBytes").GetInt64());
        }

        var auditEntries = await audit.ReadAsync(100);
        Assert.Contains(auditEntries, entry => entry.Capability == "codemode.execute" && entry.Result.StartsWith("ok:", StringComparison.Ordinal));
        Assert.Contains(auditEntries, entry => entry.Capability == "codemode.tool" && entry.Target == "filesystem_stat" && entry.Result.StartsWith("error:", StringComparison.Ordinal));
        Assert.Contains(auditEntries, entry => entry.Capability == "codemode.tool" && entry.Target == "filesystem_stat" && entry.Result.StartsWith("ok:", StringComparison.Ordinal));
        Assert.Contains(auditEntries, entry => entry.Capability == "filesystem.stat" && entry.Project == "Allowed");
        Assert.DoesNotContain(auditEntries, entry => entry.Capability == "filesystem.stat" && entry.Project == "Denied");
    }

    [Fact]
    public async Task Intermediate_output_limit_aborts_execution_instead_of_becoming_a_tool_error()
    {
        var projectRoot = Path.Combine(_root, "large-project");
        Directory.CreateDirectory(projectRoot);
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "large.txt"), new string('x', 1_000_000));

        var options = new MateOptions
        {
            Projects =
            [
                new ProjectOptions { Name = "Large", Root = projectRoot, Read = true, Write = false, Shell = false }
            ]
        };
        var monitor = new StaticOptionsMonitor<MateOptions>(options);
        var audit = new AuditLog(Path.Combine(_root, "limit-audit.jsonl"));
        var registry = new ProjectRegistry(monitor);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton<IOptionsMonitor<MateOptions>>(monitor);
        services.AddSingleton<IOptions<MateOptions>>(Options.Create(options));
        services.AddSingleton(registry);
        services.AddSingleton(audit);
        services.AddSingleton(new SkillMemoryStore(registry, Path.Combine(_root, "limit-memory.json")));
        services.AddSingleton(new ProjectConfigurationService(new ConfigurationBuilder().AddInMemoryCollection().Build()));
        services.AddSingleton<AgentCredentialStore>();
        services.AddSingleton(new ApprovalPolicyStore(Path.Combine(_root, "limit-approval-policies.json")));
        services.AddSingleton(new AgentAccessModeStore(Path.Combine(_root, "limit-access-mode.json")));
        services.AddSingleton<CompanionNotificationPresence>();
        services.AddSingleton<LocalNotificationService>();
        services.AddSingleton<ICredentialStore>(new UserSecretStore(Path.Combine(_root, "limit-secrets", "index.json")));
        services.AddSingleton(new CredentialInjectionRateLimiter(Options.Create(options)));
        services.AddSingleton<ApprovalService>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection().Build());
        services.AddSingleton<ICodeModeExecutor, CodeModeExecutor>();

        using var rootServices = services.BuildServiceProvider();
        await using var requestScope = rootServices.CreateAsyncScope();
        var requestServices = requestScope.ServiceProvider;
        var transport = new TestTransport();
        await using var server = McpServer.Create(transport, new McpServerOptions(), NullLoggerFactory.Instance, requestServices);
        var executor = requestServices.GetRequiredService<ICodeModeExecutor>();
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "local-mcp-client")],
            authenticationType: "MateMCP.LocalBearer"));

        var source = """
            for (let i = 0; i < 8; i++) {
                const result = tools.call("filesystem_read", {
                    project: "Large",
                    path: "large.txt",
                    maxChars: 1000000
                });
                if (result.isError) return { continuedAfterLimit: true };
            }
            return { continuedAfterLimit: false };
            """;

        var exception = await Assert.ThrowsAnyAsync<Exception>(() =>
            executor.ExecuteAsync(source, user, server, requestServices, CancellationToken.None));

        Assert.Contains("intermediate-output limit", exception.ToString(), StringComparison.OrdinalIgnoreCase);

        var entries = await audit.ReadAsync(100);
        Assert.Contains(entries, entry =>
            entry.Capability == "codemode.tool" &&
            entry.Target == "filesystem_read" &&
            entry.Result.StartsWith("limit:", StringComparison.Ordinal));
        Assert.Contains(entries, entry =>
            entry.Capability == "codemode.execute" &&
            entry.Result.StartsWith("failed:", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, entry =>
            entry.Capability == "codemode.execute" &&
            entry.Result.StartsWith("ok:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Internal_tool_call_limit_counts_only_admitted_invocations()
    {
        var projectRoot = Path.Combine(_root, "small-project");
        Directory.CreateDirectory(projectRoot);
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "small.txt"), "small");

        var options = new MateOptions
        {
            Projects =
            [
                new ProjectOptions { Name = "Small", Root = projectRoot, Read = true, Write = false, Shell = false }
            ]
        };
        var monitor = new StaticOptionsMonitor<MateOptions>(options);
        var audit = new AuditLog(Path.Combine(_root, "call-limit-audit.jsonl"));
        var registry = new ProjectRegistry(monitor);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton<IOptionsMonitor<MateOptions>>(monitor);
        services.AddSingleton<IOptions<MateOptions>>(Options.Create(options));
        services.AddSingleton(registry);
        services.AddSingleton(audit);
        services.AddSingleton(new SkillMemoryStore(registry, Path.Combine(_root, "call-limit-memory.json")));
        services.AddSingleton(new ProjectConfigurationService(new ConfigurationBuilder().AddInMemoryCollection().Build()));
        services.AddSingleton<AgentCredentialStore>();
        services.AddSingleton(new ApprovalPolicyStore(Path.Combine(_root, "call-limit-approval-policies.json")));
        services.AddSingleton(new AgentAccessModeStore(Path.Combine(_root, "call-limit-access-mode.json")));
        services.AddSingleton<CompanionNotificationPresence>();
        services.AddSingleton<LocalNotificationService>();
        services.AddSingleton<ICredentialStore>(new UserSecretStore(Path.Combine(_root, "call-limit-secrets", "index.json")));
        services.AddSingleton(new CredentialInjectionRateLimiter(Options.Create(options)));
        services.AddSingleton<ApprovalService>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection().Build());
        services.AddSingleton<ICodeModeExecutor, CodeModeExecutor>();

        using var rootServices = services.BuildServiceProvider();
        await using var requestScope = rootServices.CreateAsyncScope();
        var requestServices = requestScope.ServiceProvider;
        var transport = new TestTransport();
        await using var server = McpServer.Create(transport, new McpServerOptions(), NullLoggerFactory.Instance, requestServices);
        var executor = requestServices.GetRequiredService<ICodeModeExecutor>();
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "local-mcp-client")],
            authenticationType: "MateMCP.LocalBearer"));

        var source = """
            for (let i = 0; i < 40; i++) {
                const result = tools.call("filesystem_stat", {
                    project: "Small",
                    path: "small.txt"
                });
                if (result.isError) return { continuedAfterLimit: true };
            }
            return { continuedAfterLimit: false };
            """;

        var exception = await Assert.ThrowsAnyAsync<Exception>(() =>
            executor.ExecuteAsync(source, user, server, requestServices, CancellationToken.None));

        Assert.Contains("limit of 32 internal tool calls", exception.ToString(), StringComparison.OrdinalIgnoreCase);

        var entries = await audit.ReadAsync(100);
        var toolEntries = entries
            .Where(entry => entry.Capability == "codemode.tool" && entry.Target == "filesystem_stat")
            .ToArray();

        Assert.Equal(33, toolEntries.Length);
        Assert.Equal(32, toolEntries.Count(entry => entry.Result.StartsWith("ok:", StringComparison.Ordinal)));
        Assert.Single(toolEntries, entry => entry.Result.StartsWith("limit:", StringComparison.Ordinal));

        var executionEntry = Assert.Single(entries, entry => entry.Capability == "codemode.execute");
        Assert.Contains("failed:", executionEntry.Result);
        Assert.Contains("calls=32", executionEntry.Result);
    }
    [Fact]
    public async Task Browser_tool_approval_is_requested_and_denial_is_preserved_through_Code_Mode()
    {
        Directory.CreateDirectory(_root);
        var options = new MateOptions { ApprovalTimeoutSeconds = 30 };
        var monitor = new StaticOptionsMonitor<MateOptions>(options);
        var audit = new AuditLog(Path.Combine(_root, "approval-audit.jsonl"));
        var presence = new CompanionNotificationPresence();
        presence.MarkReady();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddSingleton<IOptionsMonitor<MateOptions>>(monitor);
        services.AddSingleton<IOptions<MateOptions>>(Options.Create(options));
        services.AddSingleton(new ProjectRegistry(monitor));
        services.AddSingleton(audit);
        services.AddSingleton(new SkillMemoryStore(new ProjectRegistry(monitor), Path.Combine(_root, "approval-memory.json")));
        services.AddSingleton(new ProjectConfigurationService(new ConfigurationBuilder().AddInMemoryCollection().Build()));
        services.AddSingleton<AgentCredentialStore>();
        services.AddSingleton(new ApprovalPolicyStore(Path.Combine(_root, "approval-policies.json")));
        services.AddSingleton(new AgentAccessModeStore(Path.Combine(_root, "agent-access-mode.json")));
        services.AddSingleton(presence);
        services.AddSingleton(new LocalNotificationService(NullLogger<LocalNotificationService>.Instance, presence));
        services.AddSingleton<ICredentialStore>(new UserSecretStore(Path.Combine(_root, "approval-secrets", "index.json")));
        services.AddSingleton(new CredentialInjectionRateLimiter(Options.Create(options)));
        services.AddSingleton<ApprovalService>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Mate:CodeMode:IsolatedWorkerEnabled"] = OperatingSystem.IsWindows() ? "true" : "false" }).Build());
        services.AddSingleton<ICodeModeExecutor, CodeModeExecutor>();

        using var rootServices = services.BuildServiceProvider();
        await using var requestScope = rootServices.CreateAsyncScope();
        var requestServices = requestScope.ServiceProvider;
        var transport = new TestTransport();
        await using var server = McpServer.Create(transport, new McpServerOptions(), NullLoggerFactory.Instance, requestServices);
        var executor = requestServices.GetRequiredService<ICodeModeExecutor>();
        var approvalService = requestServices.GetRequiredService<ApprovalService>();
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "local-mcp-client")],
            authenticationType: "MateMCP.LocalBearer"));

        var executionTask = executor.ExecuteAsync(
            "const result = tools.call('browser_open', { url: 'https://example.com' }); return { isError: result.isError, text: result.text };",
            user, server, requestServices, CancellationToken.None);

        PendingApproval? pending = null;
        for (var attempt = 0; attempt < 100 && pending is null; attempt++)
        {
            pending = approvalService.GetPending().FirstOrDefault();
            if (pending is null) await Task.Delay(20);
        }

        Assert.NotNull(pending);
        Assert.Equal("browser.navigate", pending.Capability);
        Assert.True(approvalService.Decide(pending.Id, ApprovalDecision.Deny));

        var resultBlocks = await executionTask.WaitAsync(TimeSpan.FromSeconds(5));
        var resultText = Assert.IsType<TextContentBlock>(Assert.Single(resultBlocks)).Text;
        using (var document = JsonDocument.Parse(resultText))
        {
            var result = document.RootElement.GetProperty("result");
            Assert.True(result.GetProperty("isError").GetBoolean());
            Assert.Contains("denied by the local user", result.GetProperty("text").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(1, document.RootElement.GetProperty("metrics").GetProperty("toolFailures").GetInt32());
        }

        var entries = await audit.ReadAsync(100);
        Assert.Contains(entries, entry => entry.Capability == "approval" && entry.Result.Contains("decision:deny", StringComparison.Ordinal));
        Assert.Contains(entries, entry => entry.Capability == "browser.navigate" && entry.Result == "denied:approval");
        Assert.Contains(entries, entry => entry.Capability == "codemode.tool" && entry.Target == "browser_open" && entry.Result.StartsWith("error:", StringComparison.Ordinal));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { }
    }

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class TestTransport : ITransport
    {
        private readonly Channel<JsonRpcMessage> _messages = Channel.CreateUnbounded<JsonRpcMessage>();
        public string SessionId => "codemode-invocation-test";
        public ChannelReader<JsonRpcMessage> MessageReader => _messages.Reader;
        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() { _messages.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }
}
