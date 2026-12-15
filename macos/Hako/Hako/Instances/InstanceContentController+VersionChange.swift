import Foundation

enum VersionChangeItemStatus { case compatible, update, incompatible, unknown }

enum VersionChangeIncompatibleAction { case remove, disable }

struct VersionChangeItem: Identifiable {
    let id = UUID()
    let target: ModrinthInstallTarget
    let item: InstanceContentItem
    let status: VersionChangeItemStatus
    let newVersionNumber: String?
}

/// Проверенный заранее файл новой версии контента, которым заменяется текущий.
struct VersionChangeReplacement {
    let file: URL
    let filename: String
    let currentSHA512: String
    let origin: ModOrigin
}

/// Результат проверки контента сборки перед сменой версии игры или Fabric Loader.
/// Загрузки лежат во временной папке `staging`: после применения или отмены вызывайте `discard()`.
struct VersionChangePlan {
    let instanceID: UUID
    let folderName: String
    let oldVersionID: String
    let oldFabricData: Data?
    let version: MinecraftVersion
    let javaMajorVersion: Int
    let fabric: FabricConfiguration?
    let targets: [ModrinthInstallTarget]
    let items: [VersionChangeItem]
    let replacements: [URL: VersionChangeReplacement]
    let staging: URL
    var hasIncompatible: Bool { items.contains { $0.status == .incompatible } }
    func discard() { try? FileManager.default.removeItem(at: staging) }
}

struct VersionChangeResult { let updated: Int; let removed: Int; let disabled: Int }

extension InstanceContentController {
    /// Версии Fabric Loader для новой версии игры; сборка со своим Fabric API получает только совместимые с ним.
    func versionChangeLoaders(_ instance: GameInstance, minecraft: String, java: Int) async throws -> [FabricLoaderVersion] {
        if try instance.fabricConfiguration()?.api != nil {
            return try await installations.fabricClient.prepare(minecraft: minecraft, java: java).loaders
        }
        return try await installations.fabricClient.loaderVersions(minecraft: minecraft)
    }

    /// Проверяет моды, ресурспаки и датапаки миров на совместимость с новой версией, ничего не меняя в сборке.
    /// Контент Modrinth с совместимой версией переводится на неё, локальные файлы без сведений помечаются как неизвестные.
    func planVersionChange(_ instance: GameInstance, version: MinecraftVersion, manifest: MinecraftVersionManifest, loader: String?) async throws -> VersionChangePlan {
        if let reason = installations.store.managementBlockedReason(instance) { throw InstanceFileError.message(reason) }
        guard manifest.id == version.id else { throw MojangError.invalid(String(appLocalized: "Описание версии не соответствует сборке.")) }
        guard manifest.legacyTexturepacks == instance.legacyTexturepacks else {
            throw InstanceFileError.message(String(appLocalized: "Нельзя перейти между версиями со старыми текстурпаками и ресурспаками."))
        }
        let current = try instance.fabricConfiguration()
        let java = manifest.java.majorVersion
        var fabric: FabricConfiguration?
        if let current {
            guard let loader, !loader.isEmpty else { throw InstanceFileError.message(String(appLocalized: "Выберите версию Fabric Loader.")) }
            guard version.id != instance.versionID || loader != current.loaderVersion else {
                throw InstanceFileError.message(String(appLocalized: "Выбраны текущие версии игры и Fabric Loader."))
            }
            var api: FabricAPIDescriptor?
            let loaders: [FabricLoaderVersion]
            if current.api != nil {
                let prepared = try await installations.fabricClient.prepare(minecraft: version.id, java: java)
                api = prepared.api; loaders = prepared.loaders
            } else { loaders = try await installations.fabricClient.loaderVersions(minecraft: version.id) }
            guard loaders.contains(where: { $0.version == loader }) else {
                throw InstanceFileError.message(String(appLocalized: "Fabric Loader \(loader) недоступен для Minecraft \(version.id)."))
            }
            _ = try await installations.fabricClient.profile(minecraft: version.id, loader: loader)
            fabric = .init(loaderVersion: loader, api: api)
        } else {
            guard version.id != instance.versionID else { throw InstanceFileError.message(String(appLocalized: "Выбрана текущая версия игры.")) }
        }
        let root = try installations.store.storage.directory(instance.folderName)
        var targets: [ModrinthInstallTarget] = fabric != nil ? [.mods, .packs] : [.packs]
        targets += try await worlds.list(in: root).map { ModrinthInstallTarget.worldDatapacks($0.id) }
        let staging = FileManager.default.temporaryDirectory.appendingPathComponent("Hako-VersionChange-\(UUID().uuidString)")
        var items: [VersionChangeItem] = [], replacements: [URL: VersionChangeReplacement] = [:]
        do {
            for target in targets {
                try await planTarget(target, in: instance, minecraft: version.id, java: java, fabric: fabric, staging: staging, items: &items, replacements: &replacements)
            }
        } catch {
            try? FileManager.default.removeItem(at: staging)
            throw error
        }
        return .init(instanceID: instance.id, folderName: instance.folderName, oldVersionID: instance.versionID, oldFabricData: instance.fabricConfigurationData,
                     version: version, javaMajorVersion: java, fabric: fabric, targets: targets, items: items, replacements: replacements, staging: staging)
    }

    private func planTarget(_ target: ModrinthInstallTarget, in instance: GameInstance, minecraft: String, java: Int, fabric: FabricConfiguration?, staging: URL, items: inout [VersionChangeItem], replacements: inout [URL: VersionChangeReplacement]) async throws {
        let mods = target == .mods
        let folder = try self.folder(instance, target: target)
        let listed = try await installations.content.list(at: folder, mods: mods)
        func add(_ item: InstanceContentItem, _ status: VersionChangeItemStatus, _ number: String? = nil) {
            items.append(.init(target: target, item: item, status: status, newVersionNumber: number))
        }
        func compatibility(_ file: URL) async -> Bool? {
            guard mods else { return nil }
            return await Self.modCompatibility(file, minecraft: minecraft, loader: fabric?.loaderVersion, java: java)
        }
        func stage(_ source: URL, filename: String) throws -> URL {
            let folder = staging.appendingPathComponent(UUID().uuidString)
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            let file = try InstanceStorage.containedURL(filename, in: folder)
            try FileManager.default.copyItem(at: source, to: file)
            return file
        }
        var files: [InstanceContentItem] = []
        for item in listed {
            if item.isDirectory { add(item, .unknown); continue }
            guard let current = item.origin?.api else { files.append(item); continue }
            // Fabric API переводится на версию для новой игры, когда её метаданные подходят Loader и Java.
            let next: FabricAPIDescriptor?
            if let api = fabric?.api { next = api } else { next = try? await installations.fabricClient.latestAPI(minecraft: minecraft) }
            guard let next, let loader = fabric?.loaderVersion else { add(item, .incompatible); continue }
            if next.versionID == current.versionID { add(item, .compatible); continue }
            guard try await installations.fabricClient.metadata(for: next).supports(loader: loader, java: java) else { add(item, .incompatible); continue }
            let cached = try await installations.fabricClient.cachedAPI(next)
            let staged = try stage(cached, filename: next.filename)
            replacements[item.url] = .init(file: staged, filename: next.filename, currentSHA512: current.sha512, origin: ModOrigin(api: next))
            add(item, .update, next.version)
        }
        guard !files.isEmpty else { return }
        let matches = try await modrinth.versions(of: files.map(\.url))
        let versions = try await modrinth.versions(Array(Set(matches.values.map(\.versionID))))
        let versionsByID = Dictionary(versions.map { ($0.id, $0) }, uniquingKeysWith: { first, _ in first })
        let projects = try await modrinth.projects(Array(Set(matches.values.map(\.projectID))))
        let projectsByID = Dictionary(projects.map { ($0.id, $0) }, uniquingKeysWith: { first, _ in first })
        func fileType(_ item: InstanceContentItem, _ match: ModrinthFileMatch) -> String? {
            item.origin?.fileType ?? versionsByID[match.versionID]?.files.first(where: { $0.sha512 == match.sha512 })?.fileType
        }
        // Ресурспаки, прикреплённые к датапакам, ищутся среди версий датапаков, как при обычной проверке обновлений.
        var attached: Set<String> = [], ordinary: Set<String> = []
        for item in files {
            guard let match = matches[item.url] else { continue }
            let old = versionsByID[match.versionID]
            if let old, old.gameVersions.contains(minecraft), !mods || old.loaders.contains("fabric"), await compatibility(item.url) != false { continue }
            if target == .packs, let type = fileType(item, match), type == "required-resource-pack" || type == "optional-resource-pack" { attached.insert(match.sha512) }
            else { ordinary.insert(match.sha512) }
        }
        var latest: [String: ModrinthVersion] = [:]
        if !ordinary.isEmpty { latest.merge(try await modrinth.latestVersions(for: Array(ordinary), kind: target.kind, minecraft: minecraft), uniquingKeysWith: { _, next in next }) }
        if !attached.isEmpty { latest.merge(try await modrinth.latestVersions(for: Array(attached), kind: .datapack, minecraft: minecraft), uniquingKeysWith: { _, next in next }) }
        for item in files {
            guard let match = matches[item.url] else {
                guard mods else { add(item, .unknown); continue }
                switch await compatibility(item.url) {
                case true?: add(item, .compatible)
                case false?: add(item, .incompatible)
                case nil: add(item, .unknown)
                }
                continue
            }
            if let old = versionsByID[match.versionID], old.gameVersions.contains(minecraft), !mods || old.loaders.contains("fabric"),
               await compatibility(item.url) != false {
                add(item, .compatible); continue
            }
            let kind: ModrinthContentKind = attached.contains(match.sha512) ? .resourcePack : target.kind
            if let next = latest[match.sha512], next.projectID == match.projectID,
               let file = next.updateFile(kind: kind, matchingFileType: fileType(item, match), matchingFilename: item.logicalName) {
                if file.sha512 == match.sha512 {
                    let rejected = await compatibility(item.url) == false
                    add(item, rejected ? .incompatible : .compatible); continue
                }
                let url = try await modrinth.download(file, into: staging.appendingPathComponent(UUID().uuidString))
                var valid = await compatibility(url) != false
                if target.kind == .datapack {
                    let metadata = try? await FabricClient.archiveEntry("pack.mcmeta", in: url, limit: 1_048_576)
                    valid = metadata.flatMap { try? JSONSerialization.jsonObject(with: $0) as? [String: Any] }?["pack"] is [String: Any]
                }
                if valid {
                    let project = projectsByID[match.projectID]
                    let page = project?.pageURL ?? item.origin?.pageURL ?? URL(string: "https://modrinth.com/project/\(match.projectID)")!
                    let origin = ModOrigin(source: .modrinth, projectID: match.projectID, versionID: next.id, pageURL: page, sha512: file.sha512, versionNumber: next.number, iconURL: project?.iconURL, fileType: file.fileType)
                    replacements[item.url] = .init(file: url, filename: file.filename, currentSHA512: match.sha512, origin: origin)
                    add(item, .update, next.number); continue
                }
            }
            let compatible = await compatibility(item.url) == true
            add(item, compatible ? .compatible : .incompatible)
        }
    }

    /// Требования `fabric.mod.json`: несовпадение Loader или Java делает мод несовместимым, иначе решает требование Minecraft.
    /// Без метаданных или с нечитаемым требованием результат неизвестен.
    nonisolated static func modCompatibility(_ file: URL, minecraft: String, loader: String?, java: Int) async -> Bool? {
        guard let data = try? await FabricClient.archiveEntry("fabric.mod.json", in: file, limit: 1_048_576),
              let metadata = try? JSONDecoder().decode(FabricModMetadata.self, from: data) else { return nil }
        func check(_ key: String, _ value: String?) -> Bool? {
            guard let value, let predicate = metadata.depends?[key] else { return nil }
            return try? predicate.matches(value)
        }
        if check("fabricloader", loader) == false || check("java", String(java)) == false { return false }
        return check("minecraft", minecraft)
    }

    /// Заменяет обновляемый контент, удаляет или отключает несовместимый и ставит сборку в очередь установки новой версии.
    /// Очередь установки запускает вызывающий код через `scheduleQueuedInstallations()`.
    func applyVersionChange(_ plan: VersionChangePlan, to instance: GameInstance, action: VersionChangeIncompatibleAction) async throws -> VersionChangeResult {
        if let reason = installations.store.managementBlockedReason(instance) { throw InstanceFileError.message(reason) }
        let stale = InstanceFileError.message(String(appLocalized: "Сборка изменилась после проверки. Повторите проверку."))
        guard instance.id == plan.instanceID, instance.folderName == plan.folderName, instance.versionID == plan.oldVersionID,
              instance.fabricConfigurationData == plan.oldFabricData else { throw stale }
        installations.contentBusy.insert(instance.id); errors[instance.id] = nil
        defer { installations.contentBusy.remove(instance.id) }
        let root = try installations.store.storage.directory(instance.folderName)
        var updated = 0, removed = 0, disabled = 0
        do {
            // Все затронутые файлы сверяются до первого изменения сборки.
            var current: [URL: InstanceContentItem] = [:]
            for target in plan.targets where plan.items.contains(where: { $0.target == target && ($0.status == .update || $0.status == .incompatible) }) {
                for item in try await installations.content.list(at: self.folder(instance, target: target), mods: target == .mods) { current[item.url] = item }
            }
            for change in plan.items where change.status == .update || change.status == .incompatible {
                guard let item = current[change.item.url], item.modificationDate == change.item.modificationDate else { throw stale }
            }
            for change in plan.items where change.status == .update || change.status == .incompatible {
                let item = current[change.item.url]!, target = change.target, mods = target == .mods
                let folder = try self.folder(instance, target: target)
                if change.status == .update, let replacement = plan.replacements[item.url] {
                    try await installations.content.replaceItem(item, from: replacement.file, filename: replacement.filename, in: folder, mods: mods, expectedSHA512: replacement.currentSHA512, origin: replacement.origin)
                    updated += 1
                } else if action == .remove {
                    try await installations.content.trash(item, in: folder, mods: mods)
                    removed += 1
                } else if item.enabled {
                    if let world = target.world { try await installations.content.setDatapackEnabled(item, world: world, in: root, enabled: false) }
                    else { try await installations.content.setEnabled(item, in: folder, enabled: false, mods: mods) }
                    disabled += 1
                }
            }
            // Сборка встаёт в очередь до очистки, чтобы сбой удаления не оставил её готовой с повреждённой Java.
            let javaChanged = plan.javaMajorVersion != instance.javaMajorVersion
            try installations.store.changeVersion(instance, to: plan.version, javaMajorVersion: plan.javaMajorVersion, fabric: plan.fabric)
            // Установщик дописывает файлы Java поверх папки, поэтому Java другой версии ставится заново.
            if javaChanged {
                let java = try InstanceStorage.containedURL("java", in: root)
                if FileManager.default.fileExists(atPath: java.path) { try FileManager.default.removeItem(at: java) }
                try FileManager.default.createDirectory(at: java, withIntermediateDirectories: false)
            }
            // План модпака описывает прежнюю версию и не дал бы установке начаться.
            let modpackPlan = try InstanceStorage.containedURL(ModpackPlan.filename, in: root)
            if FileManager.default.fileExists(atPath: modpackPlan.path) { try FileManager.default.removeItem(at: modpackPlan) }
        } catch {
            invalidateAfterRestore(instance)
            throw error
        }
        invalidateAfterRestore(instance)
        return .init(updated: updated, removed: removed, disabled: disabled)
    }
}
