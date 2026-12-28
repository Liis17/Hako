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

    @Test func installerPreservesRelativeLibraryPaths() throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: root) }
        let source = root.appendingPathComponent("installer/libraries")
        try FileManager.default.createDirectory(at: source.appendingPathComponent("group/name"), withIntermediateDirectories: true)
        let file = "group/name/bootstrap.jar"
        try Data([1, 2, 3]).write(to: source.appendingPathComponent(file))
        try ForgeInstaller.publishLibraries(from: source, root: root)
        #expect(try Data(contentsOf: root.appendingPathComponent("minecraft/libraries/" + file)) == Data([1, 2, 3]))
    }

    @Test func dependencyRangesRespectSidesAndFamilies() {
        let data = Data("""
        modLoader="javafml"
        loaderVersion="[4,)"
        [[mods]]
        displayName="A Mod"
        logoFile="icon.png"
        [[dependencies.a]]
        modId="minecraft"
        versionRange="[1.21,1.22)"
        [[dependencies.a]]
        modId="neoforge"
        versionRange="[21.1.20,)"
        [[dependencies.a]]
        modId="minecraft"
        side="SERVER"
        versionRange="[1.19]"
        """.utf8)
        let mod = ModMetadata.forge(data, kind: .neoforge, minecraft: "1.21.1", loader: "21.1.20")
        #expect(mod.name == "A Mod" && mod.icon == "icon.png" && mod.compatible == true)
        #expect(ModMetadata.forge(data, kind: .neoforge, minecraft: "1.21.1", loader: "21.1.9").compatible == false)
        #expect(ModMetadata.forge(data, kind: .forge, minecraft: "1.21.1", loader: "52.1.0").compatible == false)
        #expect(ModMetadata.maven("[1.21,1.22)", contains: "1.22") == false)
        #expect(ModMetadata.maven("[1.21]", contains: "1.21.0") == true)
        #expect(ModMetadata.maven("[1.21,1.22),[26.1,)", contains: "1.21") == nil)
    }

    @Test func quiltUsesItsOwnLoaderRequirements() {
        let data = Data(#"{"quilt_loader":{"metadata":{"name":"Q"},"depends":[{"id":"minecraft","versions":">=1.21"},{"id":"quilt_loader","versions":">=0.29"}]}}"#.utf8)
        #expect(ModMetadata.quilt(data, minecraft: "1.21.1", loader: "0.30", java: 21)?.compatible == true)
        #expect(ModMetadata.quilt(data, minecraft: "1.21.1", loader: "0.28", java: 21)?.compatible == false)
    }

    @Test func forgeIgnoreListNamesTheActualBaseJar() throws {
        let base = try JSONDecoder().decode(MinecraftVersionManifest.self, from: Data(#"{"id":"1.20.1","mainClass":"game","arguments":{"jvm":["-cp","${classpath}"],"game":["--version","${version_name}"]},"libraries":[],"downloads":{}}"#.utf8))
        let profile = try JSONDecoder().decode(LoaderProfile.self, from: Data(#"{"id":"1.20.1-forge-47.4.32","inheritsFrom":"1.20.1","mainClass":"bootstrap","libraries":[],"arguments":{"jvm":["-DignoreList=forge-,${version_name}.jar"]}}"#.utf8))
        let root = FileManager.default.temporaryDirectory
        let plan = try MinecraftLaunchPlan.build(manifest: base, root: root, executable: root.appendingPathComponent("java"),
            identity: .offline(name: "Test"), source: .mojang, parameters: InstanceParameters(), fabric: profile)
        #expect(plan.arguments.contains("-DignoreList=forge-,1.20.1.jar"))
        #expect(plan.arguments.contains("1.20.1-forge-47.4.32"))
    }

    @Test func liveClientsWhenRequested() async throws {
        guard let path = ProcessInfo.processInfo.environment["HAKO_TEST_LOADERS"] else { return }
        let client = MojangClient(), loaders = FabricClient()
        let catalog = try await client.catalog()
        let gameID = ProcessInfo.processInfo.environment["HAKO_TEST_MINECRAFT"] ?? "26.1.2"
        let game = try #require(catalog.versions.first { $0.id == gameID })
        let only = ProcessInfo.processInfo.environment["HAKO_TEST_LOADER"]
        for kind in [ModLoader.forge, .neoforge, .quilt] where kind.supports(gameID) && (only == nil || only == kind.rawValue) {
            let root = URL(fileURLWithPath: path).appendingPathComponent("Test \(kind.title)")
            let versions = try await loaders.loaderVersions(minecraft: game.id, kind: kind)
            let version = try #require(versions.first { $0.recommended })
            let configuration = LoaderConfiguration(loaderVersion: version.version, api: nil, kind: kind)
            let result = try await MinecraftInstaller(client: client, fabricClient: loaders).install(game, at: root, fabric: configuration) { _ in }
            let profile = try LoaderProfile.installed(root: root, minecraft: game.id, sha1: result.fabricProfileSHA1, kind: kind)
            #expect(profile.id == kind.profileID(minecraft: game.id, version: version.version))
            let plan = try await GameLaunchCoordinator.prepare(.init(root: root, version: game.id, sha1: game.sha1,
                executable: root.appendingPathComponent("java/\(result.javaExecutable)"), identity: .offline(name: "HakoSmoke"),
                source: .mojang, parameters: InstanceParameters(), clientID: "", fabric: configuration, fabricProfileSHA1: result.fabricProfileSHA1))
            let log = root.appendingPathComponent("smoke.log")
            try Data().write(to: log)
            let handle = try FileHandle(forWritingTo: log)
            defer { try? handle.close() }
            let process = Process()
            process.executableURL = try await GameAppBundle.prepare(java: plan.executable, in: root)
            var environment = JavaLaunchValidation.environment()
            environment["HOME"] = root.path
            environment["TMPDIR"] = root.path
            process.environment = environment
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
