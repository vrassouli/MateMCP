using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace MateMCP.Api.Security;

public sealed record GeneratedAgentApiKey(string KeyId, string Token, string KeyHash);

public static class AgentApiKeyCredential
{
    private const string Prefix = "mmcp_";
    private const int KeyIdLength = 32;
    private const int SecretLength = 43;
    private const int TokenLength = 5 + KeyIdLength + 1 + SecretLength;

    public static GeneratedAgentApiKey Generate()
    {
        // The token contains 256 bits of cryptographic randomness, so a fast one-way hash is appropriate.
        var keyId = Guid.NewGuid().ToString("N");
        var secret = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var token = $"{Prefix}{keyId}.{secret}";
        return new GeneratedAgentApiKey(keyId, token, Hash(token));
    }

    public static bool TryGetKeyId(string? token, out string keyId)
    {
        keyId = string.Empty;
        if (string.IsNullOrWhiteSpace(token) || token.Length != TokenLength ||
            !token.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        var separator = 5 + KeyIdLength;
        if (token[separator] != '.')
            return false;

        var candidateId = token.AsSpan(5, KeyIdLength);
        if (!Guid.TryParseExact(candidateId, "N", out _))
            return false;

        var secret = token[(separator + 1)..];
        try
        {
            var decoded = WebEncoders.Base64UrlDecode(secret);
            if (decoded.Length != 32 ||
                !string.Equals(WebEncoders.Base64UrlEncode(decoded), secret, StringComparison.Ordinal))
                return false;
        }
        catch (FormatException)
        {
            return false;
        }

        keyId = candidateId.ToString();
        return true;
    }

    public static bool Verify(string token, string storedHash)
    {
        byte[] expected;
        try
        {
            expected = Convert.FromHexString(storedHash);
        }
        catch (FormatException)
        {
            return false;
        }

        var supplied = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return expected.Length == supplied.Length &&
               CryptographicOperations.FixedTimeEquals(expected, supplied);
    }

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
