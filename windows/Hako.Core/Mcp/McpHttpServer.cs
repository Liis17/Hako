using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Hako.Core.Mcp;

/// <summary>
/// Streamable HTTP endpoint without sessions and SSE. HttpListener needs no administrator rights for a loopback
/// address: HTTP.sys binds only 127.0.0.1 and itself rejects requests with another Host header.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class McpHttpServer : IDisposable
{
    internal const int MaximumRequestBytes = 1024 * 1024;
    private readonly HttpListener _listener = new() { IgnoreWriteExceptions = true };
    private readonly McpProtocol _protocol;
    private volatile byte[] _tokenHash;
    private readonly string _host;

    private McpHttpServer(McpProtocol protocol, string token, int port)
    {
        _protocol = protocol;
        _tokenHash = Hash(token);
        _host = $"127.0.0.1:{port}";
        _listener.Prefixes.Add($"http://{_host}/");
    }

    public static McpHttpServer Start(McpProtocol protocol, string token, int port)
    {
        var server = new McpHttpServer(protocol, token, port);
        try
        {
            server._listener.Start();
        }
        catch
        {
            server.Dispose();
            throw;
        }

        _ = Task.Run(server.AcceptAsync);
        return server;
    }

    public void ReplaceToken(string token) => _tokenHash = Hash(token);

    public void Dispose() => _listener.Close();

    private async Task AcceptAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                // Closing the listener ends the loop; a connection dropped by its client does not.
                continue;
            }

            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        try
        {
            var response = await RespondAsync(context.Request, context.Response).ConfigureAwait(false);
            context.Response.StatusCode = response.Status;
            context.Response.Headers["Cache-Control"] = "no-store";
            if (response.Body is null)
            {
                context.Response.ContentLength64 = 0;
            }
            else
            {
                var body = Encoding.UTF8.GetBytes(McpProtocol.ToJson(response.Body));
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body).ConfigureAwait(false);
            }

            context.Response.Close();
        }
        catch (Exception)
        {
            // The client left or the server was switched off while answering.
            try { context.Response.Abort(); } catch (Exception) { }
        }
    }

    private async Task<McpResponse> RespondAsync(HttpListenerRequest request, HttpListenerResponse response)
    {
        if (!string.Equals(request.UserHostName, _host, StringComparison.OrdinalIgnoreCase)
            || request.Headers["Origin"] is { } origin && origin != $"http://{_host}")
        {
            return new McpResponse(403);
        }

        if (!IsAuthorized(request.Headers["Authorization"]))
        {
            response.Headers["WWW-Authenticate"] = "Bearer";
            return new McpResponse(401);
        }

        if (request.Url?.AbsolutePath != "/mcp") return new McpResponse(404);
        if (request.HttpMethod != "POST")
        {
            response.Headers["Allow"] = "POST";
            return new McpResponse(405);
        }

        if (request.ContentType?.Split(';')[0].Trim().Equals("application/json", StringComparison.OrdinalIgnoreCase) != true)
        {
            return new McpResponse(415);
        }

        if (await ReadBodyAsync(request).ConfigureAwait(false) is not { } body) return new McpResponse(413);
        return await _protocol.HandleAsync(body, name => request.Headers[name]).ConfigureAwait(false);
    }

    private static async Task<ReadOnlyMemory<byte>?> ReadBodyAsync(HttpListenerRequest request)
    {
        if (request.ContentLength64 > MaximumRequestBytes) return null;
        using var body = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (await request.InputStream.ReadAsync(buffer).ConfigureAwait(false) is > 0 and var read)
        {
            if (body.Length + read > MaximumRequestBytes) return null;
            body.Write(buffer, 0, read);
        }

        return body.GetBuffer().AsMemory(0, (int)body.Length);
    }

    private bool IsAuthorized(string? header) => header is not null
        && header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        && CryptographicOperations.FixedTimeEquals(Hash(header["Bearer ".Length..].Trim()), _tokenHash);

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}

/// <summary>An HTTP status with an optional JSON-RPC body.</summary>
internal sealed record McpResponse(int Status, JsonObject? Body = null);
