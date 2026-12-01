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
            "return { denied: { isError: denied.isError, text: denied.text }, allowed: { isError: allowed.isError, text: allowed.text } };",
            user, server, requestServices, CancellationToken.None);
        var executionText = Assert.IsType<TextContentBlock>(Assert.Single(execution)).Text;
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
        }

        var auditEntries = await audit.ReadAsync(100);
        Assert.Contains(auditEntries, entry => entry.Capability == "codemode.execute" && entry.Result.StartsWith("ok:", StringComparison.Ordinal));
        Assert.Contains(auditEntries, entry => entry.Capability == "codemode.tool" && entry.Target == "filesystem_stat" && entry.Result.StartsWith("error:", StringComparison.Ordinal));
        Assert.Contains(auditEntries, entry => entry.Capability == "codemode.tool" && entry.Target == "filesystem_stat" && entry.Result.StartsWith("ok:", StringComparison.Ordinal));
        Assert.Contains(auditEntries, entry => entry.Capability == "filesystem.stat" && entry.Project == "Allowed");
        Assert.DoesNotContain(auditEntries, entry => entry.Capability == "filesystem.stat" && entry.Project == "Denied");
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
