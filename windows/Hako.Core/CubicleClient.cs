using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Cubicle.PublicApi;
using Cubicle.Proto.Catalog;
using Cubicle.Proto.Profiles;
using SdkClient = Cubicle.PublicApi.CubicleClient;

namespace Hako.Core;

// Keep the nested token fields and device ID from the 1.16 REST session.
internal sealed record CubicleToken(string Value, DateTimeOffset? ExpiresAt);
internal sealed record CubicleStoredSession(CubicleToken AccessToken, CubicleToken RefreshToken, string Device);

[SupportedOSPlatform("windows")]
internal sealed class CubicleTokenStore(string directory) : ITokenStore
{
    private static readonly byte[] Entropy = "Hako.Cubicle.v1"u8.ToArray();
    private readonly string _path = Path.Combine(directory, "cubicle-session.dat");
    internal string Device { get; private set; } = Guid.NewGuid().ToString();

    private CubicleSession? _session;

    public Task<CubicleSession?> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(_session);

    internal async Task OpenAsync(CancellationToken cancellationToken = default)
    {
        _session = null;
        if (!File.Exists(_path)) return;
        var encrypted = await File.ReadAllBytesAsync(_path, cancellationToken).ConfigureAwait(false);
        var bytes = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
        var saved = JsonSerializer.Deserialize(bytes, HakoJsonContext.Default.CubicleStoredSession);
        if (saved is not { Device.Length: > 0, AccessToken.Value.Length: > 0, RefreshToken.Value.Length: > 0 })
            throw new JsonException();
        Device = saved.Device;
        if (saved.RefreshToken.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            File.Delete(_path);
            return;
        }
        _session = new(saved.AccessToken.Value, saved.RefreshToken.Value, saved.AccessToken.ExpiresAt);
    }

    public async Task SaveAsync(CubicleSession? session, CancellationToken cancellationToken = default)
    {
        if (session == null)
        {
            _session = null;
            File.Delete(_path);
            return;
        }
        Directory.CreateDirectory(directory);
        var saved = new CubicleStoredSession(new(session.AccessToken, session.ExpiresAt), new(session.RefreshToken, null), Device);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(saved, HakoJsonContext.Default.CubicleStoredSession);
        var encrypted = ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser);
        try
        {
            await File.WriteAllBytesAsync(_path + ".tmp", encrypted, cancellationToken).ConfigureAwait(false);
            File.Move(_path + ".tmp", _path, true);
            _session = session;
        }
        finally { File.Delete(_path + ".tmp"); }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class CubicleClient(string directory, string version, Func<Grpc.Core.CallInvoker>? transport = null) : IAsyncDisposable
{
    private readonly CubicleTokenStore _store = new(directory);
    private readonly SemaphoreSlim _gate = new(1);
    private SdkClient? _client;

    private async Task<SdkClient> ClientAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_client != null) return _client;
            // The SDK needs the original device ID before restoring its session.
            await _store.OpenAsync(token);
            return _client = await SdkClient.CreateAsync(new CubicleClientOptions
            {
                AppName = "Hako", AppVersion = version, DeviceId = _store.Device, CallInvokerFactory = transport
            }, _store, token);
        }
        finally { _gate.Release(); }
    }

    internal async Task<IReadOnlyList<Server>> ServersAsync(CancellationToken token)
    {
        using var timeout = Timeout(token);
        return await (await ClientAsync(timeout.Token)).Servers.ListPublicAsync(100, timeout.Token);
    }

    internal async Task<EmailChallenge?> LoginAsync(string username, string password, CancellationToken token)
    {
        using var timeout = Timeout(token);
        var client = await ClientAsync(timeout.Token);
        return (await client.Auth.LoginAsync(username, password, timeout.Token)).Challenge;
    }

    internal async Task<EmailVerificationResult> SendCodeAsync(string? email, CancellationToken token)
    {
        using var timeout = Timeout(token);
        var auth = (await ClientAsync(timeout.Token)).Auth;
        return email == null ? await auth.SendEmailVerificationAsync(timeout.Token)
            : await auth.SetPendingEmailAsync(email, timeout.Token);
    }

    internal async Task ConfirmAsync(string code, CancellationToken token)
    {
        using var timeout = Timeout(token);
        await (await ClientAsync(timeout.Token)).Auth.ConfirmEmailAsync(code, timeout.Token);
    }

    internal async Task<PlayerProfile?> ProfileAsync(bool logout = false, CancellationToken token = default)
    {
        using var timeout = Timeout(token);
        try
        {
            var client = await ClientAsync(timeout.Token);
            if (client.Session == null) return null;
            if (!logout) return await client.Profiles.GetMyAsync(timeout.Token);
            await client.Auth.LogoutAsync(timeout.Token);
            return null;
        }
        catch (CubicleNotLoggedInException) { return null; }
        finally
        {
            if (logout && _client == null) await _store.SaveAsync(null);
        }
    }

    private static CancellationTokenSource Timeout(CancellationToken token)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        return timeout;
    }

    public async ValueTask DisposeAsync()
    {
        if (_client != null) await _client.DisposeAsync();
    }
}
