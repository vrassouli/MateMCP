using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MateMCP.Api.Data;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

public sealed class NativeEnrollmentEndpointsTests
{
    private const string PublicUrl = "https://api.matemcp.com";
    private const string RelayUrl = "https://relay.matemcp.com";

    [Fact]
    public async Task Native_browser_authorization_rejects_cross_origin_and_missing_antiforgery_tokens()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var client = fixture.App.GetTestClient();
        var verifier = Token(32);
        var state = Token(32);
        var start = await StartAsync(client, verifier, state);
        var fragment = ParseFragment(new Uri(start.AuthorizationUrl).Fragment);
        using var browser = await fixture.CreateBrowserClientAsync(fixture.OwnerId);

        browser.DefaultRequestHeaders.Remove("Origin");
        browser.DefaultRequestHeaders.Add("Origin", "https://attacker.example");
        using var crossOrigin = await browser.PostAsJsonAsync("/api/enrollment/native/authorize",
            new NativeEnrollmentAuthorizationRequest(fragment.RequestId, fragment.State));
        Assert.Equal(HttpStatusCode.BadRequest, crossOrigin.StatusCode);
        Assert.Contains("origin_mismatch", await crossOrigin.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        browser.DefaultRequestHeaders.Remove("Origin");
        browser.DefaultRequestHeaders.Add("Origin", PublicUrl);
        browser.DefaultRequestHeaders.Remove("RequestVerificationToken");
        using var missingToken = await browser.PostAsJsonAsync("/api/enrollment/native/authorize",
            new NativeEnrollmentAuthorizationRequest(fragment.RequestId, fragment.State));
        Assert.Equal(HttpStatusCode.BadRequest, missingToken.StatusCode);
        Assert.Contains("csrf_failed", await missingToken.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Null((await db.Enrollments.SingleAsync()).NativeAuthorizationCodeHash);
    }
    [Fact]
    public async Task Native_authorization_page_is_not_cached_and_loads_the_browser_handoff()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var client = fixture.App.GetTestClient();
        using var response = await client.GetAsync("/native/authorize");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("/portal/native-authorization.js", html, StringComparison.Ordinal);
        Assert.Contains("Connect this computer", html, StringComparison.Ordinal);
        Assert.Contains("Use a different account", html, StringComparison.Ordinal);
        Assert.Contains("MateMCP account", html, StringComparison.Ordinal);
    }
    [Fact]
    public async Task Native_enrollment_uses_fragment_request_pkce_and_one_time_authorization_code()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var client = fixture.App.GetTestClient();

        var verifier = Token(32);
        var state = Token(32);
        var start = await StartAsync(client, verifier, state);
        Assert.Equal(string.Empty, new Uri(start.AuthorizationUrl).Query);
        var fragment = ParseFragment(new Uri(start.AuthorizationUrl).Fragment);
        Assert.Equal(state, fragment.State);
        Assert.Equal(43, fragment.RequestId.Length);

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var enrollment = await db.Enrollments.SingleAsync();
            Assert.Equal(64, enrollment.NativeRequestHash!.Length);
            Assert.Equal(64, enrollment.NativeStateHash!.Length);
            Assert.Equal(43, enrollment.NativeCodeChallenge!.Length);
            Assert.NotEqual(fragment.RequestId, enrollment.NativeRequestHash);
            Assert.NotEqual(state, enrollment.NativeStateHash);
            Assert.Null(enrollment.ApprovedByUserId);
            Assert.Null(enrollment.NativeAuthorizationCodeHash);
            Assert.Null(enrollment.RecoverAgentId);
            Assert.Equal("Windows 11 x64", enrollment.Platform);
        }

        using var browser = await fixture.CreateBrowserClientAsync(fixture.OwnerId);
        using var preview = await browser.PostAsJsonAsync("/api/enrollment/native/preview",
            new NativeEnrollmentAuthorizationRequest(fragment.RequestId, fragment.State));
        if (!preview.IsSuccessStatusCode) throw new InvalidOperationException($"Preview status={(int)preview.StatusCode}; body={await preview.Content.ReadAsStringAsync()}");
        var previewResult = await preview.Content.ReadFromJsonAsync<NativeEnrollmentPreview>();
        Assert.NotNull(previewResult);
        Assert.Equal("Test workstation", previewResult.DeviceName);
        Assert.Equal("owner@example.test", previewResult.AccountEmail);

        using var authorization = await browser.PostAsJsonAsync("/api/enrollment/native/authorize",
            new NativeEnrollmentAuthorizationRequest(fragment.RequestId, fragment.State));
        Assert.Equal(HttpStatusCode.OK, authorization.StatusCode);
        Assert.True(authorization.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", authorization.Headers.GetValues("Referrer-Policy").Single());
        var issued = await authorization.Content.ReadFromJsonAsync<NativeEnrollmentAuthorizationResult>();
        Assert.NotNull(issued);
        Assert.Equal(state, issued.State);
        Assert.Equal("owner@example.test", issued.AccountEmail);
        Assert.StartsWith("http://127.0.0.1:", issued.CallbackUri, StringComparison.Ordinal);
        Assert.Equal(43, issued.Code.Length);

        using var tokenResponse = await client.PostAsJsonAsync("/api/enrollment/native/token",
            new NativeEnrollmentTokenRequest(issued.Code, verifier, state));
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        Assert.True(tokenResponse.Headers.CacheControl?.NoStore);
        var token = await tokenResponse.Content.ReadFromJsonAsync<NativeEnrollmentTokenResult>();
        Assert.NotNull(token);
        Assert.Equal("owner@example.test", token.AccountEmail);
        Assert.StartsWith("agt_", token.AgentId, StringComparison.Ordinal);
        Assert.Equal($"{RelayUrl}/mcp/{token.AgentId}", token.McpUrl);

        using var replay = await client.PostAsJsonAsync("/api/enrollment/native/token",
            new NativeEnrollmentTokenRequest(issued.Code, verifier, state));
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var enrollment = await db.Enrollments.SingleAsync();
            Assert.True(enrollment.Consumed);
            Assert.Equal(64, enrollment.NativeAuthorizationCodeHash!.Length);
            var agent = await db.Agents.SingleAsync(x => x.PublicId == token.AgentId);
            Assert.Equal(fixture.OwnerId, agent.OwnerId);
            Assert.Equal(Hash(token.Credential), agent.CredentialHash);
            Assert.DoesNotContain(token.Credential, agent.CredentialHash, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Native_enrollment_rejects_wrong_state_and_pkce_verifier_without_consuming_the_code()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var client = fixture.App.GetTestClient();
        var verifier = Token(32);
        var state = Token(32);
        var start = await StartAsync(client, verifier, state);
        var fragment = ParseFragment(new Uri(start.AuthorizationUrl).Fragment);
        using var browser = await fixture.CreateBrowserClientAsync(fixture.OwnerId);
        using var authorization = await browser.PostAsJsonAsync("/api/enrollment/native/authorize",
            new NativeEnrollmentAuthorizationRequest(fragment.RequestId, fragment.State));
        var issued = await authorization.Content.ReadFromJsonAsync<NativeEnrollmentAuthorizationResult>();
        Assert.NotNull(issued);

        using var wrongState = await client.PostAsJsonAsync("/api/enrollment/native/token",
            new NativeEnrollmentTokenRequest(issued.Code, verifier, Token(32)));
        Assert.Equal(HttpStatusCode.BadRequest, wrongState.StatusCode);
        using var wrongVerifier = await client.PostAsJsonAsync("/api/enrollment/native/token",
            new NativeEnrollmentTokenRequest(issued.Code, Token(32), state));
        Assert.Equal(HttpStatusCode.BadRequest, wrongVerifier.StatusCode);

        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            Assert.False((await db.Enrollments.SingleAsync()).Consumed);
        }

        using var valid = await client.PostAsJsonAsync("/api/enrollment/native/token",
            new NativeEnrollmentTokenRequest(issued.Code, verifier, state));
        Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
    }

    [Fact]
    public async Task Native_enrollment_recovery_is_bound_to_the_existing_device_owner()
    {
        await using var fixture = await Fixture.CreateAsync(includeExistingAgent: true);
        using var client = fixture.App.GetTestClient();
        var verifier = Token(32);
        var state = Token(32);
        var start = await StartAsync(client, verifier, state, recoverAgentId: "agt_existing");
        var fragment = ParseFragment(new Uri(start.AuthorizationUrl).Fragment);
        await using (var startScope = fixture.App.Services.CreateAsyncScope())
        {
            var startDb = startScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            Assert.Equal("agt_existing", (await startDb.Enrollments.SingleAsync()).RecoverAgentId);
        }

        using var foreignBrowser = await fixture.CreateBrowserClientAsync(fixture.ForeignOwnerId);
        using var forbidden = await foreignBrowser.PostAsJsonAsync("/api/enrollment/native/preview",
            new NativeEnrollmentAuthorizationRequest(fragment.RequestId, fragment.State));
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var ownerBrowser = await fixture.CreateBrowserClientAsync(fixture.OwnerId);
        using var preview = await ownerBrowser.PostAsJsonAsync("/api/enrollment/native/preview",
            new NativeEnrollmentAuthorizationRequest(fragment.RequestId, fragment.State));
        if (!preview.IsSuccessStatusCode) throw new InvalidOperationException($"Preview status={(int)preview.StatusCode}; body={await preview.Content.ReadAsStringAsync()}");
        using var authorization = await ownerBrowser.PostAsJsonAsync("/api/enrollment/native/authorize",
            new NativeEnrollmentAuthorizationRequest(fragment.RequestId, fragment.State));
        var issued = await authorization.Content.ReadFromJsonAsync<NativeEnrollmentAuthorizationResult>();
        Assert.NotNull(issued);
        using var tokenResponse = await client.PostAsJsonAsync("/api/enrollment/native/token",
            new NativeEnrollmentTokenRequest(issued.Code, verifier, state));
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        var token = await tokenResponse.Content.ReadFromJsonAsync<NativeEnrollmentTokenResult>();
        Assert.NotNull(token);
        Assert.Equal("agt_existing", token.AgentId);

        await using var scope = fixture.App.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Equal(1, await db.Agents.CountAsync(x => x.PublicId == "agt_existing"));
        Assert.Equal(Hash(token.Credential), (await db.Agents.SingleAsync(x => x.PublicId == "agt_existing")).CredentialHash);
    }

    [Fact]
    public async Task Native_enrollment_rejects_invalid_callback_and_expired_requests()
    {
        await using var fixture = await Fixture.CreateAsync();
        using var client = fixture.App.GetTestClient();
        var invalid = new NativeEnrollmentStart(
            "Test workstation", "Windows", "https://attacker.example/callback", Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(Token(32)))), Token(32));
        using var invalidResponse = await client.PostAsJsonAsync("/api/enrollment/native/start", invalid);
        Assert.Equal(HttpStatusCode.BadRequest, invalidResponse.StatusCode);

        var verifier = Token(32);
        var state = Token(32);
        var start = await StartAsync(client, verifier, state);
        var fragment = ParseFragment(new Uri(start.AuthorizationUrl).Fragment);
        await using (var scope = fixture.App.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            var enrollment = await db.Enrollments.SingleAsync();
            enrollment.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        using var browser = await fixture.CreateBrowserClientAsync(fixture.OwnerId);
        using var preview = await browser.PostAsJsonAsync("/api/enrollment/native/preview",
            new NativeEnrollmentAuthorizationRequest(fragment.RequestId, fragment.State));
        Assert.Equal(HttpStatusCode.BadRequest, preview.StatusCode);
        await StartAsync(client, Token(32), Token(32));
        await using var cleanupScope = fixture.App.Services.CreateAsyncScope();
        var cleanupDb = cleanupScope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        Assert.Equal(1, await cleanupDb.Enrollments.CountAsync());
    }

    private static async Task<NativeEnrollmentStartResult> StartAsync(
        HttpClient client,
        string verifier,
        string state,
        string? recoverAgentId = null)
    {
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using var response = await client.PostAsJsonAsync("/api/enrollment/native/start", new NativeEnrollmentStart(
            "Test workstation", "Windows 11 x64", "http://127.0.0.1:45678/devices/enrollment/callback",
            challenge, state, recoverAgentId));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<NativeEnrollmentStartResult>()
            ?? throw new InvalidOperationException("Native enrollment start response was empty.");
    }

    private static (string RequestId, string State) ParseFragment(string fragment)
    {
        var values = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(fragment.TrimStart('#'));
        return (values["request"].ToString(), values["state"].ToString());
    }

    private static string Token(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _anchor;
        public WebApplication App { get; }
        public Guid OwnerId { get; } = Guid.NewGuid();
        public Guid ForeignOwnerId { get; } = Guid.NewGuid();

        private Fixture(WebApplication app, SqliteConnection anchor)
        {
            App = app;
            _anchor = anchor;
        }

        public static async Task<Fixture> CreateAsync(bool includeExistingAgent = false)
        {
            var connectionString = $"Data Source=NativeEnrollment_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
            var anchor = new SqliteConnection(connectionString);
            await anchor.OpenAsync();

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddDbContext<ControlPlaneDbContext>(options => options.UseSqlite(connectionString));
            builder.Services.AddAntiforgery(options =>
            {
                options.HeaderName = "RequestVerificationToken";
                options.Cookie.Name = "MateMCP.Test.Antiforgery";
                options.Cookie.SameSite = SameSiteMode.Strict;
            });

            var app = builder.Build();
            app.Use(async (context, next) =>
            {
                if (Guid.TryParse(context.Request.Headers["X-Test-User"], out var userId))
                {
                    var email = context.Request.Headers["X-Test-Email"].ToString();
                    context.User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                        new Claim(ClaimTypes.Name, email)
                    ], "test"));
                }
                await next();
            });
            NativeEnrollmentEndpoints.Map(app, PublicUrl, RelayUrl);
            await app.StartAsync();

            var fixture = new Fixture(app, anchor);
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.Users.AddRange(
                User(fixture.OwnerId, "owner@example.test"),
                User(fixture.ForeignOwnerId, "foreign@example.test"));
            if (includeExistingAgent)
                db.Agents.Add(Device("agt_existing", fixture.OwnerId, "previous-credential"));
            await db.SaveChangesAsync();
            return fixture;
        }

        public async Task<HttpClient> CreateBrowserClientAsync(Guid userId)
        {
            var client = App.GetTestClient();
            client.DefaultRequestHeaders.Add("Origin", PublicUrl);
            client.DefaultRequestHeaders.Add("X-Test-User", userId.ToString());
            client.DefaultRequestHeaders.Add("X-Test-Email", userId == OwnerId ? "owner@example.test" : "foreign@example.test");
            using var csrfResponse = await client.GetAsync("/api/enrollment/native/csrf");
            csrfResponse.EnsureSuccessStatusCode();
            var csrf = await csrfResponse.Content.ReadFromJsonAsync<CsrfResponse>();
            Assert.NotNull(csrf?.RequestToken);
            var cookie = csrfResponse.Headers.GetValues("Set-Cookie")
                .Single(x => x.StartsWith("MateMCP.Test.Antiforgery=", StringComparison.Ordinal))
                .Split(';', 2)[0];
            client.DefaultRequestHeaders.Add("Cookie", cookie);
            client.DefaultRequestHeaders.Add("RequestVerificationToken", csrf.RequestToken);
            return client;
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
                CredentialHash = Hash(credential)
            };

        private sealed record CsrfResponse(string RequestToken);
    }
}
