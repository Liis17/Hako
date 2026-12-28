import Foundation
import SwiftData

/// `data.json` в корне `.hakobackup`: сведения для окна восстановления и профиль, без которого сборку не запустить.
nonisolated struct InstanceBackupManifest: Codable, Sendable {
    static let fileName = "data.json"
    static let fileExtension = "hakobackup"
    static let currentFormat = 1

    struct Mod: Codable, Sendable {
        let file: String
        let enabled: Bool
        let source: ModSource
        let projectID: String?
        let versionID: String?
    }

    struct Profile: Codable, Sendable {
        let metadataURL: String
        let metadataSHA1: String
        let argumentSource: LaunchArgumentSource
        let offlineMode: Bool
        let offlineUsername: String
        let parameters: InstanceParameters
        let javaExecutable: String
        let legacyTexturepacks: Bool
        let fabricConfiguration: LoaderConfiguration?
        let fabricProfileSHA1: String?
        var loaderProfileSHA1: String? = nil
    }

    var formatVersion = currentFormat
    let backupCreatedAt: Date
    /// UUID сборки для точного восстановления; отсутствует в копиях, созданных до появления этого поля.
    var instanceID: UUID? = nil
    let name: String
    let folderName: String
    let instanceCreatedAt: Date
    let minecraftVersion: String
    let modLoader: String
    let loaderVersion: String?
    let javaMajorVersion: Int
    let iconSymbol: String
    /// PNG своей картинки сборки; в JSON — base64. Отсутствует, если выбрана иконка-символ.
    let iconPNG: Data?
    let modCount: Int
    let mods: [Mod]
    let profile: Profile

    static func encoder() -> JSONEncoder {
        let encoder = JSONEncoder()
        encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
        encoder.dateEncodingStrategy = .iso8601
        return encoder
    }

    static func decoder() -> JSONDecoder {
        let decoder = JSONDecoder()
        decoder.dateDecodingStrategy = .iso8601
        return decoder
    }
}

extension InstanceStore {
    /// Упаковывает всю папку сборки в `~/.hako/backups/{папка}_{дата}.hakobackup` с `data.json` в корне архива.
    func backup(_ instance: GameInstance, content: InstanceContent, includeWorlds: Bool = true, destination: URL? = nil) async throws -> URL {
        if let reason = managementBlockedReason(instance) { throw InstanceFileError.message(reason) }
        guard instance.state == .ready else { throw InstanceFileError.message(String(appLocalized: "Дождитесь завершения установки сборки.")) }
        guard try !context.fetch(FetchDescriptor<GameInstance>()).contains(where: { $0.folderName.lowercased() == InstanceStorage.backupsFolder }) else {
            throw InstanceFileError.message(String(appLocalized: "Папку backups занимает сборка. Переименуйте её, чтобы сохранять резервные копии."))
        }
        let root = try storage.directory(instance.folderName)
        let backups = try destination ?? storage.directory(InstanceStorage.backupsFolder)
        let icon = try InstanceStorage.containedURL("icon.png", in: root)
        let iconPNG = instance.iconSymbol.isEmpty && FileManager.default.fileExists(atPath: icon.path) ? try Data(contentsOf: icon) : nil
        let fabric = try instance.fabricConfiguration()
        let profile = InstanceBackupManifest.Profile(
            metadataURL: instance.metadataURL, metadataSHA1: instance.metadataSHA1, argumentSource: instance.argumentSource,
            offlineMode: instance.offlineMode, offlineUsername: instance.offlineUsername, parameters: instance.parameters,
            javaExecutable: instance.javaExecutable, legacyTexturepacks: instance.legacyTexturepacks,
            fabricConfiguration: instance.modLoader == .fabric ? fabric : nil,
            fabricProfileSHA1: instance.modLoader == .fabric ? instance.fabricProfileSHA1 : nil,
            loaderProfileSHA1: instance.modLoader == .fabric ? nil : instance.fabricProfileSHA1)
        let name = instance.name, folderName = instance.folderName, createdAt = instance.createdAt, versionID = instance.versionID
        let modLoader = instance.modLoaderRaw, javaMajorVersion = instance.javaMajorVersion, iconSymbol = instance.iconSymbol
        contentBusy.insert(instance.id)
        defer { contentBusy.remove(instance.id) }
        let modsFolder = try InstanceStorage.containedURL("minecraft/mods", in: root)
        let items: [InstanceContentItem]
        do { items = try await content.list(at: modsFolder, mods: true) }
        catch { items = try await content.list(at: modsFolder, mods: true, readOrigins: false) }
        let mods = items.map { InstanceBackupManifest.Mod(file: $0.logicalName, enabled: $0.enabled, source: $0.source, projectID: $0.origin?.projectID, versionID: $0.origin?.versionID) }
        let manifest = InstanceBackupManifest(
            backupCreatedAt: Date(), instanceID: instance.id, name: name, folderName: folderName, instanceCreatedAt: createdAt,
            minecraftVersion: versionID, modLoader: modLoader, loaderVersion: fabric?.loaderVersion,
            javaMajorVersion: javaMajorVersion, iconSymbol: iconSymbol, iconPNG: iconPNG,
            modCount: mods.count, mods: mods, profile: profile)
        return try await InstanceBackup.archive(root, manifest: manifest, into: backups, includeWorlds: includeWorlds, unique: destination != nil)
    }
}

nonisolated enum InstanceBackup {
    /// Архив собирается во временный файл рядом с итоговым и появляется под своим именем только целиком.
    @concurrent static func archive(_ source: URL, manifest: InstanceBackupManifest, into backups: URL, includeWorlds: Bool, unique: Bool = false) async throws -> URL {
        let manager = FileManager.default
        if !unique { try manager.createDirectory(at: backups, withIntermediateDirectories: true) }
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyy-MM-dd_HH-mm-ss"
        let target = try InstanceBackup.archiveTarget(in: backups, filename: "\(manifest.folderName)_\(formatter.string(from: manifest.backupCreatedAt)).\(InstanceBackupManifest.fileExtension)")
        let partial = backups.appendingPathComponent(".\(UUID().uuidString).partial")
        let staging = manager.temporaryDirectory.appendingPathComponent("Hako-Backup-\(UUID().uuidString)")
        defer { try? manager.removeItem(at: partial); try? manager.removeItem(at: staging) }
        try manager.createDirectory(at: staging, withIntermediateDirectories: false)
        let data = staging.appendingPathComponent(InstanceBackupManifest.fileName)
        try InstanceBackupManifest.encoder().encode(manifest).write(to: data)
        try await zip(["-q", "-j", partial.path, data.path], in: staging)
        // -y сохраняет ссылки внутри jre.bundle ссылками, а не копиями их целей.
        var exclusions = ["data.json", "./data.json", "minecraft/.hako-running.json", ".hako-game/*"]
        if !includeWorlds {
            exclusions += ["minecraft/saves", "minecraft/saves/*"]
        }
        try await zip(["-q", "-r", "-y", partial.path, ".", "-x"] + exclusions, in: source)
        return try InstanceBackup.publish(partial, to: target, unique: unique)
    }

    /// Ожидание через terminationHandler: waitUntilExit на потоках Swift Concurrency может не вернуться.
    static func zip(_ arguments: [String], in directory: URL) async throws {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/usr/bin/zip")
        process.arguments = arguments
        process.currentDirectoryURL = directory
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        let status: Int32 = try await withCheckedThrowingContinuation { continuation in
            process.terminationHandler = { continuation.resume(returning: $0.terminationStatus) }
            do { try process.run() } catch { continuation.resume(throwing: error) }
        }
        guard status == 0 else { throw InstanceFileError.message(String(appLocalized: "Не удалось создать архив резервной копии (zip, код \(status)).")) }
    }
}

extension InstanceBackup {
    /// Never resolve the final component. A pre-existing symlink is a name collision.
    static func archiveTarget(in directory: URL, filename: String) throws -> URL {
        guard !filename.contains("/"), !filename.contains("\\"), !filename.contains("\0") else {
            throw InstanceFileError.message(String(appLocalized: "Недопустимый путь к файлу сборки."))
        }
        return directory.appendingPathComponent(filename)
    }

    /// Atomic even when another writer creates a file or symlink after zip finishes.
    static func publish(_ partial: URL, to target: URL, unique: Bool = true) throws -> URL {
        let stem = target.deletingPathExtension().lastPathComponent
        var candidate = target
        var index = 1
        while renamex_np(partial.path, candidate.path, UInt32(RENAME_EXCL)) != 0 {
            guard errno == EEXIST else { throw NSError(domain: NSPOSIXErrorDomain, code: Int(errno)) }
            guard unique else {
                throw InstanceFileError.message(String(appLocalized: "Резервная копия с таким именем уже существует. Повторите через секунду."))
            }
            index += 1
            candidate = target.deletingLastPathComponent().appendingPathComponent("\(stem) \(index).\(target.pathExtension)")
        }
        return candidate
    }
}
