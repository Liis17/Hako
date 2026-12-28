import Foundation

typealias MCPObject = [String: Any]

struct MCPFailure: LocalizedError {
    let message: String
    init(_ message: String) { self.message = message }
    var errorDescription: String? { message }
}

@MainActor struct MCPTool {
    let name: String
    let description: String
    let required: [String]
    let optional: [String]
    let writes: Bool

    init(_ name: String, _ description: String, _ required: [String] = [], _ optional: [String] = [], writes: Bool = false) {
        self.name = name
        self.description = description
        self.required = required
        self.optional = optional
        self.writes = writes
    }

    static let all = [
        MCPTool("list_instances", "List installed and queued Minecraft instances."),
        MCPTool("get_instance", "Get effective settings, progress and errors.", ["instance_id"]),
        MCPTool("list_mods", "List local mods.", ["instance_id"]),
        MCPTool("list_resource_packs", "List resource or legacy texture packs.", ["instance_id"]),
        MCPTool("list_worlds", "List saved worlds and their datapacks.", ["instance_id"]),
        MCPTool("launch_instance", "Start Minecraft and wait for process startup.", ["instance_id"], writes: true),
        MCPTool("read_game_console", "Read the launch log by byte offset or tail. Default 65536 bytes.", ["instance_id"], ["offset", "max_bytes"]),
        MCPTool("list_minecraft_versions", "List Mojang releases, optionally including snapshots.", [], ["include_snapshots"]),
        MCPTool("list_fabric_loaders", "List Fabric loaders for Minecraft.", ["minecraft_version"]),
        MCPTool("list_loaders", "List loader versions for Minecraft.", ["minecraft_version", "loader"]),
        MCPTool("create_instance", "Queue a Vanilla, Fabric, Forge, NeoForge or Quilt instance.", ["name", "minecraft_version", "loader"], ["loader_version"], writes: true),
        MCPTool("search_modpacks", "Search compatible Modrinth modpacks.", ["query"], ["limit", "offset"]),
        MCPTool("list_modpack_versions", "List compatible Modrinth versions.", ["project_id"]),
        MCPTool("install_modpack", "Prepare and queue a new instance from Modrinth.", ["project_id"], ["version_id", "name"], writes: true),
        MCPTool("backup_instance", "Archive the instance in an existing absolute directory.", ["instance_id", "destination_directory"], writes: true),
        MCPTool("backup_world", "Archive a world by folder name in an existing absolute directory.", ["instance_id", "world_id", "destination_directory"], writes: true),
        MCPTool("get_operation", "Poll an archive operation.", ["operation_id"])
    ]

    private func range(_ key: String) -> ClosedRange<Int>? {
        switch key {
        case "limit": 1...100
        case "max_bytes": 1...262144
        case "offset": 0...(name == "search_modpacks" ? Int(Int32.max) : Int.max)
        default: nil
        }
    }

    private var allowedLoaders: [String] {
        ModLoader.allCases.filter { name != "list_loaders" || $0 != .vanilla }.map(\.rawValue)
    }

    var schema: MCPObject {
        var properties = MCPObject()
        for key in required + optional {
            if let range = range(key) {
                properties[key] = ["type": "integer", "minimum": range.lowerBound, "maximum": range.upperBound] as MCPObject
            } else if key == "loader" {
                properties[key] = ["type": "string", "enum": allowedLoaders] as MCPObject
            } else { properties[key] = ["type": key == "include_snapshots" ? "boolean" : "string"] }
        }
        return ["name": name, "description": description,
                "inputSchema": ["type": "object", "properties": properties, "required": required, "additionalProperties": false] as MCPObject,
                "annotations": ["readOnlyHint": !writes, "destructiveHint": false]]
    }

    func validate(_ args: MCPObject) throws {
        for key in required where args[key] == nil { throw MCPFailure("Missing \(key)") }
        for (key, value) in args {
            let bad = MCPFailure("Invalid \(key)")
            guard required.contains(key) || optional.contains(key) else { throw bad }
            if let bounds = range(key) {
                guard CFGetTypeID(value as CFTypeRef) != CFBooleanGetTypeID(),
                      let n = value as? Int, bounds.contains(n) else { throw bad }
            } else if key == "include_snapshots" {
                guard CFGetTypeID(value as CFTypeRef) == CFBooleanGetTypeID() else { throw bad }
            } else {
                guard let s = value as? String, !s.contains("\0"), s.utf8.count <= 4096,
                      !s.isEmpty || key == "query" else { throw bad }
                if key == "loader", !allowedLoaders.contains(s) { throw bad }
                if ["minecraft_version", "project_id"].contains(key),
                   s.contains("/") || s.contains("\\") || s == "." || s == ".." { throw bad }
            }
        }
    }
}

@MainActor enum MCPProtocol {
    static let versions = ["2026-07-28", "2025-11-25", "2025-06-18"]

    static func respond(_ data: Data, headers: [String: String],
                        call: (String, MCPObject) async throws -> MCPObject) async -> (Int, Data) {
        var id: Any = NSNull()
        func response(_ key: String, _ value: MCPObject, _ status: Int = 200) -> (Int, Data) {
            let body: MCPObject = ["jsonrpc": "2.0", "id": id, key: value]
            guard let encoded = try? JSONSerialization.data(withJSONObject: body) else { return (500, Data()) }
            return (status, encoded)
        }
        func error(_ code: Int, _ message: String, _ status: Int = 200) -> (Int, Data) {
            var details: MCPObject = ["code": code, "message": message]
            if code == -32022, let requested = headers["mcp-protocol-version"] {
                details["data"] = ["supported": versions, "requested": requested] as MCPObject
            }
            return response("error", details, status)
        }
        guard let raw = try? JSONSerialization.jsonObject(with: data, options: .fragmentsAllowed) else {
            return error(-32700, "Parse error", 400)
        }
        guard let body = raw as? MCPObject, body["jsonrpc"] as? String == "2.0",
              let method = body["method"] as? String else { return error(-32600, "Invalid request", 400) }
        guard let requestID = body["id"] else { return (202, Data()) }
        guard requestID is String || (requestID is Int && CFGetTypeID(requestID as CFTypeRef) != CFBooleanGetTypeID())
        else { return error(-32600, "Invalid id", 400) }
        id = requestID
        guard let params = (body["params"] ?? MCPObject()) as? MCPObject else { return error(-32602, "Invalid params") }
        let version = headers["mcp-protocol-version"]
        let meta = params["_meta"] as? MCPObject
        let requested = meta?["io.modelcontextprotocol/protocolVersion"] as? String
        let modern = version == versions.first || requested != nil || method == "server/discover"
        if let version, !versions.contains(version) { return error(-32022, "Unsupported protocol version", 400) }
        if modern {
            guard version == versions.first, requested == version, headers["mcp-method"] == method,
                  method != "tools/call" || headers["mcp-name"] == params["name"] as? String
            else { return error(-32020, "Header mismatch", 400) }
        }
        let info = ["name": "Hako", "version": Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String ?? "dev"]
        var result: MCPObject = [:]
        if modern {
            result["resultType"] = "complete"
            result["_meta"] = ["io.modelcontextprotocol/serverInfo": info]
        }
        switch method {
        case "initialize" where !modern:
            result["protocolVersion"] = params["protocolVersion"] as? String == versions.last ? versions[2] : versions[1]
            result["serverInfo"] = info
            result["capabilities"] = ["tools": MCPObject()]
        case "server/discover":
            result["supportedVersions"] = versions
            result["capabilities"] = ["tools": MCPObject()]
        case "ping": break
        case "tools/list": result["tools"] = MCPTool.all.map(\.schema)
        case "tools/call":
            guard let name = params["name"] as? String, let tool = MCPTool.all.first(where: { $0.name == name }),
                  let args = (params["arguments"] ?? MCPObject()) as? MCPObject else { return error(-32602, "Invalid tool or arguments") }
            do {
                try tool.validate(args)
                let output = try await call(name, args)
                let json = try JSONSerialization.data(withJSONObject: output, options: .withoutEscapingSlashes)
                result["structuredContent"] = output
                result["content"] = [["type": "text", "text": String(decoding: json, as: UTF8.self)]]
                result["isError"] = false
            } catch {
                result["isError"] = true
                result["content"] = [["type": "text", "text": MCPConsole.redact(error.localizedDescription)]]
            }
        default: return error(-32601, "Method not found", modern ? 404 : 200)
        }
        return response("result", result)
    }
}
