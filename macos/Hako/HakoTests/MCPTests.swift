import Foundation
import SwiftData
import Testing

@MainActor struct MCPTests {
    private func withInstance(_ run: (MCPTools, URL, MCPObject) async throws -> Void) async throws {
        let session = URLSession(configuration: .ephemeral)
        defer { session.invalidateAndCancel() }
        let services = try HakoServices.isolatedPreview(catalogSession: session, runner: .init()) { _ in
            throw MCPFailure("Unexpected launch")
        }
        let store = services.installations.store
        defer { try? FileManager.default.removeItem(at: services.installations.store.storage.root) }
        var draft = InstanceDraft(defaults: services.appStorage)
        draft.name = "Content"
        let instance = try store.create(draft, versionID: "test", metadataURL: "", metadataSHA1: "")
        instance.state = .ready
        let game = try store.storage.directory(instance.folderName).appendingPathComponent("minecraft")
        try await run(MCPTools(services), game, ["instance_id": instance.id.uuidString])
    }

    @Test func modMetadataAndPackNames() async throws {
        try await withInstance { tools, game, args in
            let mods = game.appendingPathComponent("mods")
            try FileManager.default.createDirectory(at: mods, withIntermediateDirectories: true)
            let json = Data(#"{"name":"Example","version":"2.1"}"#.utf8)
            for (name, data) in [("mod.jar.disabled", json), ("large.jar", json + Data(repeating: 32, count: 1_048_576))] {
                let archive = try await ModpackTests.archive(in: game, manifest: ModpackTests.manifest(), entries: ["fabric.mod.json": data])
                try FileManager.default.moveItem(at: archive, to: mods.appendingPathComponent(name))
            }
            try Data("broken".utf8).write(to: mods.appendingPathComponent("local.v1.jar"))
            let missing = Data("no metadata".utf8)
            try missing.write(to: mods.appendingPathComponent("remote.jar"))
            let origin = ModOrigin(source: .modrinth, projectID: "p", versionID: "v",
                                   pageURL: URL(string: "https://modrinth.com/mod/p")!,
                                   sha512: FabricClient.hash(missing), versionNumber: "3.0")
            try JSONEncoder().encode(ModRegistry(files: ["remote.jar": origin]))
                .write(to: game.appendingPathComponent(".hako-mods.json"))
            let result = try await tools.call("list_mods", args)
            let rows = try #require(result["mods"] as? [MCPObject])
            let mod = try #require(rows.first { $0["file_name"] as? String == "mod.jar.disabled" })
            #expect(mod["name"] as? String == "Example" && mod["version"] as? String == "2.1")
            #expect(mod["enabled"] as? Bool == false)
            #expect(rows.first { $0["name"] as? String == "remote" }?["version"] as? String == "3.0")
            for name in ["local.v1", "large"] {
                let row = rows.first { $0["file_name"] as? String == name + ".jar" }
                #expect(row?["name"] as? String == name, "\(String(describing: row))")
                #expect(row?["version"] as? String == nil)
            }
            let packs = game.appendingPathComponent("resourcepacks")
            try FileManager.default.createDirectory(at: packs.appendingPathComponent("Folder.v1"), withIntermediateDirectories: true)
            try Data().write(to: packs.appendingPathComponent("Pack.v2.zip"))
            let resources = try await tools.call("list_resource_packs", args)
            let names = (resources["resource_packs"] as? [MCPObject])?.compactMap { $0["name"] as? String }
            #expect(names == ["Folder.v1", "Pack.v2"])
        }
    }

    @Test func unreadableDatapacksOnlyAffectOneWorld() async throws {
        try await withInstance { tools, game, args in
            for name in ["Good", "Bad"] {
                let world = game.appendingPathComponent("saves/" + name)
                try FileManager.default.createDirectory(at: world, withIntermediateDirectories: true)
                try Data().write(to: world.appendingPathComponent("level.dat"))
                let packs = world.appendingPathComponent("datapacks")
                if name == "Bad" {
                    try FileManager.default.createSymbolicLink(at: packs, withDestinationURL: game)
                } else {
                    try FileManager.default.createDirectory(at: packs, withIntermediateDirectories: false)
                    try Data().write(to: packs.appendingPathComponent("Demo.zip"))
                }
            }
            let result = try await tools.call("list_worlds", args)
            let worlds = try #require(result["worlds"] as? [MCPObject])
            #expect(worlds.first { $0["id"] as? String == "Bad" }?["datapacks"] is NSNull)
            let good = worlds.first { $0["id"] as? String == "Good" }?["datapacks"] as? [MCPObject]
            #expect(good?.first?["name"] as? String == "Demo")
        }
    }

    @Test(arguments: ["mods", "resourcepacks", "datapacks"])
    func malformedRegistryKeepsFiles(kind: String) async throws {
        try await withInstance { tools, game, args in
            let world = kind == "datapacks"
            let parent = world ? game.appendingPathComponent("saves/Test") : game
            let folder = parent.appendingPathComponent(kind)
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            if world { try Data().write(to: parent.appendingPathComponent("level.dat")) }
            try Data("invalid".utf8).write(to: parent.appendingPathComponent(".hako-\(kind).json"))
            try Data().write(to: folder.appendingPathComponent(kind == "mods" ? "Test.jar" : "Test.zip"))
            let key = world ? "worlds" : kind == "mods" ? "mods" : "resource_packs"
            let result = try await tools.call("list_" + key, args)
            let rows = result[key] as? [MCPObject]
            let items = world ? rows?.first?["datapacks"] as? [MCPObject] : rows
            #expect(items?.first?["source"] as? String == "local")
        }
    }

    @Test func unsupportedVersionReportsRequestedAndSupported() async throws {
        let body = Data(#"{"jsonrpc":"2.0","id":1,"method":"server/discover"}"#.utf8)
        let (status, data) = await MCPProtocol.respond(body, headers: ["mcp-protocol-version": "2099-01-01"]) { _, _ in [:] }
        let response = try JSONSerialization.jsonObject(with: data) as? MCPObject
        let error = response?["error"] as? MCPObject
        let details = error?["data"] as? MCPObject
        #expect(status == 400 && error?["code"] as? Int == -32022)
        #expect(details?["requested"] as? String == "2099-01-01")
        #expect(details?["supported"] as? [String] == MCPProtocol.versions)
    }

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
        let discovery = try await send("server/discover", params: meta, headers: modern)
        #expect(discovery.0 == 200)
        #expect((discovery.1["result"] as? MCPObject)?["supportedVersions"] as? [String] == MCPProtocol.versions)
        #expect(try await send("tools/list", params: meta, headers: modern).0 == 400)
        let listed = try await send("tools/list")
        let schemas = try #require((listed.1["result"] as? MCPObject)?["tools"] as? [MCPObject])
        #expect(schemas.count == 17)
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
        var multi = version
        multi["id"] = "multi"
        multi["game_versions"] = ["test", "other"]
        routes["/v2/project/project/version"] = try JSONSerialization.data(withJSONObject: [version, multi])
        ModpackTestProtocol.prepare(routes)
        _ = try await call("list_minecraft_versions", [:])
        _ = try await call("list_fabric_loaders", ["minecraft_version": "test"])
        _ = try await call("list_loaders", ["minecraft_version": "test", "loader": "fabric"])
        _ = try await call("list_loaders", ["minecraft_version": "test", "loader": "rift"], failure: true)
        let page = try await call("search_modpacks", ["query": "Pack", "limit": 1])
        #expect((page["modpacks"] as? [MCPObject])?.first?["downloads"] as? Int == 42)
        let catalog = try await call("list_modpack_versions", ["project_id": "project"])
        let versions = try #require(catalog["versions"] as? [MCPObject])
        #expect(versions.first { $0["version_id"] as? String == "multi" }?["minecraft_version"] is NSNull)
        #expect(versions.first { $0["version_id"] as? String == "v1" }?["minecraft_version"] as? String == "test")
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
