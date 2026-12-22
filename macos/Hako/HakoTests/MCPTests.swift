import Foundation
import SwiftData
import Testing

@MainActor struct MCPTests {
    @Test func consoleBytesSecretsAndTruncation() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString).resolvingSymlinksInPath()
        defer { try? FileManager.default.removeItem(at: root) }
        let log = root.appendingPathComponent("minecraft/logs/hako-launch.log")
        try FileManager.default.createDirectory(at: log.deletingLastPathComponent(), withIntermediateDirectories: true)
        let prefix = "a😀б --accessToken "
        try Data((prefix + "sensitive\nAuthorization: Bearer hidden\nend").utf8).write(to: log)
        let first = try await MCPConsole.read(root: root, offset: 0, limit: 4)
        #expect(first.text == "a" && first.next == 1)
        let second = try await MCPConsole.read(root: root, offset: first.next, limit: 4)
        #expect(second.text == "😀" && second.next == 5)
        let middle = try await MCPConsole.read(root: root, offset: prefix.utf8.count + 2, limit: 100)
        #expect(!middle.text.contains("nsitive") && !middle.text.contains("hidden"))
        let tail = try await MCPConsole.read(root: root, offset: nil, limit: 3)
        #expect(tail.text == "end" && tail.next == tail.total)
        #expect(!MCPConsole.redact("Authorization: Basic dXNlcjpwYXNz").contains("dXNlcjpwYXNz"))
        let growing = Data("a😀".utf8)
        try growing.prefix(3).write(to: log)
        let incomplete = try await MCPConsole.read(root: root, offset: 0, limit: 64)
        #expect(incomplete.text == "a" && incomplete.next == 1)
        try growing.write(to: log)
        let completed = try await MCPConsole.read(root: root, offset: incomplete.next, limit: 64)
        #expect(completed.text == "😀" && completed.next == 5)
        try Data("log opaque-token".utf8).write(to: log)
        let masked = try await MCPConsole.read(root: root, offset: 6, limit: 5, accessToken: "opaque-token")
        #expect(masked.text == "*****")
        try Data("ok".utf8).write(to: log)
        let reset = try await MCPConsole.read(root: root, offset: tail.next, limit: 64)
        #expect(reset.reset && reset.next == 2 && reset.text == "ok")
        try FileManager.default.removeItem(at: log)
        try FileManager.default.createSymbolicLink(at: log, withDestinationURL: URL(fileURLWithPath: "/etc/hosts"))
        await #expect(throws: (any Error).self) { try await MCPConsole.read(root: root, offset: nil, limit: 64) }
    }

    @Test func secretPersistsAndRotates() async throws {
        let secret = MCPSecret(backend: TestSecret())
        let first = try await secret.token(rotate: false)
        let again = try await secret.token(rotate: false)
        let changed = try await secret.token(rotate: true)
        #expect(Data(base64Encoded: first)?.count == 32)
        #expect(first == again && first != changed)
    }

    @Test func publishNeverReplacesFilesOrLinks() throws {
        let folder = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: folder) }
        let target = folder.appendingPathComponent("test.hakobackup")
        let link = folder.appendingPathComponent("test 2.hakobackup")
        try Data("old".utf8).write(to: target)
        try FileManager.default.createSymbolicLink(at: link, withDestinationURL: target)
        let partial = folder.appendingPathComponent(".partial")
        try Data("new".utf8).write(to: partial)
        let saved = try InstanceBackup.publish(partial, to: target)
        #expect(saved.lastPathComponent == "test 3.hakobackup")
        #expect(try Data(contentsOf: link) == Data("old".utf8))
        #expect(try Data(contentsOf: saved) == Data("new".utf8))
    }

}

// Use the serialized suite that owns ModpackTestProtocol's shared route table.
extension ModpackTests {
    @Test(.timeLimit(.minutes(1))) func mcpLoopback() async throws {
        let mock = ModpackTestProtocol.session()
        defer { mock.invalidateAndCancel() }
        let helper = SkinTestFixtures.bundle.bundleURL.deletingLastPathComponent().appendingPathComponent("HakoPlaytimeHelper")
        let services = try HakoServices.isolatedPreview(catalogSession: mock, runner: GameProcessRunner(helperURL: helper)) { request in
            .init(executable: URL(fileURLWithPath: "/bin/sleep"), arguments: ["2"],
                  workingDirectory: request.root.appendingPathComponent("minecraft"))
        }
        services.mcp.start(services)
        #expect(!services.mcp.available && !services.mcp.enabled)
        let store = services.installations.store
        let base = store.storage.root
        defer { try? FileManager.default.removeItem(at: base) }
        services.appStorage.set(1357, forKey: GameLaunchDefaults.Key.windowWidth)
        var draft = InstanceDraft(defaults: services.appStorage)
        draft.name = "MCP"
        let item = try store.create(draft, versionID: "test", metadataURL: "https://example.test", metadataSHA1: "")
        item.state = .ready
        let root = try store.storage.directory(item.folderName)
        let world = root.appendingPathComponent("minecraft/saves/Test")
        try FileManager.default.createDirectory(at: world, withIntermediateDirectories: true)
        try Data().write(to: world.appendingPathComponent("level.dat"))
        let tools = MCPTools(services)
        let server = try MCPHTTP(token: "fixture", port: 0) { data, headers in
            await MCPProtocol.respond(data, headers: headers, call: tools.call)
        }
        defer { server.stop() }
        let port: UInt16? = await withCheckedContinuation { continuation in
            server.start { continuation.resume(returning: $0) }
        }
        let address = "http://127.0.0.1:\(try #require(port))/mcp"
        let session = URLSession(configuration: .ephemeral)
        defer { session.invalidateAndCancel() }

        func send(_ method: String, params: MCPObject = [:], auth: String? = "Bearer fixture",
                  headers: [String: String] = [:], verb: String = "POST", notify: Bool = false) async throws -> (Int, MCPObject) {
            var request = URLRequest(url: URL(string: address)!, timeoutInterval: 8)
            request.httpMethod = verb
            request.setValue(auth, forHTTPHeaderField: "Authorization")
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            for (key, value) in headers { request.setValue(value, forHTTPHeaderField: key) }
            var object: MCPObject = ["jsonrpc": "2.0", "method": method, "params": params]
            if !notify { object["id"] = 42 }
            if verb == "POST" { request.httpBody = try JSONSerialization.data(withJSONObject: object) }
            let (bytes, response) = try await session.data(for: request)
            let json = bytes.isEmpty ? [:] : try JSONSerialization.jsonObject(with: bytes) as! MCPObject
            return ((response as! HTTPURLResponse).statusCode, json)
        }
        #expect(try await send("ping", auth: nil).0 == 401)
        #expect(try await send("ping", auth: "Bearer invalid").0 == 401)
        #expect(try await send("ping", headers: ["Origin": "https://evil.example"]).0 == 403)
        #expect(try await send("ping", headers: ["Host": "evil.example"]).0 == 403)
        #expect(try await send("ping", verb: "GET").0 == 405)
        #expect(try await send("ping", verb: "DELETE").0 == 405)
        #expect(try await send("ping", params: ["data": String(repeating: "a", count: 1048576)]).0 == 413)
        for version in ["2025-06-18", "2025-11-25"] {
            let response = try await send("initialize", params: ["protocolVersion": version])
            #expect((response.1["result"] as? MCPObject)?["protocolVersion"] as? String == version)
        }
        #expect(try await send("notifications/initialized", notify: true).0 == 202)
        let modern = ["MCP-Method": "server/discover", "MCP-Protocol-Version": "2026-07-28"]
        let meta = ["_meta": ["io.modelcontextprotocol/protocolVersion": "2026-07-28"]]
        #expect(try await send("server/discover", params: meta, headers: modern).0 == 200)
        #expect(try await send("tools/list", params: meta, headers: modern).0 == 400)
        let listed = try await send("tools/list")
        let schemas = try #require((listed.1["result"] as? MCPObject)?["tools"] as? [MCPObject])
        #expect(schemas.count == 16)
        #expect(try await send("unknown").1["error"] != nil)

        func call(_ name: String, _ args: MCPObject, failure: Bool = false) async throws -> MCPObject {
            let response = try await send("tools/call", params: ["name": name, "arguments": args])
            let result = try #require(response.1["result"] as? MCPObject)
            #expect(result["isError"] as? Bool == failure, "\(name) \(result["content"] ?? "")")
            if failure { return [:] }
            let content = try #require(result["content"] as? [[String: String]])
            let output = try #require(result["structuredContent"] as? MCPObject)
            let decoded = try JSONSerialization.jsonObject(with: Data(content[0]["text"]!.utf8)) as! NSDictionary
            #expect(decoded.isEqual(to: output))
            return output
        }
        let args = ["instance_id": item.id.uuidString]
        let broken = GameInstance(name: "Broken", folderName: "../invalid", versionID: "test", metadataURL: "", metadataSHA1: "")
        broken.modLoaderRaw = "fabric"
        broken.state = .failed
        store.context.insert(broken)
        let listedItems = try await call("list_instances", [:])
        let rows = try #require(listedItems["instances"] as? [MCPObject])
        #expect(rows.count == 2)
        let damaged = try #require(rows.first { $0["name"] as? String == "Broken" })
        #expect(damaged["path"] is NSNull && damaged["loader_version"] is NSNull)
        store.context.delete(broken)
        for name in ["get_instance", "list_mods", "list_resource_packs", "list_worlds", "read_game_console"] {
            _ = try await call(name, args)
        }
        _ = try await call("get_instance", ["instance_id": "bad"], failure: true)
        _ = try await call("read_game_console", ["instance_id": item.id.uuidString, "max_bytes": 262145], failure: true)
        _ = try await call("create_instance", ["loader": "forge"], failure: true)
        var backup = args
        backup["destination_directory"] = world.path
        _ = try await call("backup_instance", backup, failure: true)
        backup["destination_directory"] = base.path
        store.contentBusy.insert(item.id)
        _ = try await call("launch_instance", args, failure: true)
        _ = try await call("backup_instance", backup, failure: true)
        store.contentBusy.remove(item.id)
        for name in ["backup_instance", "backup_world"] {
            if name == "backup_world" {
                backup["world_id"] = ".."
                _ = try await call(name, backup, failure: true)
                backup["world_id"] = "Test"
            }
            let operation = try await call(name, backup)
            let deadline = ContinuousClock.now + .seconds(10)
            var status = try await call("get_operation", operation)
            while status["status"] as? String == "running", ContinuousClock.now < deadline {
                try await Task.sleep(for: .milliseconds(25))
                status = try await call("get_operation", operation)
            }
            #expect(status["status"] as? String == "succeeded", "\(status)")
            let file = try #require(status["path"] as? String)
            #expect(FileManager.default.fileExists(atPath: file))
        }
        item.offlineMode = true
        let launched = try await call("launch_instance", args)
        #expect(launched["run_state"] as? String == "running")
        _ = try await call("backup_instance", ["instance_id": item.id.uuidString, "destination_directory": base.path], failure: true)
        let finish = ContinuousClock.now + .seconds(10)
        while services.games.states[item.id] == .running, ContinuousClock.now < finish {
            try await Task.sleep(for: .milliseconds(25))
        }
        #expect(services.games.states[item.id] == nil)
        let archive = try await Self.archive(in: base, manifest: Self.manifest(), entries: ["overrides/options.txt": Data("options".utf8)])
        let plan = try Self.plan(archive: archive, manifest: Self.manifest())
        var (_, routes) = try Self.minecraftRoutes()
        routes["/pack.mrpack"] = try Data(contentsOf: archive)
        routes["/v2/versions/loader/test"] = Data(#"[{"loader":{"version":"0.19.5","stable":true}}]"#.utf8)
        let project: MCPObject = ["id": "project", "title": "Pack", "project_type": "modpack", "author": "Test", "downloads": 42]
        routes["/v2/projects"] = try JSONSerialization.data(withJSONObject: [project])
        routes["/v2/search"] = try JSONSerialization.data(withJSONObject: ["hits": [project], "total_hits": 1] as MCPObject)
        let version: MCPObject = ["id": "v1", "project_id": "project", "version_number": "1", "name": "Pack 1",
                                  "version_type": "release", "date_published": "2026-01-01", "game_versions": ["test"],
                                  "loaders": ["minecraft"], "files": [try JSONSerialization.jsonObject(with: JSONEncoder().encode(plan.archive))]]
        routes["/v2/project/project/version"] = try JSONSerialization.data(withJSONObject: [version])
        ModpackTestProtocol.prepare(routes)
        _ = try await call("list_minecraft_versions", [:])
        _ = try await call("list_fabric_loaders", ["minecraft_version": "test"])
        let page = try await call("search_modpacks", ["query": "Pack", "limit": 1])
        #expect((page["modpacks"] as? [MCPObject])?.first?["downloads"] as? Int == 42)
        _ = try await call("list_modpack_versions", ["project_id": "project"])
        let vanilla = try await call("create_instance", ["name": "Vanilla", "minecraft_version": "test", "loader": "vanilla"])
        let pack = try await call("install_modpack", ["project_id": "project"])
        for result in [vanilla, pack] {
            let query = ["instance_id": try #require(result["instance_id"] as? String)]
            let deadline = ContinuousClock.now + .seconds(10)
            var info = try await call("get_instance", query)
            while ["queued", "installing"].contains(info["install_state"] as? String ?? ""), ContinuousClock.now < deadline {
                try await Task.sleep(for: .milliseconds(25))
                info = try await call("get_instance", query)
            }
            #expect((info["settings"] as? MCPObject)?["window_width"] as? Int == 1357)
            #expect(info["install_state"] as? String == "ready", "\(info["install_error"] ?? "")")
        }
    }
}

private nonisolated final class TestSecret: HakoSessionKeychainBackend, @unchecked Sendable {
    private let lock = NSLock()
    private var data: Data?
    func copySessionData() throws -> Data? { lock.withLock { data } }
    func updateOrAddSessionData(_ data: Data) throws { lock.withLock { self.data = data } }
    func deleteSessionData() throws { lock.withLock { data = nil } }
}
