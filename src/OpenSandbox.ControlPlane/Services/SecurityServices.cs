using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace OpenSandbox.ControlPlane.Services;

public sealed class SecretProtectionService(IDataProtectionProvider provider)
{
    private readonly IDataProtector _nodeTokenProtector = provider.CreateProtector("OpenSandbox.ControlPlane.NodeToken.v1");
    private readonly IDataProtector _secretParamsProtector = provider.CreateProtector("OpenSandbox.ControlPlane.TemplateSecrets.v1");

    public string ProtectNodeToken(string plainToken) => _nodeTokenProtector.Protect(plainToken);

    public string UnprotectNodeToken(string cipherText) => _nodeTokenProtector.Unprotect(cipherText);

    public string ProtectSecrets(string plainJson) => _secretParamsProtector.Protect(plainJson);

    public string UnprotectSecrets(string cipherText) => _secretParamsProtector.Unprotect(cipherText);
}

public static class ApiKeyHelper
{
    public static (string RawKey, string Prefix, string Hash) GenerateKey(string scopeTag)
    {
        var prefix = $"osp_{scopeTag}_{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}";
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var rawKey = $"{prefix}_{secret}";
        return (rawKey, prefix, ComputeHash(rawKey));
    }

    public static string ExtractPrefix(string rawKey)
    {
        var trimmed = rawKey.Trim();
        return trimmed.Length <= 16 ? trimmed : trimmed[..16];
    }

    public static string ComputeHash(string rawKey)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(rawKey.Trim()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static bool FixedTimeEqualsHash(string hashA, string hashB)
    {
        if (hashA.Length != hashB.Length)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(hashA),
            Encoding.ASCII.GetBytes(hashB));
    }
}
