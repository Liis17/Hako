using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;

namespace Hako.Core;

internal sealed record CubicleChallenge(string Kind, string PendingToken, string? Email, int ResendAfterSeconds);
internal sealed record CubicleToken(string Value, DateTimeOffset ExpiresAt);
internal sealed record CubicleSession(CubicleToken AccessToken, CubicleToken RefreshToken, string Username, string Uuid, string Device);
internal sealed record CubicleServer(string FullName, string McVersion, string Domain, int Port, CubicleMedia? Media);
internal sealed record CubicleMedia(CubicleIcon? Icon);
internal sealed record CubicleIcon(string? FileUrl);
internal sealed record CubicleCatalog(CubicleServer[]? Servers);

[SupportedOSPlatform("windows")]
internal sealed class CubicleClient(HttpClient http, string directory)
{
    private const string Root = "https://api.cubicle.fooxboy.net/v1/";
    private readonly string _path = Path.Combine(directory, "cubicle-session.dat");
    private readonly SemaphoreSlim _gate = new(1);
    private string _device = Guid.NewGuid().ToString();

    internal Task<CubicleCatalog?> ServersAsync(CancellationToken token) =>
        http.GetFromJsonAsync(Root + "servers?limit=100", HakoJsonContext.Default.CubicleCatalog, token);

    private async Task<JsonElement> Post(string route, Dictionary<string, string> body, string? access, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Root + "auth/" + route);
        request.Headers.Add("x-device-id", _device);
        request.Headers.Add("x-app-name", "Hako");
        if (access != null) request.Headers.Add("x-auth-token", access);
        request.Content = JsonContent.Create(body, HakoJsonContext.Default.DictionaryStringString);
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        if (route == "logout") return default;
        return await response.Content.ReadFromJsonAsync(HakoJsonContext.Default.JsonElement, token);
    }

    internal async Task<CubicleChallenge?> LoginAsync(string username, string password, CancellationToken token)
    {
        var result = await Post("login", new() { ["username"] = username, ["password"] = password }, null, token);
        if (result.TryGetProperty("challenge", out var challenge))
            return challenge.Deserialize(HakoJsonContext.Default.CubicleChallenge) ?? throw new JsonException();
        await SaveLogin(result, token);
        return null;
    }

    internal async Task<int> SendCodeAsync(string pending, string? email, CancellationToken token)
    {
        var result = email == null ? await Post("email/resend", new(), pending, token)
            : await Post("email", new() { ["email"] = email }, pending, token);
        return result.GetProperty("resendAfterSeconds").GetInt32();
    }

    internal async Task ConfirmAsync(string pending, string code, CancellationToken token)
    {
        var result = await Post("email/confirm", new() { ["code"] = code }, pending, token);
        await SaveLogin(result.GetProperty("auth"), token);
    }

    private async Task SaveLogin(JsonElement auth, CancellationToken token)
    {
        var session = ReadTokens(auth);
        var profile = await Post("minecraft-session", new(), session.AccessToken.Value, token);
        var name = profile.GetProperty("username").GetString();
        var uuid = profile.GetProperty("uuid").GetString();
        if (string.IsNullOrWhiteSpace(name) || !Guid.TryParse(uuid, out _)) throw new JsonException();
        await Save(session with { Username = name, Uuid = uuid! }, token);
    }

    private CubicleSession ReadTokens(JsonElement data)
    {
        CubicleToken Read(string key) => data.GetProperty(key).Deserialize(HakoJsonContext.Default.CubicleToken)
            is { Value.Length: > 0 } value ? value : throw new JsonException();
        return new(Read("accessToken"), Read("refreshToken"), "", "", _device);
    }

    private async Task Save(CubicleSession session, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(session, HakoJsonContext.Default.CubicleSession);
        var encrypted = ProtectedData.Protect(bytes, "Hako.Cubicle.v1"u8.ToArray(), DataProtectionScope.CurrentUser);
        await File.WriteAllBytesAsync(_path + ".tmp", encrypted, token);
        File.Move(_path + ".tmp", _path, true);
    }

    internal async Task<string?> ProfileAsync(bool logout = false)
    {
        await _gate.WaitAsync();
        try
        {
            if (!File.Exists(_path)) return null;
            var encrypted = await File.ReadAllBytesAsync(_path);
            var bytes = ProtectedData.Unprotect(encrypted, "Hako.Cubicle.v1"u8.ToArray(), DataProtectionScope.CurrentUser);
            var session = JsonSerializer.Deserialize(bytes, HakoJsonContext.Default.CubicleSession) ?? throw new JsonException();
            _device = session.Device;
            if (session.RefreshToken.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                File.Delete(_path);
                return null;
            }
            if (session.AccessToken.ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(30))
            {
                JsonElement result;
                try
                {
                    result = await Post("refresh", new() { ["refreshToken"] = session.RefreshToken.Value }, null, default);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                {
                    File.Delete(_path);
                    return null;
                }
                session = ReadTokens(result) with { Username = session.Username, Uuid = session.Uuid };
                await Save(session, default);
            }
            if (!logout) return session.Username;
            await Post("logout", new(), session.AccessToken.Value, default);
            return null;
        }
        finally
        {
            try { if (logout) File.Delete(_path); }
            finally { _gate.Release(); }
        }
    }
}
