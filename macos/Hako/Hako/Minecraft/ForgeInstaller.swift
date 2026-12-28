import Foundation
import CryptoKit

/// Run only the verified upstream installer. It owns its processors and a disposable launcher profile.
nonisolated enum ForgeInstaller {
    static func installerURL(_ configuration: LoaderConfiguration, minecraft: String) throws -> URL {
        try configuration.validate(for: configuration.kind, minecraft: minecraft)
        let version = configuration.loaderVersion
        switch configuration.kind {
        case .forge:
            let id = "\(minecraft)-\(version)"
            return URL(string: "https://maven.minecraftforge.net/net/minecraftforge/forge/\(id)/forge-\(id)-installer.jar")!
        case .neoforge:
            return URL(string: "https://maven.neoforged.net/releases/net/neoforged/neoforge/\(version)/neoforge-\(version)-installer.jar")!
        default: throw ModpackError.invalidManifest
        }
    }

    @concurrent static func install(_ configuration: LoaderConfiguration, minecraft: String, root: URL,
                                   java: URL, session: URLSession) async throws -> Data {
        let url = try installerURL(configuration, minecraft: minecraft)
        let manager = FileManager.default
        let workspace = manager.temporaryDirectory.appendingPathComponent("Hako-\(UUID().uuidString)")
        try manager.createDirectory(at: workspace, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        defer { try? manager.removeItem(at: workspace) }

        let (checksum, receipt) = try await session.data(from: URL(string: url.absoluteString + ".sha1")!)
        try check(receipt)
        guard let hash = String(decoding: checksum, as: UTF8.self).split(whereSeparator: \.isWhitespace).first,
              hash.count == 40, hash.allSatisfy(\.isHexDigit) else { throw ModpackError.invalidManifest }
        let (temporary, response) = try await session.download(from: url)
        defer { try? manager.removeItem(at: temporary) }
        try check(response)
        guard try MojangIntegrity.validFile(temporary, download: .init(url: url, sha1: String(hash))) else {
            throw ModpackError.damagedFile(url.lastPathComponent)
        }
        let installer = workspace.appendingPathComponent("installer.jar")
        try manager.moveItem(at: temporary, to: installer)
        let bytes = try await FabricClient.archiveEntry("version.json", in: installer, limit: 16 << 20)
        let profile = try JSONDecoder().decode(LoaderProfile.self, from: bytes)
        try profile.validate(minecraft: minecraft)
        guard profile.id == configuration.kind.profileID(minecraft: minecraft, version: configuration.loaderVersion) else {
            throw ModpackError.invalidManifest
        }

        // Never let an installer use user profiles, imported libraries, or another instance.
        let base = "versions/\(minecraft)"
        try manager.createDirectory(at: workspace.appendingPathComponent(base), withIntermediateDirectories: true)
        for ext in ["jar", "json"] {
            let path = "\(base)/\(minecraft).\(ext)"
            try manager.copyItem(at: InstanceStorage.containedURL("minecraft/" + path, in: root),
                                 to: workspace.appendingPathComponent(path))
        }
        try Data(#"{"profiles":{}}"#.utf8).write(to: workspace.appendingPathComponent("launcher_profiles.json"))
        try await run(java: java, installer: installer, workspace: workspace)
        let installed = workspace.appendingPathComponent("versions/\(profile.id)/\(profile.id).json")
        guard manager.fileExists(atPath: installed.path) else { throw failure }
        for library in profile.libraries {
            let path = try library.path
            let file = try InstanceStorage.containedURL("libraries/" + path, in: workspace)
            guard let sha1 = library.sha1, try MojangIntegrity.validFile(file, download: .init(url: file, sha1: sha1, size: library.size)) else {
                throw ModpackError.damagedFile(path)
            }
        }

        // Some processors produce extra JARs not listed in version.json (e.g. the NeoForge patched client).
        try publishLibraries(from: workspace.appendingPathComponent("libraries"), root: root)
        return bytes
    }

    // URL enumerators may expand /var to /private/var. Build paths from actual child names.
    static func publishLibraries(from folder: URL, root: URL, prefix: String = "minecraft/libraries") throws {
        let manager = FileManager.default
        let keys: Set<URLResourceKey> = [.isRegularFileKey, .isSymbolicLinkKey, .isDirectoryKey]
        for file in try manager.contentsOfDirectory(at: folder, includingPropertiesForKeys: Array(keys)) {
            try Task.checkCancellation()
            let values = try file.resourceValues(forKeys: keys)
            guard values.isSymbolicLink != true else { throw ModpackError.unsafePath }
            let path = prefix + "/" + file.lastPathComponent
            if values.isDirectory == true {
                try publishLibraries(from: file, root: root, prefix: path)
                continue
            }
            guard values.isRegularFile == true else { throw ModpackError.unsafePath }
            let target = try InstanceStorage.containedURL(path, in: root)
            try manager.createDirectory(at: target.deletingLastPathComponent(), withIntermediateDirectories: true)
            if manager.fileExists(atPath: target.path) {
                _ = try manager.replaceItemAt(target, withItemAt: file)
            } else { try manager.moveItem(at: file, to: target) }
        }
    }

    private static func check(_ response: URLResponse) throws {
        guard let http = response as? HTTPURLResponse, http.url?.scheme == "https" else { throw failure }
        guard http.statusCode == 200 else { throw MojangError.http(http.statusCode) }
    }

    private static var failure: MojangError {
        .invalid(String(appLocalized: "Не удалось установить загрузчик модов. Проверьте подключение и повторите установку."))
    }

    private static func run(java: URL, installer: URL, workspace: URL) async throws {
        let process = Process()
        process.executableURL = java
        process.currentDirectoryURL = workspace
        process.environment = ["HOME": workspace.path, "PATH": "/usr/bin:/bin", "TMPDIR": workspace.path]
        process.arguments = ["-Djava.awt.headless=true", "-Duser.home=\(workspace.path)", "-Djava.io.tmpdir=\(workspace.path)",
                             "-jar", installer.path, "--installClient", workspace.path]
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        try Task.checkCancellation()
        try process.run()
        let deadline = ContinuousClock.now + .seconds(900)
        while process.isRunning {
            if Task.isCancelled || ContinuousClock.now >= deadline {
                process.terminate()
                // Cleanup must still wait asynchronously if the installation task was cancelled.
                await Task.detached {
                    let grace = ContinuousClock.now + .seconds(1)
                    while process.isRunning && ContinuousClock.now < grace {
                        try? await Task.sleep(for: .milliseconds(50))
                    }
                    if process.isRunning { kill(process.processIdentifier, SIGKILL) }
                    while process.isRunning { try? await Task.sleep(for: .milliseconds(50)) }
                }.value
                try Task.checkCancellation()
                throw URLError(.timedOut)
            }
            try? await Task.sleep(for: .milliseconds(150))
        }
        try Task.checkCancellation()
        guard process.terminationStatus == 0 else { throw failure }
    }
}
