using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Hako.Core.Mcp;

/// <summary>Switches the MCP server on and off and describes its state for the settings page.</summary>
[SupportedOSPlatform("windows")]
public sealed class McpService : IAsyncDisposable
{
    public const int DefaultPort = 47821;
    private readonly UserSettingsService _settings;
    private readonly McpTokenStore _tokens;
    private readonly McpTools _tools;
    private readonly string _version;
    private readonly int _port;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private McpHttpServer? _server;
    private bool _disposed;

    public McpService(UserSettingsService settings, McpTokenStore tokens, McpTools tools, string version, int port = DefaultPort)
    {
        _settings = settings;
        _tokens = tokens;
        _tools = tools;
        _version = version;
        _port = port;
    }

    /// <summary>Raised on the thread that changed the state.</summary>
    public event EventHandler? Changed;

    public bool Enabled => _settings.Current.McpEnabled == true;
    public bool Running => Volatile.Read(ref _server) is not null;
    public string? ErrorResourceKey { get; private set; }
    public string Endpoint => $"http://127.0.0.1:{_port}/mcp";

    /// <summary>Starts the server when it was enabled earlier.</summary>
    public Task StartAsync() => RunAsync(() =>
    {
        if (Enabled && !Running) StartServer();
        return Task.CompletedTask;
    });

    public Task SetEnabledAsync(bool enabled) => RunAsync(async () =>
    {
        try
        {
            await _settings.SetMcpEnabledAsync(enabled).ConfigureAwait(false);
        }
        catch (Exception)
        {
            ErrorResourceKey = "McpErrorSettings";
            return;
        }

        ErrorResourceKey = null;
        StopServer();
        if (enabled) StartServer();
    });

    /// <summary>Replaces the token; clients with the previous one are rejected from the next request.</summary>
    public Task RenewTokenAsync() => RunAsync(() =>
    {
        string token;
        try
        {
            token = _tokens.Create();
        }
        catch (Exception exception) when (IsTokenFailure(exception))
        {
            ErrorResourceKey = "McpErrorToken";
            return Task.CompletedTask;
        }

        ErrorResourceKey = null;
        if (_server is { } server) server.ReplaceToken(token);
        else if (Enabled) StartServer();
        return Task.CompletedTask;
    });

    /// <summary>Client configuration with the token, or null when the token cannot be read.</summary>
    public string? CreateClientConfiguration()
    {
        string? token;
        try { token = _tokens.Load(); }
        catch (Exception exception) when (IsTokenFailure(exception)) { return null; }
        return token is null ? null : McpProtocol.ToJson(new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                ["hako"] = new JsonObject
                {
                    ["type"] = "http",
                    ["url"] = Endpoint,
                    ["headers"] = new JsonObject { ["Authorization"] = "Bearer " + token }
                }
            }
        }, indented: true);
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            StopServer();
        }
        finally { _gate.Release(); }

        await _tools.DisposeAsync().ConfigureAwait(false);
    }

    private async Task RunAsync(Func<Task> change)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            await change().ConfigureAwait(false);
        }
        finally { _gate.Release(); }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void StartServer()
    {
        try
        {
            var token = _tokens.Load() ?? _tokens.Create();
            Volatile.Write(ref _server, McpHttpServer.Start(new McpProtocol(_tools, _version), token, _port));
        }
        catch (HttpListenerException exception)
        {
            // ERROR_SHARING_VIOLATION: another program owns the port. ERROR_ALREADY_EXISTS: another HTTP.sys listener does.
            ErrorResourceKey = exception.ErrorCode is 32 or 183 ? "McpErrorPortInUse" : "McpErrorStart";
        }
        catch (Exception exception) when (IsTokenFailure(exception))
        {
            ErrorResourceKey = "McpErrorToken";
        }
    }

    private void StopServer()
    {
        _server?.Dispose();
        Volatile.Write(ref _server, null);
    }

    private static bool IsTokenFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or CryptographicException;
}
