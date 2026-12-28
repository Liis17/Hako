import Foundation
import SwiftData

@MainActor final class MCPTools {
    private unowned let services: HakoServices
    private var installs: InstallationCoordinator { services.installations }
    private var store: InstanceStore { installs.store }
    private var operations: [UUID: MCPObject] = [:]
    var active = true

    init(_ services: HakoServices) { self.services = services }

    private func allowWrite() throws {
        try Task.checkCancellation()
        guard active, services.updates.activity != .installing else { throw MCPFailure("Launcher is shutting down") }
    }

    private func state(_ instance: GameInstance) -> String {
        switch services.games.states[instance.id] {
        case .preparing: "preparing"
        case .running: "running"
        case .failed: "failed"
        case nil: "idle"
        }
    }

    private func summary(_ item: GameInstance) -> MCPObject {
        ["id": item.id.uuidString, "name": item.name, "minecraft_version": item.versionID,
         "loader": item.modLoader.rawValue, "loader_version": (try? item.fabricConfiguration())?.loaderVersion as Any,
         "path": (try? store.storage.directory(item.folderName).path) as Any, "install_state": item.state.rawValue,
         "run_state": state(item)]
    }

    private func details(_ item: GameInstance) -> MCPObject {
        var result = summary(item)
        let p = item.effectiveParameters(from: services.appStorage)
        let override = GameLaunchDefaults.load(from: services.appStorage).javaPath
        result["settings"] = [
            "argument_source": item.argumentSource.rawValue, "maximum_memory_mib": p.maximumMemoryMiB,
            "java_arguments": MCPConsole.redact(p.javaArguments), "minecraft_arguments": MCPConsole.redact(p.minecraftArguments),
            "fullscreen": p.fullscreen, "window_width": p.windowWidth, "window_height": p.windowHeight,
            "offline_mode": item.offlineMode, "offline_username": item.offlineUsername,
            "java_major_version": item.javaMajorVersion, "legacy_texturepacks": item.legacyTexturepacks,
            "java_executable": item.argumentSource == .global && !override.isEmpty ? override : item.javaExecutable
        ] as MCPObject
        result["install_progress"] = installs.progress[item.id]?.fraction as Any
        result["install_error"] = item.installationError.map(MCPConsole.redact) as Any
        result["run_error"] = NSNull()
        if case .failed(let message) = services.games.states[item.id] { result["run_error"] = MCPConsole.redact(message) }
        return result
    }

    private func files(_ instance: GameInstance, _ target: ModrinthInstallTarget) async throws -> [MCPObject] {
        try Task.checkCancellation()
        let folder = try services.content.folder(instance, target: target)
        let mods = target == .mods
        let items: [InstanceContentItem]
        do {
            items = try await installs.content.list(at: folder, mods: mods)
        } catch is CancellationError {
            throw CancellationError()
        } catch {
            try Task.checkCancellation()
            items = try await installs.content.list(at: folder, mods: mods, readOrigins: false)
        }
        var entries = [MCPObject]()
        for item in items {
            try Task.checkCancellation()
            let metadata = mods ? await ModMetadata.read(item.url, kind: instance.modLoader) : nil
            try Task.checkCancellation()
            let fallback = item.isDirectory ? item.name : (item.logicalName as NSString).deletingPathExtension
            var entry: MCPObject = ["file_name": item.name, "name": metadata?.name ?? fallback,
                                    "enabled": item.enabled, "source": item.source.rawValue]
            if target.world == nil {
                let version: String? = metadata?.version ?? item.origin?.versionNumber
                entry["version"] = version as Any
            }
            entries.append(entry)
        }
        try Task.checkCancellation()
        return entries
    }

    private func worlds(_ item: GameInstance) async throws -> MCPObject {
        let root = try store.storage.directory(item.folderName)
        var list = [MCPObject]()
        let modes = [0: "survival", 1: "creative", 2: "adventure", 3: "spectator"]
        for world in try await services.content.worlds.list(in: root) {
            let packs: Any
            do {
                packs = try await files(item, .worldDatapacks(world.id))
            } catch is CancellationError {
                throw CancellationError()
            } catch {
                try Task.checkCancellation()
                packs = NSNull()
            }
            list.append(["id": world.id, "name": world.name, "game_mode": world.gameType.flatMap { modes[$0] } as Any,
                         "last_played": world.lastPlayed?.ISO8601Format() as Any, "size_bytes": world.size as Any, "datapacks": packs])
        }
        return ["worlds": list]
    }

    func call(_ tool: String, _ args: MCPObject) async throws -> MCPObject {
        func string(_ key: String) -> String { args[key] as? String ?? "" }
        func uuid(_ key: String) throws -> UUID {
            guard let id = UUID(uuidString: string(key)) else { throw MCPFailure("Invalid \(key)") }
            return id
        }
        let modrinth = services.content.modrinth
        let minecraft = string("minecraft_version")
        let project = string("project_id")
        switch tool {
        case "list_instances":
            return ["instances": try store.context.fetch(FetchDescriptor<GameInstance>()).map(summary)]
        case "get_operation":
            guard let operation = operations[try uuid("operation_id")] else { throw MCPFailure("Unknown operation") }
            return operation
        case "list_minecraft_versions":
            let versions = try await installs.client.catalog().versions
            return ["versions": versions.filter { $0.type == "release" || (args["include_snapshots"] as? Bool == true && $0.type == "snapshot") }
                .map { ["id": $0.id, "type": $0.type] }]
        case "list_fabric_loaders", "list_loaders":
            let kind = tool == "list_fabric_loaders" ? ModLoader.fabric : ModLoader(rawValue: string("loader"))
            guard let kind, kind != .vanilla else { throw MCPFailure("Invalid loader") }
            let loaders = try await installs.fabricClient.loaderVersions(minecraft: minecraft, kind: kind)
            return ["loaders": loaders.map { value in
                var entry: MCPObject = ["version": value.version, "stable": value.stable]
                if tool == "list_loaders" { entry["recommended"] = value.recommended }
                return entry
            }]
        case "create_instance":
            return try await create(name: string("name"), minecraft: minecraft, loader: string("loader"), version: args["loader_version"] as? String)
        case "search_modpacks":
            let page = try await modrinth.searchModpacks(string("query"), minecraft: nil, sort: .relevance,
                                                         offset: args["offset"] as? Int ?? 0, limit: args["limit"] as? Int ?? 20)
            return ["modpacks": page.hits.map {
                ["project_id": $0.id, "title": $0.title, "description": $0.description,
                 "author": $0.author as Any, "downloads": $0.downloads as Any] as MCPObject
            }]
        case "list_modpack_versions", "install_modpack":
            let versions = try await modrinth.modpackVersions(project: project, minecraft: nil)
            if tool == "list_modpack_versions" {
                return ["versions": versions.map {
                    ["version_id": $0.id, "name": $0.name ?? $0.number, "minecraft_version": ($0.gameVersions.count == 1 ? $0.gameVersions.first : nil) as Any,
                     "loader": $0.modpackLoaders.first?.rawValue as Any] as MCPObject
                }]
            }
            guard let version = versions.first(where: { args["version_id"] == nil || $0.id == string("version_id") }),
                  let pack = try await modrinth.projects([project]).first(where: { $0.id == project && $0.projectType == "modpack" })
            else { throw MCPFailure("No compatible modpack version") }
            let prepared = try await installs.modpacks.prepare(project: pack, version: version, minecraft: installs.client, fabric: installs.fabricClient)
            var draft = InstanceDraft(defaults: services.appStorage)
            draft.name = args["name"] as? String ?? pack.title
            if let loader = prepared.plan.manifest.loaderVersion {
                draft.modLoader = prepared.plan.manifest.loader
                draft.fabricConfiguration = .init(loaderVersion: loader, api: nil, kind: draft.modLoader)
            }
            return try enqueue(draft, prepared.minecraft, prepared.plan)
        default: break
        }

        let id = try uuid("instance_id")
        guard let item = try store.context.fetch(FetchDescriptor<GameInstance>(predicate: #Predicate { $0.id == id })).first
        else { throw MCPFailure("Unknown instance") }
        switch tool {
        case "get_instance": return details(item)
        case "list_mods": return ["mods": try await files(item, .mods)]
        case "list_resource_packs": return ["resource_packs": try await files(item, .packs)]
        case "list_worlds": return try await worlds(item)
        case "launch_instance":
            try allowWrite()
            let account = try store.context.fetch(FetchDescriptor<Account>()).first
            if let reason = services.games.disabledReason(item, account: account) { throw MCPFailure(reason) }
            try await services.games.launchAndWait(item, account: account)
            return ["run_state": state(item)]
        case "read_game_console":
            let account = try store.context.fetch(FetchDescriptor<Account>()).first
            let log = try await MCPConsole.read(root: store.storage.directory(item.folderName),
                                                offset: args["offset"] as? Int, limit: args["max_bytes"] as? Int ?? 65536,
                                                accessToken: services.sessions.identity(for: account)?.accessToken)
            return ["text": log.text, "next_offset": log.next, "total_bytes": log.total, "reset": log.reset, "run_state": state(item)]
        case "backup_world", "backup_instance":
            return try await backup(item, world: args["world_id"] as? String, path: string("destination_directory"))
        default: throw MCPFailure("Unknown tool")
        }
    }

    private func create(name: String, minecraft: String, loader: String, version: String?) async throws -> MCPObject {
        _ = try store.validateName(name)
        guard let game = try await installs.client.catalog().versions.first(where: { $0.id == minecraft })
        else { throw MCPFailure("Unknown Minecraft version") }
        let prepared = try await installs.client.prepare(game)
        var draft = InstanceDraft(defaults: services.appStorage)
        draft.name = name
        if loader == "fabric" {
            let fabric = try await installs.fabricClient.prepare(minecraft: minecraft, java: prepared.manifest.java.majorVersion)
            guard let selected = fabric.loaders.first(where: { version == nil ? $0.recommended : $0.version == version })
            else { throw MCPFailure("No compatible Fabric loader") }
            _ = try await installs.fabricClient.profile(minecraft: minecraft, loader: selected.version)
            draft.modLoader = .fabric
            draft.fabricConfiguration = .init(loaderVersion: selected.version, api: fabric.api)
        } else if let kind = ModLoader(rawValue: loader), kind != .vanilla {
            let available = try await installs.fabricClient.loaderVersions(minecraft: minecraft, kind: kind)
            guard let selected = available.first(where: { version == nil ? $0.recommended : $0.version == version })
            else { throw MCPFailure("No compatible loader") }
            if kind == .quilt {
                _ = try await installs.fabricClient.profile(minecraft: minecraft, loader: selected.version, kind: kind)
            }
            draft.modLoader = kind
            draft.fabricConfiguration = .init(loaderVersion: selected.version, api: nil, kind: kind)
        } else if version != nil { throw MCPFailure("Vanilla has no loader_version") }
        return try enqueue(draft, prepared)
    }

    private func enqueue(_ draft: InstanceDraft, _ game: PreparedInstallation, _ plan: ModpackPlan? = nil) throws -> MCPObject {
        try allowWrite()
        let item = try store.create(draft, versionID: game.version.id, metadataURL: game.version.url.absoluteString,
                                    metadataSHA1: game.version.sha1, javaMajorVersion: game.manifest.java.majorVersion,
                                    legacyTexturepacks: game.manifest.legacyTexturepacks, modpack: plan)
        installs.scheduleQueuedInstallations()
        return ["instance_id": item.id.uuidString, "install_state": item.state.rawValue]
    }

    @concurrent private static func destination(_ path: String, excluding roots: [URL]) async throws -> URL {
        guard path.hasPrefix("/"), !path.contains("\0") else { throw MCPFailure("Expected absolute destination_directory") }
        let url = URL(fileURLWithPath: path, isDirectory: true).resolvingSymlinksInPath().standardizedFileURL
        guard try url.resourceValues(forKeys: [.isDirectoryKey]).isDirectory == true else { throw MCPFailure("Expected existing directory") }
        for root in roots {
            var relationship = FileManager.URLRelationship.other
            try FileManager.default.getRelationship(&relationship, ofDirectoryAt: root, toItemAt: url)
            guard relationship == .other else { throw MCPFailure("Choose a destination outside game instances") }
        }
        return url
    }

    private func backup(_ item: GameInstance, world: String?, path: String) async throws -> MCPObject {
        let roots = try store.context.fetch(FetchDescriptor<GameInstance>()).compactMap { try? store.storage.directory($0.folderName) }
        let destination = try await Self.destination(path, excluding: roots.filter { FileManager.default.fileExists(atPath: $0.path) })
        try allowWrite()
        guard item.modelContext != nil, !item.isDeleted else { throw MCPFailure("Unknown instance") }
        if let reason = services.content.worldBlockedReason(item) { throw MCPFailure(reason) }
        let root = try store.storage.directory(item.folderName)
        guard destination.path != root.path, !destination.path.hasPrefix(root.path + "/") else {
            throw MCPFailure("Choose a destination outside the instance")
        }
        if let world { _ = try InstanceWorlds.worldFolder(world: world, in: root) }
        let id = UUID()
        operations[id] = ["status": "running", "path": NSNull(), "error": NSNull()]
        let services = self.services
        Task {
            defer { services.installations.scheduleQueuedInstallations() }
            do {
                try allowWrite()
                guard !item.isDeleted, item.modelContext != nil, try store.storage.directory(item.folderName) == root else {
                    throw MCPFailure("Instance changed")
                }
                let file: URL
                if let world {
                    if let reason = services.content.worldBlockedReason(item) { throw MCPFailure(reason) }
                    store.contentBusy.insert(item.id)
                    defer { store.contentBusy.remove(item.id) }
                    file = try await services.content.archiveWorld(world, instance: item, root: root, destination: destination, unique: true)
                } else {
                    file = try await store.backup(item, content: installs.content, destination: destination)
                }
                operations[id] = ["status": "succeeded", "path": file.path, "error": NSNull()]
            } catch {
                operations[id] = ["status": "failed", "path": NSNull(), "error": MCPConsole.redact(error.localizedDescription)]
            }
        }
        return ["operation_id": id.uuidString]
    }
}
