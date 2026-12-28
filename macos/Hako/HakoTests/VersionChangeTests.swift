import Foundation
import SwiftData
import Testing

@MainActor struct VersionChangeTests {
    private struct Fixture {
        let root: URL
        let container: ModelContainer
        let installations: InstallationCoordinator
        let controller: InstanceContentController
        let instance: GameInstance
    }

    private func fixture() throws -> Fixture {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString)
        let container = try ModelContainer(for: HakoSchema.schema, configurations: ModelConfiguration(isStoredInMemoryOnly: true))
        let installations = InstallationCoordinator(context: container.mainContext, storage: .init(root: root))
        var draft = InstanceDraft(); draft.name = "Versions"
        let instance = try installations.store.create(draft, versionID: "1.20.4", metadataURL: "https://fixtures.test/1.20.4.json", metadataSHA1: "old", javaMajorVersion: 17)
        instance.state = .ready
        return .init(root: root, container: container, installations: installations, controller: InstanceContentController(installations: installations), instance: instance)
    }

    private func manifest(_ id: String, java: Int, legacy: Bool = false) throws -> MinecraftVersionManifest {
        let assets = legacy ? #","assets":"pre-1.6""# : ""
        let json = #"{"id":"\#(id)","downloads":{},"libraries":[],"javaVersion":{"component":"java-runtime","majorVersion":\#(java)}\#(assets)}"#
        return try JSONDecoder().decode(MinecraftVersionManifest.self, from: Data(json.utf8))
    }

    private func version(_ id: String) -> MinecraftVersion {
        MinecraftVersion(id: id, type: "release", url: URL(string: "https://fixtures.test/\(id).json")!, sha1: "new")
    }

    @Test func versionChangeQueuesReinstallAndResetsJavaAndModpackPlan() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.root) }
        let root = try fixture.installations.store.storage.directory(fixture.instance.folderName)
        try Data("runtime".utf8).write(to: root.appendingPathComponent("java/old-runtime"))
        try Data("{}".utf8).write(to: root.appendingPathComponent(ModpackPlan.filename))

        let plan = try await fixture.controller.planVersionChange(fixture.instance, version: version("1.21.1"), manifest: manifest("1.21.1", java: 21), loader: nil)
        defer { plan.discard() }
        #expect(!plan.hasIncompatible)
        _ = try await fixture.controller.applyVersionChange(plan, to: fixture.instance, action: .disable)

        #expect(fixture.instance.versionID == "1.21.1")
        #expect(fixture.instance.metadataURL == "https://fixtures.test/1.21.1.json")
        #expect(fixture.instance.metadataSHA1 == "new")
        #expect(fixture.instance.javaMajorVersion == 21)
        #expect(fixture.instance.state == .queued)
        #expect(try FileManager.default.contentsOfDirectory(atPath: root.appendingPathComponent("java").path).isEmpty)
        #expect(!FileManager.default.fileExists(atPath: root.appendingPathComponent(ModpackPlan.filename).path))
        #expect(!fixture.installations.store.contentBusy.contains(fixture.instance.id))
    }

    @Test func changingNeoForgeVersionPreservesFamilyAndRejectsForge() throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.root) }
        let store = fixture.installations.store
        var draft = InstanceDraft()
        draft.name = "NeoForge"
        draft.modLoader = .neoforge
        draft.fabricConfiguration = .init(loaderVersion: "21.1.200", api: nil, kind: .neoforge)
        let game = version("1.21.1")
        let instance = try store.create(draft, versionID: game.id, metadataURL: game.url.absoluteString, metadataSHA1: game.sha1, javaMajorVersion: 21)
        instance.state = .ready
        instance.fabricProfileSHA1 = "previous"
        #expect(throws: ModpackError.self) {
            try store.changeVersion(instance, to: game, javaMajorVersion: 21, fabric: .init(loaderVersion: "52.1.22", api: nil, kind: .forge))
        }
        #expect(instance.state == .ready && instance.fabricProfileSHA1 == "previous")
        try store.changeVersion(instance, to: game, javaMajorVersion: 21, fabric: .init(loaderVersion: "21.1.269", api: nil, kind: .neoforge))
        let updated = try #require(try instance.fabricConfiguration())
        #expect(updated.kind == .neoforge && updated.loaderVersion == "21.1.269")
        #expect(instance.state == .queued && instance.fabricProfileSHA1 == nil)
    }

    @Test func versionChangeRejectsUnchangedLegacyAndStaleTargets() async throws {
        let fixture = try fixture()
        defer { try? FileManager.default.removeItem(at: fixture.root) }
        await #expect(throws: InstanceFileError.self) {
            _ = try await fixture.controller.planVersionChange(fixture.instance, version: version("1.20.4"), manifest: manifest("1.20.4", java: 17), loader: nil)
        }
        await #expect(throws: InstanceFileError.self) {
            _ = try await fixture.controller.planVersionChange(fixture.instance, version: version("1.5.2"), manifest: manifest("1.5.2", java: 8, legacy: true), loader: nil)
        }
        let plan = try await fixture.controller.planVersionChange(fixture.instance, version: version("1.21.1"), manifest: manifest("1.21.1", java: 21), loader: nil)
        defer { plan.discard() }
        fixture.instance.versionID = "1.20.6"
        await #expect(throws: InstanceFileError.self) {
            _ = try await fixture.controller.applyVersionChange(plan, to: fixture.instance, action: .remove)
        }
        #expect(fixture.instance.state == .ready)
    }
}
