using System.Security.Cryptography;
using MateMCP.Api.Data;
using Microsoft.AspNetCore.DataProtection;

namespace MateMCP.Api.Security;

// Separate recovery protection from the hash used by Relay authentication.
public sealed class AgentApiKeyProtection(IDataProtectionProvider provider)
{
    private IDataProtector ForKey(Guid deviceId, string keyId) =>
        provider.CreateProtector("MateMCP.AgentApiKeyRecovery.v1")
            .CreateProtector(deviceId.ToString("N"))
            .CreateProtector(keyId);

    public string Protect(Guid deviceId, GeneratedAgentApiKey key) =>
        ForKey(deviceId, key.KeyId).Protect(key.Token);

    public string? Recover(AgentApiKey key)
    {
        if (key.RevokedAt is not null || string.IsNullOrEmpty(key.ProtectedKey))
            return null;

        var token = ForKey(key.AgentDeviceId, key.KeyId).Unprotect(key.ProtectedKey);
        if (!AgentApiKeyCredential.TryGetKeyId(token, out var keyId) ||
            !string.Equals(keyId, key.KeyId, StringComparison.Ordinal) ||
            !AgentApiKeyCredential.Verify(token, key.KeyHash))
            throw new CryptographicException("API-key recovery integrity check failed.");

        return token;
    }
}