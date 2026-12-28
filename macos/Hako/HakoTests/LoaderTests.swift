import Foundation
import Testing

struct LoaderTests {
    @Test func catalogSeparatesGameLines() {
        let xml = ["21.0.1", "21.1.2", "21.10.2", "26.1.0.0-alpha.1+snapshot-1", "26.1.0.1", "26.1.2.130"]
            .map { "<version>\($0)</version>" }.joined()
        #expect(ModLoader.neoVersions(xml, minecraft: "1.21") == ["21.0.1"])
        #expect(ModLoader.neoVersions(xml, minecraft: "1.21.1") == ["21.1.2"])
        #expect(ModLoader.neoVersions(xml, minecraft: "26.1") == ["26.1.0.1"])
        #expect(ModLoader.neoVersions(xml, minecraft: "26.1.2") == ["26.1.2.130"])
        #expect(!ModLoader.neoforge.supports("1.20.1"))
        #expect(ModLoader.forge.supports("1.20.1"))
        #expect(!ModLoader.forge.supports("1.20.1-pre1"))
    }

    @Test func legacyConfigurationStaysFabric() throws {
        let configuration = try JSONDecoder().decode(LoaderConfiguration.self, from: Data(#"{"loaderVersion":"0.19.5"}"#.utf8))
        try configuration.validate(for: .fabric, minecraft: "1.21.1")
        #expect(throws: ModpackError.self) { try configuration.validate(for: .quilt, minecraft: "1.21.1") }
        #expect(throws: ModpackError.self) {
            try ForgeInstaller.installerURL(.init(loaderVersion: "47.0/../../other", api: nil, kind: .forge), minecraft: "1.20.1")
        }
    }

    @Test func liveClientsWhenRequested() async throws {
        guard let path = ProcessInfo.processInfo.environment["HAKO_TEST_LOADERS"] else { return }
        let client = MojangClient(), loaders = FabricClient()
        let catalog = try await client.catalog()
        let game = try #require(catalog.versions.first { $0.id == "26.1.2" })
        let base = try await client.prepare(game)
        for kind in [ModLoader.forge, .neoforge, .quilt] {
            let root = URL(fileURLWithPath: path).appendingPathComponent("Test \(kind.title)")
            let versions = try await loaders.loaderVersions(minecraft: game.id, kind: kind)
            let version = try #require(versions.first { $0.stable })
            let configuration = LoaderConfiguration(loaderVersion: version.version, api: nil, kind: kind)
            let result = try await MinecraftInstaller(client: client, fabricClient: loaders).install(game, at: root, fabric: configuration) { _ in }
            let profile = try LoaderProfile.installed(root: root, minecraft: game.id, sha1: result.fabricProfileSHA1, kind: kind)
            #expect(profile.id == kind.profileID(minecraft: game.id, version: version.version))
            let plan = try MinecraftLaunchPlan.build(manifest: base.manifest, root: root,
                executable: root.appendingPathComponent("java/\(result.javaExecutable)"), identity: .offline(name: "HakoSmoke"),
                source: .mojang, parameters: InstanceParameters(), fabric: profile)
            let log = root.appendingPathComponent("smoke.log")
            try Data().write(to: log)
            let handle = try FileHandle(forWritingTo: log)
            defer { try? handle.close() }
            let process = Process()
            process.executableURL = plan.executable
            process.arguments = ["-Duser.home=\(root.path)"] + plan.arguments
            process.currentDirectoryURL = plan.workingDirectory
            process.standardOutput = handle
            process.standardError = handle
            try process.run()
            defer { if process.isRunning { kill(process.processIdentifier, SIGKILL) }; process.waitUntilExit() }
            let deadline = Date().addingTimeInterval(100)
            var ready = false
            while process.isRunning && Date() < deadline {
                let text = try String(contentsOf: log, encoding: .utf8)
                if text.contains("OpenAL initialized") || text.contains("textures/atlas") { ready = true; break }
                try await Task.sleep(for: .milliseconds(500))
            }
            #expect(ready, "Launch failed for \(kind.title) \(version.version)")
        }
    }
}
