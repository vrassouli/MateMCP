using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MateMCP.Agent.Configuration;
using MateMCP.Agent.Relay;
using MateMCP.Agent.Security;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging.Abstractions;

public sealed class NativeEnrollmentServiceTests
{
    private const string AuthorizationCode = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    [Fact]
    public async Task Native_sign_in_uses_loopback_callback_pkce_and_stores_the_device_credential()
    {
        var configurationPath = Path.Combine(Path.GetTempPath(), $"matemcp-native-enrollment-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(configurationPath, """
            { "Mate": { "Relay": { "Enabled": true, "ControlPlaneUrl": "https://api.matemcp.com", "DeviceId": null, "AccountEmail": "stale@example.com", "EnrollmentSuppressed": true } } }
            """);

        var credentialStore = new FakeCredentialStore();
        var state = new EnrollmentStateStore(configurationPath);
        var handler = new NativeEnrollmentHandler();
        var options = new TestOptionsMonitor<MateOptions>(new MateOptions
        {
            Relay = new RelayOptions { Enabled = true, ControlPlaneUrl = "https://api.matemcp.com" }
        });
        var service = new NativeEnrollmentService(
            options,
            new TestHttpClientFactory(handler),
            credentialStore,
            state,
            NullLogger<NativeEnrollmentService>.Instance);

        try
        {
            var start = await service.StartAsync(CancellationToken.None);
            options.CurrentValue = new MateOptions { Relay = new RelayOptions { Enabled = true, ControlPlaneUrl = "https://attacker.example" } };
            using (var initialState = JsonDocument.Parse(await File.ReadAllTextAsync(configurationPath)))
                Assert.Equal(JsonValueKind.Null, initialState.RootElement.GetProperty("Mate").GetProperty("Relay").GetProperty("AccountEmail").ValueKind);
            Assert.StartsWith("https://api.matemcp.com/native/authorize#request=", start.AuthorizationUrl, StringComparison.Ordinal);
            Assert.True(service.GetStatus().Pending);
            Assert.NotNull(handler.CallbackUri);
            Assert.Equal("127.0.0.1", handler.CallbackUri!.Host);
            Assert.True(handler.CallbackUri.Port > 0);
            Assert.Equal("/devices/enrollment/callback", handler.CallbackUri.AbsolutePath);
            Assert.NotNull(handler.CodeChallenge);
            Assert.NotNull(handler.State);

            using var wrongOrigin = await PostCallbackAsync(handler.CallbackUri, AuthorizationCode, handler.State!, "https://attacker.example");
            Assert.Equal(HttpStatusCode.BadRequest, wrongOrigin.StatusCode);
            using var malformedCode = await PostCallbackAsync(handler.CallbackUri, "short", handler.State!);
            Assert.Equal(HttpStatusCode.BadRequest, malformedCode.StatusCode);
            using var invalidCallback = await PostCallbackAsync(handler.CallbackUri, AuthorizationCode, "wrong-state");
            Assert.Equal(HttpStatusCode.BadRequest, invalidCallback.StatusCode);
            Assert.Null(credentialStore.AgentId);
            Assert.Equal(0, handler.TokenExchangeCount);

            using var callback = await PostCallbackAsync(handler.CallbackUri, AuthorizationCode, handler.State!);
            Assert.Equal(HttpStatusCode.OK, callback.StatusCode);
            Assert.Contains("MateMCP is connected", await callback.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Equal(1, handler.TokenExchangeCount);
            Assert.Equal("agt_native_test", credentialStore.AgentId);
            Assert.Equal(new string('A', 64), credentialStore.Credential);

            using var saved = JsonDocument.Parse(await File.ReadAllTextAsync(configurationPath));
            var relay = saved.RootElement.GetProperty("Mate").GetProperty("Relay");
            Assert.Equal("agt_native_test", relay.GetProperty("DeviceId").GetString());
            Assert.Equal("member@example.com", relay.GetProperty("AccountEmail").GetString());
            Assert.False(relay.GetProperty("EnrollmentSuppressed").GetBoolean());
        }
        finally
        {
            await service.DisposeAsync();
            File.Delete(configurationPath);
        }
    }

    [Fact]
    public async Task Expired_native_sign_in_stops_its_loopback_callback_listener()
    {
        var configurationPath = Path.Combine(Path.GetTempPath(), $"matemcp-native-expiry-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(configurationPath, """
            { "Mate": { "Relay": { "Enabled": true, "ControlPlaneUrl": "https://api.matemcp.com", "DeviceId": null, "AccountEmail": null, "EnrollmentSuppressed": true } } }
            """);

        var handler = new NativeEnrollmentHandler(TimeSpan.FromSeconds(3));
        var service = new NativeEnrollmentService(
            new TestOptionsMonitor<MateOptions>(new MateOptions
            {
                Relay = new RelayOptions { Enabled = true, ControlPlaneUrl = "https://api.matemcp.com" }
            }),
            new TestHttpClientFactory(handler),
            new FakeCredentialStore(),
            new EnrollmentStateStore(configurationPath),
            NullLogger<NativeEnrollmentService>.Instance);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await Task.Delay(TimeSpan.FromSeconds(4));
            Assert.False(service.GetStatus().Pending);
            Assert.NotNull(handler.CallbackUri);
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                PostCallbackAsync(handler.CallbackUri!, AuthorizationCode, handler.State!));
        }
        finally
        {
            await service.DisposeAsync();
            File.Delete(configurationPath);
        }
    }
    [Fact]
    public async Task Start_rejects_an_untrusted_authorization_origin_or_mismatched_state()
    {
        foreach (var handler in new[]
        {
            new NativeEnrollmentHandler(invalidOrigin: true),
            new NativeEnrollmentHandler(invalidState: true)
        })
        {
            var configurationPath = Path.Combine(Path.GetTempPath(), $"matemcp-native-invalid-{Guid.NewGuid():N}.json");
            await File.WriteAllTextAsync(configurationPath, """
                { "Mate": { "Relay": { "Enabled": true, "ControlPlaneUrl": "https://api.matemcp.com", "DeviceId": null, "AccountEmail": null, "EnrollmentSuppressed": true } } }
                """);
            var service = new NativeEnrollmentService(
                new TestOptionsMonitor<MateOptions>(new MateOptions
                {
                    Relay = new RelayOptions { Enabled = true, ControlPlaneUrl = "https://api.matemcp.com" }
                }),
                new TestHttpClientFactory(handler),
                new FakeCredentialStore(),
                new EnrollmentStateStore(configurationPath),
                NullLogger<NativeEnrollmentService>.Instance);

            try
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => service.StartAsync(CancellationToken.None));
            }
            finally
            {
                await service.DisposeAsync();
                File.Delete(configurationPath);
            }
        }
    }
    [Fact]
    public async Task Cancel_native_sign_in_stops_the_callback_listener_and_suppresses_enrollment()
    {
        var configurationPath = Path.Combine(Path.GetTempPath(), $"matemcp-native-cancel-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(configurationPath, """
            { "Mate": { "Relay": { "Enabled": true, "ControlPlaneUrl": "https://api.matemcp.com", "DeviceId": null, "AccountEmail": null, "EnrollmentSuppressed": true } } }
            """);

        var handler = new NativeEnrollmentHandler();
        var service = new NativeEnrollmentService(
            new TestOptionsMonitor<MateOptions>(new MateOptions
            {
                Relay = new RelayOptions { Enabled = true, ControlPlaneUrl = "https://api.matemcp.com" }
            }),
            new TestHttpClientFactory(handler),
            new FakeCredentialStore(),
            new EnrollmentStateStore(configurationPath),
            NullLogger<NativeEnrollmentService>.Instance);

        try
        {
            await service.StartAsync(CancellationToken.None);
            await service.CancelAsync(CancellationToken.None);
            using (var config = JsonDocument.Parse(await File.ReadAllTextAsync(configurationPath)))
                Assert.True(config.RootElement.GetProperty("Mate").GetProperty("Relay").GetProperty("EnrollmentSuppressed").GetBoolean());
            Assert.NotNull(handler.CallbackUri);
            await Assert.ThrowsAsync<HttpRequestException>(() =>
                PostCallbackAsync(handler.CallbackUri!, AuthorizationCode, handler.State!));
        }
        finally
        {
            await service.DisposeAsync();
            File.Delete(configurationPath);
        }
    }
    private static async Task<HttpResponseMessage> PostCallbackAsync(Uri callbackUri, string code, string state, string origin = "https://api.matemcp.com")
    {
        using var client = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, callbackUri)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = code, ["state"] = state })
        };
        request.Headers.TryAddWithoutValidation("Origin", origin);
        return await client.SendAsync(request);
    }

    private sealed class NativeEnrollmentHandler(TimeSpan? expiresIn = null, bool invalidOrigin = false, bool invalidState = false) : HttpMessageHandler
    {
        private readonly TimeSpan _expiresIn = expiresIn ?? TimeSpan.FromMinutes(8);
        private readonly bool _invalidOrigin = invalidOrigin;
        private readonly bool _invalidState = invalidState;
        public Uri? CallbackUri { get; private set; }
        public string? CodeChallenge { get; private set; }
        public string? State { get; private set; }
        public int TokenExchangeCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("api.matemcp.com", request.RequestUri?.Host);
            if (request.RequestUri?.AbsolutePath == "/api/enrollment/native/start")
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var root = body.RootElement;
                CallbackUri = new Uri(root.GetProperty("callbackUri").GetString()!);
                CodeChallenge = root.GetProperty("codeChallenge").GetString();
                State = root.GetProperty("state").GetString();
                Assert.Equal("127.0.0.1", CallbackUri.Host);
                return Json(new
                {
                    authorizationUrl = $"https://{(_invalidOrigin ? "attacker.example" : "api.matemcp.com")}/native/authorize#request={Base64Url(RandomNumberGenerator.GetBytes(32))}&state={(_invalidState ? new string('B', 43) : State)}",
                    expiresAt = DateTimeOffset.UtcNow.Add(_expiresIn)
                });
            }

            if (request.RequestUri?.AbsolutePath == "/api/enrollment/native/token")
            {
                TokenExchangeCount++;
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var root = body.RootElement;
                var verifier = root.GetProperty("codeVerifier").GetString()!;
                var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
                Assert.Equal(CodeChallenge, challenge);
                Assert.Equal(State, root.GetProperty("state").GetString());
                Assert.Equal(AuthorizationCode, root.GetProperty("code").GetString());
                return Json(new
                {
                    agentId = "agt_native_test",
                    credential = new string('A', 64),
                    relayUrl = "https://relay.matemcp.com",
                    mcpUrl = "https://relay.matemcp.com/mcp/agt_native_test",
                    accountEmail = "member@example.com"
                });
            }

            throw new InvalidOperationException("Unexpected Control Plane request.");
        }

        private static HttpResponseMessage Json<T>(T value)
            => new(HttpStatusCode.OK) { Content = JsonContent.Create(value, options: new JsonSerializerOptions(JsonSerializerDefaults.Web)) };
    }

    private sealed class FakeCredentialStore : IAgentCredentialStore
    {
        public string? AgentId { get; private set; }
        public string? Credential { get; private set; }
        public Task SaveAsync(string agentId, string credential, CancellationToken ct)
        {
            AgentId = agentId;
            Credential = credential;
            return Task.CompletedTask;
        }
        public Task<string?> GetAsync(string agentId, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task DeleteAsync(string agentId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class TestHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class TestOptionsMonitor<T>(T value) : IOptionsMonitor<T> where T : class
    {
        public T CurrentValue { get; set; } = value;
        public T Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
