using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MateMCP.Api;
using MateMCP.Api.Data;
using MateMCP.Api.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

public sealed class AgentApiKeyEndpointsTests
{
    private const string InternalKey = "api-key-internal-test-secret";


    [Fact]
    public async Task Concurrent_api_key_renewals_never_leave_more_than_one_usable_key()
    {
        await using var fixture = await Fixture.CreateAsync(sharedMemory: true);
        using var firstClient = fixture.App.GetTestClient();
        using var secondClient = fixture.App.GetTestClient();
        firstClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.ActorToken);
        secondClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.ActorToken);

        using var initialResponse = await firstClient.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key", null);
        initialResponse.EnsureSuccessStatusCode();
        Assert.True(initialResponse.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", initialResponse.Headers.GetValues("Referrer-Policy").Single());
        var initial = await initialResponse.Content.ReadFromJsonAsync<AgentApiKeyIssue>();
        Assert.NotNull(initial);

        var responses = await Task.WhenAll(
            firstClient.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key/renew", null),
            secondClient.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key/renew", null));
        try
        {
            Assert.All(responses, response => Assert.Contains(response.StatusCode,
                new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }));
            var issuedKeys = new List<string>();
            foreach (var response in responses.Where(x => x.StatusCode == HttpStatusCode.OK))
            {
                var issue = await response.Content.ReadFromJsonAsync<AgentApiKeyIssue>();
                Assert.NotNull(issue);
                issuedKeys.Add(issue.ApiKey);
            }
            Assert.NotEmpty(issuedKeys);

            var usableKeys = 0;
            foreach (var key in issuedKeys)
            {
                using var authentication = await AuthenticateKeyAsync(firstClient, "agt_target", key);
                if (authentication.StatusCode == HttpStatusCode.OK)
                    usableKeys++;
            }
            Assert.Equal(1, usableKeys);

            await using var scope = fixture.App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            Assert.Equal(1, await db.AgentApiKeys.CountAsync(x => x.AgentDeviceId == fixture.TargetDeviceId && x.RevokedAt == null));
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    [Fact]
    public async Task Revoking_a_device_also_permanently_revokes_its_api_key()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var client = fixture.App.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.ActorToken);
        using var created = await client.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key", null);
        var issue = await created.Content.ReadFromJsonAsync<AgentApiKeyIssue>();
        Assert.NotNull(issue);

        using var deviceRevoked = await client.DeleteAsync("/api/agents/agt_actor/devices/agt_target");
        Assert.Equal(HttpStatusCode.OK, deviceRevoked.StatusCode);

        using var authentication = await AuthenticateKeyAsync(client, "agt_target", issue.ApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized, authentication.StatusCode);

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var key = await db.AgentApiKeys.SingleAsync(x => x.AgentDeviceId == fixture.TargetDeviceId);
        Assert.NotNull(key.RevokedAt);
        Assert.Contains(await db.AuditEvents.Where(x => x.AgentDeviceId == fixture.TargetDeviceId).Select(x => x.EventType).ToListAsync(),
            x => x == "agent.api_key.revoked");
    }

    [Fact]
    public async Task Api_key_creation_requires_an_https_public_relay_url()
    {
        await using var fixture = await Fixture.CreateAsync(relayUrl: "http://relay.test");
        using var client = fixture.App.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.ActorToken);

        using var response = await client.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key", null);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Empty(await db.AgentApiKeys.ToListAsync());
    }


    [Fact]
    public async Task Api_key_authentication_rejects_a_disabled_owner()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var client = fixture.App.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.ActorToken);
        using var created = await client.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key", null);
        var issue = await created.Content.ReadFromJsonAsync<AgentApiKeyIssue>();
        Assert.NotNull(issue);

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var owner = await db.Users.SingleAsync(x => x.Email == "api-key-owner@example.test");
            owner.IsDisabled = true;
            await db.SaveChangesAsync();
        }

        using var authentication = await AuthenticateKeyAsync(client, "agt_target", issue.ApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized, authentication.StatusCode);
    }

    [Fact]
    public async Task Device_api_key_supports_create_renew_revoke_delete_and_device_isolation()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var client = fixture.App.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.ActorToken);

        using var created = await client.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key", null);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var first = await created.Content.ReadFromJsonAsync<AgentApiKeyIssue>();
        Assert.NotNull(first);
        Assert.True(AgentApiKeyCredential.TryGetKeyId(first.ApiKey, out var firstKeyId));
        Assert.Equal(firstKeyId, first.KeyId);
        using (var initialStatusResponse = await client.GetAsync("/api/agents/agt_actor/devices"))
        using (var initialStatusJson = JsonDocument.Parse(await initialStatusResponse.Content.ReadAsStringAsync()))
        {
            var targetStatus = initialStatusJson.RootElement.EnumerateArray()
                .Single(x => x.GetProperty("id").GetString() == "agt_target");
            Assert.Equal(first.KeyId, targetStatus.GetProperty("apiKeyId").GetString());
            Assert.Equal(first.CreatedAt, targetStatus.GetProperty("apiKeyCreatedAt").GetDateTimeOffset());
        }
        await using (var keyScope = fixture.App.Services.CreateAsyncScope())
        {
            var keyDb = keyScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var storedKey = await keyDb.AgentApiKeys.SingleAsync(x => x.AgentDeviceId == fixture.TargetDeviceId);
            Assert.Equal(64, storedKey.KeyHash.Length);
            Assert.NotEqual(first.ApiKey, storedKey.KeyHash);
            Assert.True(AgentApiKeyCredential.Verify(first.ApiKey, storedKey.KeyHash));
        }

        using var duplicate = await client.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key", null);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var firstAuthentication = await AuthenticateKeyAsync(client, "agt_target", first.ApiKey);
        Assert.Equal(HttpStatusCode.OK, firstAuthentication.StatusCode);
        using (var authJson = JsonDocument.Parse(await firstAuthentication.Content.ReadAsStringAsync()))
        {
            Assert.Equal("agt_target", authJson.RootElement.GetProperty("agentId").GetString());
            Assert.Equal(first.KeyId, authJson.RootElement.GetProperty("keyId").GetString());
            Assert.Contains("mcp:read", authJson.RootElement.GetProperty("scopes").EnumerateArray().Select(x => x.GetString()));
        }

        using var wrongDevice = await AuthenticateKeyAsync(client, "agt_actor", first.ApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongDevice.StatusCode);

        using var renewed = await client.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key/renew", null);
        Assert.Equal(HttpStatusCode.OK, renewed.StatusCode);
        var second = await renewed.Content.ReadFromJsonAsync<AgentApiKeyIssue>();
        Assert.NotNull(second);
        Assert.NotEqual(first.ApiKey, second.ApiKey);
        Assert.NotEqual(first.KeyId, second.KeyId);
        using (var renewedStatusResponse = await client.GetAsync("/api/agents/agt_actor/devices"))
        using (var renewedStatusJson = JsonDocument.Parse(await renewedStatusResponse.Content.ReadAsStringAsync()))
        {
            var targetStatus = renewedStatusJson.RootElement.EnumerateArray()
                .Single(x => x.GetProperty("id").GetString() == "agt_target");
            Assert.Equal(second.KeyId, targetStatus.GetProperty("apiKeyId").GetString());
        }

        using var oldKey = await AuthenticateKeyAsync(client, "agt_target", first.ApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized, oldKey.StatusCode);
        using var newKey = await AuthenticateKeyAsync(client, "agt_target", second.ApiKey);
        Assert.Equal(HttpStatusCode.OK, newKey.StatusCode);

        using var revoked = await client.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key/revoke", null);
        Assert.Equal(HttpStatusCode.OK, revoked.StatusCode);
        using var revokedKey = await AuthenticateKeyAsync(client, "agt_target", second.ApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedKey.StatusCode);
        using (var statusResponse = await client.GetAsync("/api/agents/agt_actor/devices"))
        using (var statusJson = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync()))
        {
            var targetStatus = statusJson.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetString() == "agt_target");
            Assert.Equal("revoked", targetStatus.GetProperty("apiKeyStatus").GetString());
            Assert.Equal(second.KeyId, targetStatus.GetProperty("apiKeyId").GetString());
        }
        using var regenerated = await client.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key", null);
        Assert.Equal(HttpStatusCode.OK, regenerated.StatusCode);
        var third = await regenerated.Content.ReadFromJsonAsync<AgentApiKeyIssue>();
        Assert.NotNull(third);
        Assert.NotEqual(second.ApiKey, third.ApiKey);

        using var deleted = await client.DeleteAsync("/api/agents/agt_actor/devices/agt_target/api-key");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        using var deletedKey = await AuthenticateKeyAsync(client, "agt_target", third.ApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized, deletedKey.StatusCode);
        using (var statusResponse = await client.GetAsync("/api/agents/agt_actor/devices"))
        using (var statusJson = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync()))
        {
            var targetStatus = statusJson.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetString() == "agt_target");
            Assert.Equal("none", targetStatus.GetProperty("apiKeyStatus").GetString());
            Assert.Equal(JsonValueKind.Null, targetStatus.GetProperty("apiKeyId").ValueKind);
        }
        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Empty(await db.AgentApiKeys.Where(x => x.AgentDeviceId == fixture.TargetDeviceId).ToListAsync());
        var auditTypes = await db.AuditEvents
            .Where(x => x.AgentDeviceId == fixture.TargetDeviceId)
            .Select(x => x.EventType)
            .ToListAsync();
        Assert.Contains("agent.api_key.created", auditTypes);
        Assert.Contains("agent.api_key.renewed", auditTypes);
        Assert.Contains("agent.api_key.revoked", auditTypes);
        Assert.Contains("agent.api_key.deleted", auditTypes);
        Assert.DoesNotContain(first.ApiKey, string.Join("\n", await db.AuditEvents.Select(x => x.Detail).ToListAsync()), StringComparison.Ordinal);
    }


    [Fact]
    public async Task Device_api_key_management_is_owner_authorized_and_list_exposes_only_non_secret_status()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var client = fixture.App.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.ActorToken);

        using var foreignCreate = await client.PostAsync("/api/agents/agt_actor/devices/agt_foreign/api-key", null);
        Assert.Equal(HttpStatusCode.NotFound, foreignCreate.StatusCode);

        using var create = await client.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key", null);
        create.EnsureSuccessStatusCode();
        var issue = await create.Content.ReadFromJsonAsync<AgentApiKeyIssue>();
        Assert.NotNull(issue);

        using var list = await client.GetAsync("/api/agents/agt_actor/devices");
        list.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var target = json.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetString() == "agt_target");
        Assert.Equal("active", target.GetProperty("apiKeyStatus").GetString());
        Assert.True(target.GetProperty("apiKeyCreatedAt").ValueKind == JsonValueKind.String);
        Assert.False(target.TryGetProperty("apiKey", out _));
        Assert.False(target.TryGetProperty("apiKeyHash", out _));
        Assert.DoesNotContain("agt_foreign", await list.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }


    [Fact]
    public async Task Api_key_authentication_requires_internal_authentication_and_rejects_disabled_or_revoked_devices()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var client = fixture.App.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.ActorToken);
        using var created = await client.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key", null);
        var issue = await created.Content.ReadFromJsonAsync<AgentApiKeyIssue>();
        Assert.NotNull(issue);

        using var missingInternalKey = new HttpRequestMessage(HttpMethod.Post, "/internal/agents/api-key/authenticate")
        {
            Content = JsonContent.Create(new { AgentId = "agt_target", ApiKey = issue.ApiKey })
        };
        using var unauthorized = await client.SendAsync(missingInternalKey);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var target = await db.Agents.SingleAsync(x => x.PublicId == "agt_target");
            target.IsRevoked = true;
            await db.SaveChangesAsync();
        }

        using var revokedDevice = await AuthenticateKeyAsync(client, "agt_target", issue.ApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedDevice.StatusCode);
    }


    [Fact]
    public async Task Concurrent_api_key_creation_leaves_at_most_one_active_key()
    {
        await using var fixture = await Fixture.CreateAsync(sharedMemory: true);
        using var firstClient = fixture.App.GetTestClient();
        using var secondClient = fixture.App.GetTestClient();
        firstClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.ActorToken);
        secondClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.ActorToken);

        var results = await Task.WhenAll(
            firstClient.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key", null),
            secondClient.PostAsync("/api/agents/agt_actor/devices/agt_target/api-key", null));
        try
        {
            Assert.Single(results, x => x.StatusCode == HttpStatusCode.OK);
            Assert.Single(results, x => x.StatusCode == HttpStatusCode.Conflict);
            await using var scope = fixture.App.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            Assert.Equal(1, await db.AgentApiKeys.CountAsync(x => x.AgentDeviceId == fixture.TargetDeviceId && x.RevokedAt == null));
        }
        finally
        {
            foreach (var response in results) response.Dispose();
        }
    }


    [Fact]
    public void Api_key_tokens_are_high_entropy_canonical_and_verified_in_constant_time()
    {
        var generated = AgentApiKeyCredential.Generate();
        Assert.Equal(32, generated.KeyId.Length);
        Assert.True(AgentApiKeyCredential.TryGetKeyId(generated.Token, out var keyId));
        Assert.Equal(generated.KeyId, keyId);
        Assert.True(AgentApiKeyCredential.Verify(generated.Token, generated.KeyHash));
        Assert.False(AgentApiKeyCredential.Verify(generated.Token + "x", generated.KeyHash));
        Assert.False(AgentApiKeyCredential.TryGetKeyId("mmcp_bad.invalid", out _));
        Assert.False(AgentApiKeyCredential.TryGetKeyId(null, out _));
    }

    [Fact]
    public async Task Active_key_is_recoverable_from_any_owned_device_but_not_foreign_or_revoked_actors()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var actor = fixture.App.GetTestClient();
        actor.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.ActorToken);
        using var other = fixture.App.GetTestClient();
        other.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "target-device-token");
        using var foreign = fixture.App.GetTestClient();
        foreign.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "foreign-device-token");
        const string targetPath = "/api/agents/agt_target/devices/agt_actor/api-key";
        using var created = await actor.PostAsync("/api/agents/agt_actor/devices/agt_actor/api-key", null);
        created.EnsureSuccessStatusCode();
        var issued = await created.Content.ReadFromJsonAsync<AgentApiKeyIssue>();
        Assert.NotNull(issued);

        using var recovered = await other.GetAsync(targetPath);
        recovered.EnsureSuccessStatusCode();
        Assert.True(recovered.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", recovered.Headers.GetValues("Referrer-Policy").Single());
        Assert.Equal(issued, await recovered.Content.ReadFromJsonAsync<AgentApiKeyIssue>());
        using var ownRecovery = await actor.GetAsync("/api/agents/agt_actor/devices/agt_actor/api-key");
        Assert.Equal(issued, await ownRecovery.Content.ReadFromJsonAsync<AgentApiKeyIssue>());
        using var foreignRecovery = await foreign.GetAsync("/api/agents/agt_foreign/devices/agt_actor/api-key");
        Assert.Equal(HttpStatusCode.NotFound, foreignRecovery.StatusCode);
        using var spoofed = await foreign.GetAsync(targetPath);
        Assert.Equal(HttpStatusCode.Unauthorized, spoofed.StatusCode);

        using var list = await other.GetAsync("/api/agents/agt_target/devices");
        var listBody = await list.Content.ReadAsStringAsync();
        Assert.DoesNotContain(issued.ApiKey, listBody, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(listBody);
        var status = json.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetString() == "agt_actor");
        Assert.True(status.GetProperty("apiKeyRecoverable").GetBoolean());
        Assert.False(status.TryGetProperty("protectedKey", out _));

        using (var scope = fixture.App.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var key = await db.AgentApiKeys.SingleAsync();
            Assert.NotNull(key.ProtectedKey);
            Assert.DoesNotContain(issued.ApiKey, key.ProtectedKey, StringComparison.Ordinal);
            Assert.True(AgentApiKeyCredential.Verify(issued.ApiKey, key.KeyHash));
            Assert.DoesNotContain(issued.ApiKey, string.Join("\n", await db.AuditEvents.Select(x => x.Detail).ToListAsync()), StringComparison.Ordinal);
        }

        using var renewed = await other.PostAsync(targetPath + "/renew", null);
        renewed.EnsureSuccessStatusCode();
        var replacement = await renewed.Content.ReadFromJsonAsync<AgentApiKeyIssue>();
        Assert.NotNull(replacement);
        Assert.NotEqual(issued.ApiKey, replacement.ApiKey);
        using var oldAuthentication = await AuthenticateKeyAsync(actor, "agt_actor", issued.ApiKey);
        Assert.Equal(HttpStatusCode.Unauthorized, oldAuthentication.StatusCode);
        using var newRecovery = await actor.GetAsync("/api/agents/agt_actor/devices/agt_actor/api-key");
        Assert.Equal(replacement, await newRecovery.Content.ReadFromJsonAsync<AgentApiKeyIssue>());

        using var revoked = await other.PostAsync(targetPath + "/revoke", null);
        revoked.EnsureSuccessStatusCode();
        using var afterRevocation = await other.GetAsync(targetPath);
        Assert.Equal(HttpStatusCode.NotFound, afterRevocation.StatusCode);
        using (var scope = fixture.App.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            Assert.Null((await db.AgentApiKeys.SingleAsync()).ProtectedKey);
        }

        using var reissued = await actor.PostAsync("/api/agents/agt_actor/devices/agt_actor/api-key", null);
        reissued.EnsureSuccessStatusCode();
        using var removedActor = await actor.DeleteAsync("/api/agents/agt_actor/devices/agt_target");
        removedActor.EnsureSuccessStatusCode();
        using var revokedActor = await other.GetAsync(targetPath);
        Assert.Equal(HttpStatusCode.Unauthorized, revokedActor.StatusCode);
        using var deleted = await actor.DeleteAsync("/api/agents/agt_actor/devices/agt_actor/api-key");
        deleted.EnsureSuccessStatusCode();
        using var deletedRecovery = await actor.GetAsync("/api/agents/agt_actor/devices/agt_actor/api-key");
        Assert.Equal(HttpStatusCode.NotFound, deletedRecovery.StatusCode);
    }

    [Fact]
    public async Task Legacy_hash_only_key_stays_valid_and_requires_explicit_renewal_to_recover()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var client = fixture.App.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.ActorToken);
        var legacy = AgentApiKeyCredential.Generate();
        using (var scope = fixture.App.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            db.AgentApiKeys.Add(new AgentApiKey
            {
                AgentDeviceId = fixture.TargetDeviceId, KeyId = legacy.KeyId, KeyHash = legacy.KeyHash
            });
            await db.SaveChangesAsync();
        }
        const string path = "/api/agents/agt_actor/devices/agt_target/api-key";
        using var authentication = await AuthenticateKeyAsync(client, "agt_target", legacy.Token);
        Assert.Equal(HttpStatusCode.OK, authentication.StatusCode);
        using var recovery = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Conflict, recovery.StatusCode);
        using var list = await client.GetAsync("/api/agents/agt_actor/devices");
        using var json = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        Assert.False(json.RootElement.EnumerateArray().Single(x => x.GetProperty("id").GetString() == "agt_target").GetProperty("apiKeyRecoverable").GetBoolean());
        using var renew = await client.PostAsync(path + "/renew", null);
        renew.EnsureSuccessStatusCode();
        var issued = await renew.Content.ReadFromJsonAsync<AgentApiKeyIssue>();
        using var retrieved = await client.GetAsync(path);
        Assert.Equal(issued, await retrieved.Content.ReadFromJsonAsync<AgentApiKeyIssue>());
    }

    [Fact]
    public async Task Disabled_owner_cannot_recover_api_key()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var client = fixture.App.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.ActorToken);
        const string path = "/api/agents/agt_actor/devices/agt_target/api-key";
        using var created = await client.PostAsync(path, null);
        created.EnsureSuccessStatusCode();
        using (var scope = fixture.App.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            (await db.Users.SingleAsync(x => x.Email == "api-key-owner@example.test")).IsDisabled = true;
            await db.SaveChangesAsync();
        }
        using var recovery = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, recovery.StatusCode);
    }

    private static async Task<HttpResponseMessage> AuthenticateKeyAsync(HttpClient client, string deviceId, string apiKey)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/internal/agents/api-key/authenticate")
        {
            Content = JsonContent.Create(new { AgentId = deviceId, ApiKey = apiKey })
        };
        request.Headers.Add("X-MateMCP-Internal-Key", InternalKey);
        return await client.SendAsync(request);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _anchor;
        public WebApplication App { get; }
        public string ActorToken { get; } = "api-key-actor-device-credential";
        public Guid TargetDeviceId { get; private set; }

        private Fixture(WebApplication app, SqliteConnection anchor)
        {
            App = app;
            _anchor = anchor;
        }

        public static async Task<Fixture> CreateAsync(bool sharedMemory = false, string relayUrl = "https://relay.test")
        {
            var connectionString = sharedMemory
                ? $"Data Source=ApiKeyTests_{Guid.NewGuid():N};Mode=Memory;Cache=Shared"
                : "Data Source=:memory:";
            var anchor = new SqliteConnection(connectionString);
            await anchor.OpenAsync();

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(new MateMCP.Api.Security.AgentApiKeyProtection(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
            builder.Logging.ClearProviders();
            if (sharedMemory)
                builder.Services.AddDbContext<ControlPlaneDbContext>(options => options.UseSqlite(connectionString));
            else
                builder.Services.AddDbContext<ControlPlaneDbContext>(options => options.UseSqlite(anchor));

            var app = builder.Build();
            DeviceManagementEndpoints.Map(app, relayUrl);
            AgentApiKeyAuthenticationEndpoints.Map(app, InternalKey);
            await app.StartAsync();

            var fixture = new Fixture(app, anchor);
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
                await db.Database.EnsureCreatedAsync();
                var ownerId = Guid.NewGuid();
                var foreignOwnerId = Guid.NewGuid();
                db.Users.AddRange(
                    User(ownerId, "api-key-owner@example.test"),
                    User(foreignOwnerId, "api-key-foreign@example.test"));
                var target = Device("agt_target", ownerId, "target-device-token");
                fixture.TargetDeviceId = target.Id;
                db.Agents.AddRange(
                    Device("agt_actor", ownerId, fixture.ActorToken),
                    target,
                    Device("agt_foreign", foreignOwnerId, "foreign-device-token"));
                await db.SaveChangesAsync();
            }

            return fixture;
        }

        public async ValueTask DisposeAsync()
        {
            await App.DisposeAsync();
            await _anchor.DisposeAsync();
        }

        private static UserAccount User(Guid id, string email)
            => new()
            {
                Id = id,
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                PasswordHash = "not-used"
            };

        private static AgentDevice Device(string publicId, Guid ownerId, string credential)
            => new()
            {
                PublicId = publicId,
                OwnerId = ownerId,
                Name = publicId,
                Platform = "test",
                CredentialHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(credential)))
            };
    }
}
