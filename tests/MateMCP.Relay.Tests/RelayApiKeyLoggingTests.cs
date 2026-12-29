using System.Collections.Concurrent;
using System.Diagnostics;
using MateMCP.Relay;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;

public sealed class RelayApiKeyLoggingTests
{
    [Fact]
    public async Task Api_key_query_is_absent_from_hosting_logs_and_request_activities()
    {
        const string apiKey = "mmcp_test_api_key_must_never_be_logged_406";
        using var logs = new CapturingLoggerProvider();
        var activitySnapshots = new ConcurrentQueue<string>();
        using var activityListener = new ActivityListener
        {
            ShouldListenTo = static _ => true,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity => activitySnapshots.Enqueue(DescribeActivity(activity)),
            ActivityStopped = activity => activitySnapshots.Enqueue(DescribeActivity(activity))
        };
        ActivitySource.AddActivityListener(activityListener);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        RelayLoggingConfiguration.Configure(builder.Logging);

        await using var app = builder.Build();
        app.MapGet("/mcp/{deviceId}/api-key", (HttpContext context, ILoggerFactory loggerFactory) =>
        {
            loggerFactory.CreateLogger("MateMCP.Relay.RequestDiagnostics").LogInformation(
                "Remote MCP request {Method} {Path} -> {StatusCode}",
                context.Request.Method,
                context.Request.Path,
                StatusCodes.Status200OK);
            return Results.Ok();
        });

        await app.StartAsync();
        try
        {
            using var response = await app.GetTestClient().GetAsync($"/mcp/agt_logging_test/api-key?api_key={Uri.EscapeDataString(apiKey)}");
            Assert.Equal(StatusCodes.Status200OK, (int)response.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }

        var capturedLogs = string.Join(Environment.NewLine, logs.Messages);
        Assert.DoesNotContain(apiKey, capturedLogs, StringComparison.Ordinal);
        Assert.Contains("MateMCP.Relay.RequestDiagnostics", capturedLogs, StringComparison.Ordinal);
        Assert.Contains("GET /mcp/agt_logging_test/api-key -> 200", capturedLogs, StringComparison.Ordinal);
        Assert.DoesNotContain("Microsoft.AspNetCore.Hosting.Diagnostics", capturedLogs, StringComparison.Ordinal);

        Assert.Contains(activitySnapshots, snapshot => snapshot.Contains("Microsoft.AspNetCore", StringComparison.Ordinal));
        var capturedActivities = string.Join(Environment.NewLine, activitySnapshots);
        Assert.DoesNotContain(apiKey, capturedActivities, StringComparison.Ordinal);
    }

    private static string DescribeActivity(Activity activity)
    {
        var values = new List<string>
        {
            activity.Source.Name,
            activity.TraceStateString ?? string.Empty,
            activity.OperationName,
            activity.DisplayName
        };
        values.AddRange(activity.Tags.Select(tag => $"{tag.Key}={tag.Value}"));
        values.AddRange(activity.Baggage.Select(item => $"{item.Key}={item.Value}"));
        foreach (var activityEvent in activity.Events)
        {
            values.Add(activityEvent.Name);
            values.AddRange(activityEvent.Tags.Select(tag => $"{tag.Key}={tag.Value}"));
        }
        return string.Join(" | ", values);
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public IReadOnlyCollection<string> Messages => _messages.ToArray();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string categoryName, ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue($"{categoryName}|{logLevel}|{formatter(state, exception)}");
            }
        }
    }
}
