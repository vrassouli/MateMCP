using System.Net.Http.Headers;
using System.Net.Http.Json;
using MateMCP.Api;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MateMCP.Api.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

public sealed class DeviceManagementEndpointsSqliteTests
{
    [Fact]
    public async Task GetDevices_OrdersSameNameByCreatedAt_OnSqlite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new MateMCP.Api.Security.AgentApiKeyProtection(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        builder.Services.AddDbContext<ControlPlaneDbContext>(options => options.UseSqlite(connection));

        await using var app = builder.Build();
        DeviceManagementEndpoints.Map(app, "https://relay.test");
        await app.StartAsync();

        var ownerId = Guid.NewGuid();
        const string actorToken = "device-regression-test-token";
        var firstCreatedAt = new DateTimeOffset(2026, 9, 1, 8, 0, 0, TimeSpan.Zero);
        var secondCreatedAt = firstCreatedAt.AddHours(1);
        var thirdCreatedAt = firstCreatedAt.AddHours(2);

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            await db.Database.EnsureCreatedAsync();

            db.Users.Add(new UserAccount
            {
                Id = ownerId,
                Email = "sqlite-device-test@example.test",
                NormalizedEmail = "SQLITE-DEVICE-TEST@EXAMPLE.TEST",
                PasswordHash = "not-used"
            });

            db.Agents.AddRange(
                Device("agt_second", secondCreatedAt, actorToken),
                Device("agt_third", thirdCreatedAt, "third-token"),
                Device("agt_first", firstCreatedAt, "first-token"));

            await db.SaveChangesAsync();
        }

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", actorToken);

        using var response = await client.GetAsync("/api/agents/agt_second/devices");
        response.EnsureSuccessStatusCode();

        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        var ids = json.RootElement.EnumerateArray()
            .Select(item => item.GetProperty("id").GetString())
            .ToArray();

        Assert.Equal(new[] { "agt_first", "agt_second", "agt_third" }, ids);

        AgentDevice Device(string publicId, DateTimeOffset createdAt, string token)
            => new()
            {
                PublicId = publicId,
                OwnerId = ownerId,
                Name = "Same device name",
                Platform = "test",
                CredentialHash = Hash(token),
                CreatedAt = createdAt
            };
    }

    [Fact]
    public async Task GetDevices_ReportsLastUsedPerDeviceAndRefreshesFromSuccessfulRequests_OnSqlite()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new MateMCP.Api.Security.AgentApiKeyProtection(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        builder.Services.AddDbContext<ControlPlaneDbContext>(options => options.UseSqlite(connection));

        await using var app = builder.Build();
        DeviceManagementEndpoints.Map(app, "https://relay.test");
        AgentActivityEndpoints.Map(app, "internal-activity-key");
        await app.StartAsync();

        var ownerId = Guid.NewGuid();
        const string actorToken = "last-used-device-test-token";

        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(new UserAccount
            {
                Id = ownerId,
                Email = "last-used-device-test@example.test",
                NormalizedEmail = "LAST-USED-DEVICE-TEST@EXAMPLE.TEST",
                PasswordHash = "not-used"
            });
            db.Agents.AddRange(
                Device("agt_actor", "Actor device", actorToken),
                Device("agt_other", "Other device", "other-device-token"));
            await db.SaveChangesAsync();
        }

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", actorToken);

        using var initialResponse = await client.GetAsync("/api/agents/agt_actor/devices");
        initialResponse.EnsureSuccessStatusCode();
        using var initialJson = JsonDocument.Parse(await initialResponse.Content.ReadAsStreamAsync());
        Assert.Null(LastUsedAt(initialJson.RootElement, "agt_actor"));
        Assert.Null(LastUsedAt(initialJson.RootElement, "agt_other"));

        await RecordActivityAsync(client, "agt_actor", "connected", "success");
        await RecordActivityAsync(client, "agt_actor", "request", "failure");
        await RecordActivityAsync(client, "agt_other", "request", "success");

        using var refreshedResponse = await client.GetAsync("/api/agents/agt_actor/devices");
        refreshedResponse.EnsureSuccessStatusCode();
        using var refreshedJson = JsonDocument.Parse(await refreshedResponse.Content.ReadAsStreamAsync());
        Assert.Null(LastUsedAt(refreshedJson.RootElement, "agt_actor"));
        Assert.NotNull(LastUsedAt(refreshedJson.RootElement, "agt_other"));

        await RecordActivityAsync(client, "agt_actor", "request", "success");

        using var finalResponse = await client.GetAsync("/api/agents/agt_actor/devices");
        finalResponse.EnsureSuccessStatusCode();
        using var finalJson = JsonDocument.Parse(await finalResponse.Content.ReadAsStreamAsync());
        Assert.NotNull(LastUsedAt(finalJson.RootElement, "agt_actor"));
        Assert.NotNull(LastUsedAt(finalJson.RootElement, "agt_other"));

        AgentDevice Device(string publicId, string name, string token)
            => new()
            {
                PublicId = publicId,
                OwnerId = ownerId,
                Name = name,
                Platform = "test",
                CredentialHash = Hash(token)
            };
    }

    private static async Task RecordActivityAsync(HttpClient client, string agentId, string type, string status)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/agents/activity");
        request.Headers.Add("X-MateMCP-Internal-Key", "internal-activity-key");
        request.Content = JsonContent.Create(new
        {
            AgentId = agentId,
            Type = type,
            Status = status,
            Level = status == "failure" ? "error" : "info",
            Operation = "tools/call",
            Message = status == "success" ? "Completed successfully." : "Request failed."
        });

        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
    }

    private static DateTimeOffset? LastUsedAt(JsonElement devices, string deviceId)
    {
        var device = devices.EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == deviceId);
        var value = device.GetProperty("lastUsedAt");
        return value.ValueKind == JsonValueKind.Null ? null : value.GetDateTimeOffset();
    }

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
