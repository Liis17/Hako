using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Hako.Core.Mcp;

/// <summary>Keeps the MCP access token in the data folder, encrypted with DPAPI for the current user.</summary>
[SupportedOSPlatform("windows")]
public sealed class McpTokenStore(string directory)
{
    private const int TokenBytes = 32;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Hako.Mcp.v1");
    private readonly string _path = Path.Combine(directory, "mcp-token.dat");

    /// <summary>Returns the saved token or null when none was created yet; an unreadable file throws.</summary>
    public string? Load()
    {
        if (!File.Exists(_path)) return null;
        var token = Encoding.ASCII.GetString(ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.CurrentUser));
        return token.Length >= TokenBytes ? token : throw new CryptographicException("The saved MCP token is invalid.");
    }

    public string Create()
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(TokenBytes))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Directory.CreateDirectory(directory);
        var temporaryPath = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporaryPath,
                ProtectedData.Protect(Encoding.ASCII.GetBytes(token), Entropy, DataProtectionScope.CurrentUser));
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }

        return token;
    }
}
