using System.Data;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MateMCP.Api.Data;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;

public static class NativeEnrollmentEndpoints
{
    private const string NativeFormActionItemKey = "MateMCP.OAuthFormActionSource";
    private static readonly TimeSpan AuthorizationCodeLifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan EnrollmentLifetime = TimeSpan.FromMinutes(10);

    public static void Map(WebApplication app, string publicUrl, string relayUrl)
    {
        app.MapPost("/api/enrollment/native/start", async (
            NativeEnrollmentStart request,
            HttpContext context,
            ControlPlaneDbContext db) =>
        {
            SetNoStore(context);
            if (!TryValidateStart(request, out var callbackUri, out var validationError))
                return Results.BadRequest(new { error = validationError });

            if (!Uri.TryCreate(publicUrl, UriKind.Absolute, out var controlPlaneUri) ||
                !(controlPlaneUri.Scheme == Uri.UriSchemeHttps ||
                  controlPlaneUri.Scheme == Uri.UriSchemeHttp && controlPlaneUri.IsLoopback) ||
                !string.IsNullOrEmpty(controlPlaneUri.UserInfo) ||
                !string.IsNullOrEmpty(controlPlaneUri.Query) ||
                !string.IsNullOrEmpty(controlPlaneUri.Fragment))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            var rawRequestId = Token(32);
            var state = request.State.Trim();
            var userCode = CreateUserCode();
            var rawDeviceCode = Token(32);
            var recoverAgentId = string.IsNullOrWhiteSpace(request.RecoverAgentId) ? null : request.RecoverAgentId.Trim();
            if (recoverAgentId is not null && !IsAgentId(recoverAgentId))
                return Results.BadRequest(new { error = "invalid_agent_id" });
            var now = DateTimeOffset.UtcNow;
            if (db.Database.IsSqlite())
                await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM \"Enrollments\" WHERE \"ExpiresAt\" <= {now}", context.RequestAborted);
            else
                await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM [Enrollments] WHERE [ExpiresAt] <= {now}", context.RequestAborted);

            var enrollment = new EnrollmentSession
            {
                DeviceCodeHash = Hash(rawDeviceCode),
                UserCode = userCode,
                DeviceName = request.Name.Trim(),
                Platform = request.Platform.Trim(),
                RecoverAgentId = recoverAgentId,
                ExpiresAt = now.Add(EnrollmentLifetime),
                NativeRequestHash = Hash(rawRequestId),
                NativeCodeChallenge = request.CodeChallenge.Trim(),
                NativeCallbackUri = callbackUri.AbsoluteUri,
                NativeStateHash = Hash(state)
            };

            db.Enrollments.Add(enrollment);
            await db.SaveChangesAsync(context.RequestAborted);

            var authorizationUrl = $"{publicUrl.TrimEnd('/')}/native/authorize#request={rawRequestId}&state={state}";
            return Results.Ok(new NativeEnrollmentStartResult(authorizationUrl, enrollment.ExpiresAt));
        });

        app.MapGet("/native/authorize", (HttpContext context) =>
        {
            SetNoStore(context);
            context.Items[NativeFormActionItemKey] = "http://127.0.0.1:*";
            return Results.Content(AuthorizationPage, "text/html; charset=utf-8");
        });

        app.MapGet("/api/enrollment/native/csrf", (HttpContext context, IAntiforgery antiforgery) =>
        {
            SetNoStore(context);
            var tokens = antiforgery.GetAndStoreTokens(context);
            return Results.Ok(new { requestToken = tokens.RequestToken });
        });

        app.MapPost("/api/enrollment/native/preview", async (
            NativeEnrollmentAuthorizationRequest request,
            HttpContext context,
            ControlPlaneDbContext db,
            IAntiforgery antiforgery) =>
        {
            SetNoStore(context);
            var browserValidationError = await ValidateBrowserRequestAsync(context, antiforgery, publicUrl);
            if (browserValidationError is not null)
                return Results.BadRequest(new { error = browserValidationError });
            if (context.User.Identity?.IsAuthenticated != true)
                return Results.Unauthorized();
            if (!TryReadRequest(request, out var requestHash, out var stateHash))
                return Results.BadRequest(new { error = "invalid_request" });

            var now = DateTimeOffset.UtcNow;
            var enrollment = await db.Enrollments.AsNoTracking().SingleOrDefaultAsync(x =>
                x.NativeRequestHash == requestHash && x.NativeAuthorizationCodeHash == null &&
                x.ApprovedByUserId == null && !x.Consumed, context.RequestAborted);
            if (enrollment is null || enrollment.ExpiresAt <= now || !SecretEquals(stateHash, enrollment.NativeStateHash))
                return Results.BadRequest(new { error = "enrollment_expired_or_invalid" });

            var userId = UserId(context.User);
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId && !x.IsDisabled, context.RequestAborted);
            if (user is null) return Results.Unauthorized();

            var recoverAgentId = enrollment.RecoverAgentId;
            if (recoverAgentId is not null && !await db.Agents.AnyAsync(x =>
                    x.PublicId == recoverAgentId && x.OwnerId == userId && !x.IsRevoked, context.RequestAborted))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            return Results.Ok(new NativeEnrollmentPreview(enrollment.DeviceName, user.Email, enrollment.ExpiresAt));
        });

        app.MapPost("/api/enrollment/native/authorize", async (
            NativeEnrollmentAuthorizationRequest request,
            HttpContext context,
            ControlPlaneDbContext db,
            IAntiforgery antiforgery) =>
        {
            SetNoStore(context);
            var browserValidationError = await ValidateBrowserRequestAsync(context, antiforgery, publicUrl);
            if (browserValidationError is not null)
                return Results.BadRequest(new { error = browserValidationError });
            if (context.User.Identity?.IsAuthenticated != true)
                return Results.Unauthorized();
            if (!TryReadRequest(request, out var requestHash, out var stateHash))
                return Results.BadRequest(new { error = "invalid_request" });

            var userId = UserId(context.User);
            var now = DateTimeOffset.UtcNow;
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, context.RequestAborted);
            var enrollment = await db.Enrollments.AsNoTracking().SingleOrDefaultAsync(x =>
                x.NativeRequestHash == requestHash && x.NativeAuthorizationCodeHash == null &&
                x.ApprovedByUserId == null && !x.Consumed, context.RequestAborted);
            if (enrollment is null || enrollment.ExpiresAt <= now || !SecretEquals(stateHash, enrollment.NativeStateHash))
                return Results.BadRequest(new { error = "enrollment_expired_or_invalid" });

            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId && !x.IsDisabled, context.RequestAborted);
            if (user is null) return Results.Unauthorized();

            var recoverAgentId = enrollment.RecoverAgentId;
            if (recoverAgentId is not null && !await db.Agents.AnyAsync(x =>
                    x.PublicId == recoverAgentId && x.OwnerId == userId && !x.IsRevoked, context.RequestAborted))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            var code = Token(32);
            var codeExpiresAt = now.Add(AuthorizationCodeLifetime);
            var updated = await db.Enrollments
                .Where(x => x.Id == enrollment.Id && x.NativeAuthorizationCodeHash == null &&
                            x.ApprovedByUserId == null && !x.Consumed)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.ApprovedByUserId, userId)
                    .SetProperty(x => x.NativeAuthorizationCodeHash, Hash(code))
                    .SetProperty(x => x.NativeAuthorizationCodeExpiresAt, codeExpiresAt), context.RequestAborted);
            if (updated != 1)
                return Results.Conflict(new { error = "authorization_request_already_used" });

            await transaction.CommitAsync(context.RequestAborted);
            return Results.Ok(new NativeEnrollmentAuthorizationResult(
                enrollment.NativeCallbackUri!, code, request.State.Trim(), enrollment.DeviceName, user.Email));
        });

        app.MapPost("/api/enrollment/native/token", async (
            NativeEnrollmentTokenRequest request,
            HttpContext context,
            ControlPlaneDbContext db) =>
        {
            SetNoStore(context);
            if (!TryValidateTokenRequest(request, out var codeHash, out var codeChallenge, out var stateHash))
                return Results.BadRequest(new { error = "invalid_grant" });

            var now = DateTimeOffset.UtcNow;
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, context.RequestAborted);
            var enrollment = await db.Enrollments.AsNoTracking().SingleOrDefaultAsync(x =>
                x.NativeAuthorizationCodeHash == codeHash && x.ApprovedByUserId != null && !x.Consumed, context.RequestAborted);
            if (enrollment is null || enrollment.NativeAuthorizationCodeExpiresAt is null ||
                enrollment.NativeAuthorizationCodeExpiresAt <= now || enrollment.ExpiresAt <= now ||
                !SecretEquals(codeChallenge, enrollment.NativeCodeChallenge) ||
                !SecretEquals(stateHash, enrollment.NativeStateHash))
                return Results.BadRequest(new { error = "invalid_grant" });

            var ownerId = enrollment.ApprovedByUserId!.Value;
            var owner = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == ownerId && !x.IsDisabled, context.RequestAborted);
            if (owner is null) return Results.StatusCode(StatusCodes.Status403Forbidden);

            var consumed = await db.Enrollments
                .Where(x => x.Id == enrollment.Id && x.NativeAuthorizationCodeHash == codeHash &&
                            !x.Consumed)
                .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.Consumed, true), context.RequestAborted);
            if (consumed != 1)
                return Results.BadRequest(new { error = "invalid_grant" });

            var platform = enrollment.Platform;
            var recoverAgentId = enrollment.RecoverAgentId;
            var credential = Token(48);
            AgentDevice agent;
            if (recoverAgentId is not null)
            {
                agent = await db.Agents.SingleOrDefaultAsync(x =>
                    x.PublicId == recoverAgentId && x.OwnerId == ownerId && !x.IsRevoked, context.RequestAborted)
                    ?? throw new InvalidOperationException("Approved recovery target is no longer available.");
                agent.CredentialHash = Hash(credential);
                agent.Name = enrollment.DeviceName;
                agent.Platform = platform;
                db.AuditEvents.Add(new AuditEvent
                {
                    UserId = ownerId,
                    AgentDeviceId = agent.Id,
                    EventType = "agent.credential_rotated",
                    Detail = agent.Name
                });
            }
            else
            {
                agent = new AgentDevice
                {
                    PublicId = "agt_" + Token(18),
                    OwnerId = ownerId,
                    Name = enrollment.DeviceName,
                    Platform = platform,
                    CredentialHash = Hash(credential)
                };
                db.Agents.Add(agent);
                db.AuditEvents.Add(new AuditEvent
                {
                    UserId = ownerId,
                    AgentDeviceId = agent.Id,
                    EventType = "agent.enrolled",
                    Detail = agent.Name
                });
            }

            await db.SaveChangesAsync(context.RequestAborted);
            await transaction.CommitAsync(context.RequestAborted);
            return Results.Ok(new NativeEnrollmentTokenResult(
                agent.PublicId, credential, relayUrl, $"{relayUrl.TrimEnd('/')}/mcp/{agent.PublicId}", owner.Email));
        });
    }

    private static async Task<string?> ValidateBrowserRequestAsync(
        HttpContext context,
        IAntiforgery antiforgery,
        string publicUrl)
    {
        var expectedOrigin = new Uri(publicUrl).GetLeftPart(UriPartial.Authority);
        if (!string.Equals(context.Request.Headers.Origin.ToString(), expectedOrigin, StringComparison.OrdinalIgnoreCase))
            return "origin_mismatch";
        try
        {
            await antiforgery.ValidateRequestAsync(context);
            return null;
        }
        catch (AntiforgeryValidationException)
        {
            return "csrf_failed";
        }
    }
    private static bool TryValidateStart(NativeEnrollmentStart request, out Uri callbackUri, out string error)
    {
        callbackUri = null!;
        error = "invalid_enrollment_request";
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 120 ||
            request.Name.Any(char.IsControl) || string.IsNullOrWhiteSpace(request.Platform) || request.Platform.Trim().Length > 80 ||
            request.Platform.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(request.CallbackUri) || request.CallbackUri.Length > 256)
            return false;
        if (!Uri.TryCreate(request.CallbackUri, UriKind.Absolute, out var parsedCallback) || parsedCallback is null ||
            parsedCallback.Scheme != Uri.UriSchemeHttp ||
            !IPAddress.TryParse(parsedCallback.Host, out var callbackAddress) ||
            !callbackAddress.Equals(IPAddress.Loopback) ||
            parsedCallback.Port is < 1 or > 65535 ||
            parsedCallback.AbsolutePath != "/devices/enrollment/callback" ||
            !string.IsNullOrEmpty(parsedCallback.Query) || !string.IsNullOrEmpty(parsedCallback.Fragment) ||
            !string.IsNullOrEmpty(parsedCallback.UserInfo))
            return false;
        callbackUri = parsedCallback;
        if (!IsBase64Url(request.CodeChallenge, 43, 43) || !IsBase64Url(request.State, 43, 43))
            return false;
        if (!string.IsNullOrWhiteSpace(request.RecoverAgentId) && !IsAgentId(request.RecoverAgentId.Trim()))
            return false;
        return true;
    }

    private static bool TryReadRequest(
        NativeEnrollmentAuthorizationRequest request,
        out string requestHash,
        out string stateHash)
    {
        requestHash = string.Empty;
        stateHash = string.Empty;
        if (!IsBase64Url(request.RequestId, 43, 43) || !IsBase64Url(request.State, 43, 43))
            return false;
        requestHash = Hash(request.RequestId);
        stateHash = Hash(request.State);
        return true;
    }

    private static bool TryValidateTokenRequest(
        NativeEnrollmentTokenRequest request,
        out string codeHash,
        out string codeChallenge,
        out string stateHash)
    {
        codeHash = string.Empty;
        codeChallenge = string.Empty;
        stateHash = string.Empty;
        if (!IsBase64Url(request.Code, 43, 43) || !IsBase64Url(request.CodeVerifier, 43, 128) ||
            !IsBase64Url(request.State, 43, 43))
            return false;

        codeHash = Hash(request.Code);
        codeChallenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(request.CodeVerifier)));
        stateHash = Hash(request.State);
        return true;
    }

    private static bool IsBase64Url(string? value, int minimumLength, int maximumLength)
        => !string.IsNullOrEmpty(value) && value.Length >= minimumLength && value.Length <= maximumLength &&
           value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static void SetNoStore(HttpContext context)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
        context.Items["MateMCP.ReferrerPolicy"] = "no-referrer";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private static string Token(int bytes) => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(bytes));
    private static string Base64Url(byte[] bytes) => Base64UrlEncoder.Encode(bytes);
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool SecretEquals(string a, string? b)
    {
        if (string.IsNullOrEmpty(b)) return false;
        var left = Encoding.UTF8.GetBytes(a);
        var right = Encoding.UTF8.GetBytes(b);
        return left.Length == right.Length && CryptographicOperations.FixedTimeEquals(left, right);
    }

    private static Guid UserId(ClaimsPrincipal principal)
        => Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
            ? id
            : throw new InvalidOperationException("Authenticated user identifier is invalid.");

    private static bool IsAgentId(string value)
        => value.StartsWith("agt_", StringComparison.Ordinal) && value.Length is > 4 and <= 64 &&
           value[4..].All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static string CreateUserCode()
    {
        const string characters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var bytes = RandomNumberGenerator.GetBytes(8);
        return string.Concat(bytes.Select((value, index) => characters[value % characters.Length] + (index == 3 ? "-" : string.Empty)));
    }


    private const string AuthorizationPage = """
        <!doctype html>
        <html lang="en">
        <head>
          <meta charset="utf-8">
          <meta name="viewport" content="width=device-width, initial-scale=1">
          <meta name="referrer" content="no-referrer">
          <title>Connect MateMCP Desktop</title>
          <link rel="stylesheet" href="/portal/portal.css?v=336-2">
          <script src="/portal/native-authorization.js" defer></script>
        </head>
        <body class="auth-page">
          <main class="auth-main">
            <section class="auth-card" aria-labelledby="native-title">
              <div class="auth-brand">MateMCP</div>
              <div class="auth-heading">
                <span class="eyebrow">Desktop sign-in</span>
                <h1 id="native-title">Connect this computer</h1>
                <p id="native-message" role="status">Checking your sign-in and the device request…</p>
              </div>
              <div id="native-details" class="form-card" hidden>
                <div class="form-field"><span class="field-label">MateMCP account</span><strong id="native-account"></strong></div>
                <div class="form-field"><span class="field-label">Computer</span><strong id="native-device"></strong></div>
                <p class="field-hint">MateMCP will connect this computer to the account above. The connection is limited to this device and can be revoked from your account.</p>
                <button id="native-continue" class="button button-primary" type="button">Connect this computer</button>
                <button id="native-switch" class="button button-ghost" type="button">Use a different account</button>
              </div>
              <p id="native-error" class="auth-error" role="alert" hidden></p>
              <p class="auth-footnote">You can close this page and retry sign-in from MateMCP Companion at any time.</p>
            </section>
          </main>
        </body>
        </html>
        """;
}

public sealed record NativeEnrollmentStart(
    string Name,
    string Platform,
    string CallbackUri,
    string CodeChallenge,
    string State,
    string? RecoverAgentId = null);

public sealed record NativeEnrollmentAuthorizationRequest(string RequestId, string State);
public sealed record NativeEnrollmentTokenRequest(string Code, string CodeVerifier, string State);
public sealed record NativeEnrollmentStartResult(string AuthorizationUrl, DateTimeOffset ExpiresAt);
public sealed record NativeEnrollmentPreview(string DeviceName, string AccountEmail, DateTimeOffset ExpiresAt);
public sealed record NativeEnrollmentAuthorizationResult(string CallbackUri, string Code, string State, string DeviceName, string AccountEmail);
public sealed record NativeEnrollmentTokenResult(string AgentId, string Credential, string RelayUrl, string McpUrl, string AccountEmail);
