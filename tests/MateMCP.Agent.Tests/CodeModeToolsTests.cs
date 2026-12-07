using System.ComponentModel;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Channels;
using MateMCP.Agent.Tools;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace MateMCP.Agent.Tests;

public sealed class CodeModeToolsTests
{

    [Fact]
    public void Tool_description_teaches_selection_and_repeats_unsupported_boundaries()
    {
        var method = typeof(CodeModeTools).GetMethod(nameof(CodeModeTools.Execute))!;
        var description = method.GetCustomAttribute<DescriptionAttribute>()?.Description;

        Assert.NotNull(description);
        Assert.Contains("two or more supported read/inspect operations", description);
        Assert.Contains("tools.list()", description);
        Assert.Contains("tools.call()", description);
        Assert.Contains("tools.parallel()", description);
        Assert.Contains("model reasoning before selecting the next action", description);
        Assert.Contains("No shell, file/project writes, secrets, browser click/fill, or desktop input APIs", description);
        Assert.Contains("traditional MCP tools", description);
    }

    [Fact]
    public async Task Execute_passes_the_original_mcp_request_service_provider_to_executor()
    {
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddMcpServer();
        using var rootServices = serviceCollection.BuildServiceProvider();
        await using var requestScope = rootServices.CreateAsyncScope();
        var services = requestScope.ServiceProvider;
        var transportMessages = Channel.CreateUnbounded<JsonRpcMessage>();
        await using var server = McpServer.Create(
            new TestTransport(transportMessages.Reader),
            new McpServerOptions(),
            NullLoggerFactory.Instance,
            services);

        var executor = new CapturingExecutor();
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "local-mcp-client")],
            authenticationType: "MateMCP.LocalBearer"));
        var httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };
        var tool = new CodeModeTools(executor, httpContextAccessor);
        var request = new RequestContext<CallToolRequestParams>(
            server,
            new JsonRpcRequest { Method = "tools/call" },
            new CallToolRequestParams { Name = "codemode_execute" })
        {
            Services = services
        };

        await tool.Execute("return 1;", request, CancellationToken.None);

        Assert.Same(services, executor.RequestServices);
        Assert.Same(principal, executor.User);
    }

    private sealed class CapturingExecutor : ICodeModeExecutor
    {
        public IServiceProvider? RequestServices { get; private set; }
        public ClaimsPrincipal? User { get; private set; }

        public Task<IEnumerable<ContentBlock>> ExecuteAsync(
            string source,
            ClaimsPrincipal user,
            McpServer server,
            IServiceProvider requestServices,
            CancellationToken cancellationToken)
        {
            RequestServices = requestServices;
            User = user;
            return Task.FromResult<IEnumerable<ContentBlock>>([]);
        }
    }

    private sealed class TestTransport(ChannelReader<JsonRpcMessage> messageReader) : ITransport
    {
        public string SessionId => "codemode-test";
        public ChannelReader<JsonRpcMessage> MessageReader => messageReader;
        public Task SendMessageAsync(JsonRpcMessage message, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
