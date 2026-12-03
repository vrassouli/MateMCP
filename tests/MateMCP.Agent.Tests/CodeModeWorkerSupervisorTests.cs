using System.Text;
using MateMCP.Agent.Tools;

namespace MateMCP.Agent.Tests;

public sealed class CodeModeWorkerSupervisorTests
{
    private const string Catalog = """[{"name":"project_list","inputSchema":{"type":"object"}}]""";

    [Fact]
    public async Task Malformed_worker_message_kills_and_disposes_the_session()
    {
        var session = CreateSession("""{"version":1,"type":"unknown","id":2,"payload":{}}""");
        var toolInvoked = false;

        await Assert.ThrowsAsync<InvalidDataException>(() => ExecuteAsync(session, (_, _, _) =>
        {
            toolInvoked = true;
            return Task.FromResult("{}");
        }));

        Assert.False(toolInvoked);
        Assert.Equal(1, session.KillCount);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task Unexpected_end_of_stream_kills_and_disposes_the_session()
    {
        var session = CreateSession();

        await Assert.ThrowsAsync<EndOfStreamException>(() => ExecuteAsync(session));

        Assert.Equal(1, session.KillCount);
        Assert.Equal(1, session.DisposeCount);
    }

    [Fact]
    public async Task Worker_cannot_reuse_the_execution_id_for_a_tool_request()
    {
        var request = CodeModeWorkerProtocol.SerializeMessage("invoke", CodeModeWorkerSupervisor.ExecutionId,
            new { name = "project_list", argumentsJson = "{}" });
        var session = CreateSession(Encoding.UTF8.GetString(request));
        var toolInvoked = false;

        await Assert.ThrowsAsync<InvalidDataException>(() => ExecuteAsync(session, (_, _, _) =>
        {
            toolInvoked = true;
            return Task.FromResult("{}");
        }));

        Assert.False(toolInvoked);
        Assert.Equal(1, session.KillCount);
        Assert.Equal(1, session.DisposeCount);
    }

    private static Task<string> ExecuteAsync(
        FakeWorkerSession session,
        Func<string, string, CancellationToken, Task<string>>? invokeToolAsync = null)
    {
        return new CodeModeWorkerSupervisor().ExecuteAsync(
            session,
            "return 1;",
            Catalog,
            invokeToolAsync ?? ((_, _, _) => Task.FromResult("{}")),
            (_, _) => Task.FromResult("[]"),
            (_, _) => Task.CompletedTask,
            CancellationToken.None);
    }

    private static FakeWorkerSession CreateSession(string? responseJson = null)
    {
        using var output = new MemoryStream();
        if (responseJson is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(responseJson);
            CodeModeWorkerProtocol.WriteFrameAsync(output, bytes).GetAwaiter().GetResult();
        }
        output.Position = 0;
        return new FakeWorkerSession(new MemoryStream(), new MemoryStream(output.ToArray()));
    }

    private sealed class FakeWorkerSession(Stream hostToWorker, Stream workerToHost) : ICodeModeWorkerSession
    {
        public Stream HostToWorker { get; } = hostToWorker;
        public Stream WorkerToHost { get; } = workerToHost;
        public int KillCount { get; private set; }
        public int DisposeCount { get; private set; }

        public Task KillAsync()
        {
            KillCount++;
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync()
        {
            DisposeCount++;
            await HostToWorker.DisposeAsync();
            await WorkerToHost.DisposeAsync();
        }
    }
}
