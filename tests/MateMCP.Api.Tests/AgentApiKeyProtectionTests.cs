using System.Security.Cryptography;
using MateMCP.Api.Data;
using MateMCP.Api.Security;
using Microsoft.AspNetCore.DataProtection;

public sealed class AgentApiKeyProtectionTests
{
    [Fact]
    public void Key_recovery_survives_provider_restart_and_rejects_modified_metadata()
    {
        var directory = Directory.CreateTempSubdirectory("matemcp-key-recovery-");
        try
        {
            AgentApiKeyProtection Open() => new(DataProtectionProvider.Create(
                directory, config => config.SetApplicationName("MateMCP.AgentApiKeyRecovery")));
            var generated = AgentApiKeyCredential.Generate();
            var deviceId = Guid.NewGuid();
            var stored = new AgentApiKey
            {
                AgentDeviceId = deviceId, KeyId = generated.KeyId, KeyHash = generated.KeyHash,
                ProtectedKey = Open().Protect(deviceId, generated)
            };
            Assert.NotEqual(generated.Token, stored.ProtectedKey);
            Assert.Equal(generated.Token, Open().Recover(stored));
            stored.AgentDeviceId = Guid.NewGuid();
            Assert.Throws<CryptographicException>(() => Open().Recover(stored));
            stored.AgentDeviceId = deviceId;
            stored.KeyHash = AgentApiKeyCredential.Generate().KeyHash;
            Assert.Throws<CryptographicException>(() => Open().Recover(stored));
            stored.KeyHash = generated.KeyHash;
            stored.RevokedAt = DateTimeOffset.UtcNow;
            Assert.Null(Open().Recover(stored));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}