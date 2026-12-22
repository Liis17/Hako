using System.Runtime.Versioning;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Hako.Core.Mcp;

/// <summary>
/// JSON-RPC part of MCP. Clients that open with initialize are served by revisions 2025-06-18 and 2025-11-25;
/// requests that carry their version in _meta are served by the stateless revision 2026-07-28.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class McpProtocol(McpTools tools, string version)
{
    private const string Stateless = "2026-07-28";
    private const string LatestWithInitialize = "2025-11-25";
    private static readonly string[] Supported = [Stateless, LatestWithInitialize, "2025-06-18"];
    private const string MetaPrefix = "io.modelcontextprotocol/";
    private const string Instructions = "Controls the Hako Minecraft launcher on this computer: builds (instances), "
        + "their mods, resource packs, worlds and datapacks, game launch and console, new builds, modpacks and backups. "
        + "Installation continues in the background: poll get_instance. Backups do too: poll get_operation.";

    internal static string ToJson(JsonNode node, bool indented = false)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions
               {
                   Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                   Indented = indented
               }))
        {
            node.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    public async Task<McpResponse> HandleAsync(ReadOnlyMemory<byte> body, Func<string, string?> header)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return Error(400, null, -32700, "Parse error");
        }

        using (document)
        {
            var message = document.RootElement;
            if (message.ValueKind != JsonValueKind.Object || Text(message, "jsonrpc") != "2.0")
            {
                return Error(400, null, -32600, "Invalid Request");
            }

            var method = Text(message, "method");
            var hasId = message.TryGetProperty("id", out var id);
            // The server sends no requests, so messages without a method can only be unexpected responses.
            if (method is null) return Error(400, null, -32600, "Invalid Request");
            if (!hasId) return new McpResponse(202);
            if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) return Error(400, null, -32600, "Invalid Request");

            var parameters = message.TryGetProperty("params", out var value) ? value : default;
            if (parameters.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined))
            {
                return Error(400, id, -32602, "params must be an object");
            }

            var meta = Property(parameters, "_meta");
            var headerVersion = header("MCP-Protocol-Version");
            var stateless = method != "initialize"
                && (headerVersion == Stateless || Property(meta, MetaPrefix + "protocolVersion").ValueKind != JsonValueKind.Undefined);
            if (stateless)
            {
                if (ValidateStateless(id, method, parameters, meta, header) is { } failure) return failure;
            }
            else if (method != "initialize" && headerVersion is not null && !Supported.Contains(headerVersion))
            {
                return UnsupportedVersion(id, headerVersion);
            }

            switch (method)
            {
                case "initialize":
                    var requested = Text(parameters, "protocolVersion");
                    return Result(id, new JsonObject
                    {
                        ["protocolVersion"] = requested != Stateless && Supported.Contains(requested) ? requested : LatestWithInitialize,
                        ["capabilities"] = Capabilities(),
                        ["serverInfo"] = ServerInfo(),
                        ["instructions"] = Instructions
                    }, stateless: false);
                case "ping" when !stateless:
                    return Result(id, [], stateless);
                case "server/discover" when stateless:
                    return Result(id, new JsonObject
                    {
                        ["supportedVersions"] = new JsonArray(Supported.Select(item => (JsonNode?)item).ToArray()),
                        ["capabilities"] = Capabilities(),
                        ["instructions"] = Instructions
                    }, stateless, cacheable: true);
                case "tools/list":
                    return Result(id, new JsonObject { ["tools"] = McpTools.Describe() }, stateless, cacheable: true);
                case "tools/call":
                    var name = Text(parameters, "name");
                    var arguments = Property(parameters, "arguments");
                    if (name is null || !McpTools.Exists(name)) return Error(stateless ? 400 : 200, id, -32602, $"Unknown tool: {name}");
                    if (arguments.ValueKind is not (JsonValueKind.Object or JsonValueKind.Undefined))
                    {
                        return Error(stateless ? 400 : 200, id, -32602, "arguments must be an object");
                    }

                    return Result(id, await CallAsync(name, arguments).ConfigureAwait(false), stateless);
                default:
                    return Error(stateless ? 404 : 200, id, -32601, "Method not found");
            }
        }
    }

    private async Task<JsonObject> CallAsync(string name, JsonElement arguments)
    {
        try
        {
            var result = await tools.CallAsync(name, arguments).ConfigureAwait(false);
            return new JsonObject
            {
                ["content"] = TextContent(ToJson(result)),
                ["structuredContent"] = result,
                ["isError"] = false
            };
        }
        catch (Exception exception)
        {
            return new JsonObject { ["content"] = TextContent(tools.DescribeError(exception)), ["isError"] = true };
        }
    }

    private static McpResponse? ValidateStateless(JsonElement id, string method, JsonElement parameters, JsonElement meta,
        Func<string, string?> header)
    {
        var requested = Text(meta, MetaPrefix + "protocolVersion");
        if (requested is null || Property(meta, MetaPrefix + "clientCapabilities").ValueKind != JsonValueKind.Object)
        {
            return Error(400, id, -32602, "_meta must contain protocolVersion and clientCapabilities");
        }

        if (header("MCP-Protocol-Version") != requested) return HeaderMismatch(id, "MCP-Protocol-Version");
        if (requested != Stateless) return UnsupportedVersion(id, requested);
        if (header("Mcp-Method") != method) return HeaderMismatch(id, "Mcp-Method");
        if (method == "tools/call" && DecodeHeader(header("Mcp-Name")) != Text(parameters, "name")) return HeaderMismatch(id, "Mcp-Name");
        return null;
    }

    private static string? DecodeHeader(string? value)
    {
        const string prefix = "=?base64?", suffix = "?=";
        if (value is null || value.Length < prefix.Length + suffix.Length
            || !value.StartsWith(prefix, StringComparison.Ordinal) || !value.EndsWith(suffix, StringComparison.Ordinal))
        {
            return value;
        }

        try { return Encoding.UTF8.GetString(Convert.FromBase64String(value[prefix.Length..^suffix.Length])); }
        catch (FormatException) { return null; }
    }

    private McpResponse Result(JsonElement id, JsonObject result, bool stateless, bool cacheable = false)
    {
        if (stateless)
        {
            result["resultType"] = "complete";
            result["_meta"] = new JsonObject { [MetaPrefix + "serverInfo"] = ServerInfo() };
            if (cacheable)
            {
                result["ttlMs"] = 60 * 60 * 1000;
                result["cacheScope"] = "private";
            }
        }

        return new McpResponse(200, new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.GetRawText()), ["result"] = result });
    }

    private static McpResponse Error(int status, JsonElement? id, int code, string message, JsonObject? data = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (data is not null) error["data"] = data;
        return new McpResponse(status, new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id is { } value ? JsonNode.Parse(value.GetRawText()) : null,
            ["error"] = error
        });
    }

    private static McpResponse HeaderMismatch(JsonElement id, string name) =>
        Error(400, id, -32020, $"Header mismatch: {name} does not match the request body");

    private static McpResponse UnsupportedVersion(JsonElement id, string requested) =>
        Error(400, id, -32022, "Unsupported protocol version", new JsonObject
        {
            ["supported"] = new JsonArray(Supported.Select(item => (JsonNode?)item).ToArray()),
            ["requested"] = requested
        });

    private JsonObject ServerInfo() => new() { ["name"] = "hako", ["title"] = "Hako", ["version"] = version };

    private static JsonObject Capabilities() => new() { ["tools"] = new JsonObject() };

    private static JsonArray TextContent(string text) => new(new JsonObject { ["type"] = "text", ["text"] = text });

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
