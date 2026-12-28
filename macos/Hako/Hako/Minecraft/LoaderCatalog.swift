import Foundation

extension ModLoader {
    nonisolated func supports(_ minecraft: String) -> Bool {
        guard isForge else { return true }
        guard minecraft.range(of: #"^\d+\.\d+(\.\d+)?\z"#, options: .regularExpression) != nil else { return false }
        return minecraft.compare(self == .forge ? "1.20.1" : "1.20.2", options: .numeric) != .orderedAscending
    }

    // 1.21 -> 21.0.x, 1.21.1 -> 21.1.x, 26.1 -> 26.1.0.x.
    nonisolated static func neoVersions(_ metadata: String, minecraft: String) -> [String] {
        guard ModLoader.neoforge.supports(minecraft) else { return [] }
        var parts = minecraft.components(separatedBy: ".")
        if parts.count == 2 { parts.append("0") }
        if parts.first == "1" { parts.removeFirst() }
        let prefix = parts.joined(separator: ".") + "."
        return metadata.components(separatedBy: "<version>").dropFirst().compactMap {
            guard let end = $0.range(of: "</version>") else { return nil }
            let value = String($0[..<end.lowerBound])
            guard value.hasPrefix(prefix), !value.contains("+"), LoaderConfiguration.validVersion(value) else { return nil }
            return value
        }
    }
}

extension FabricClient {
    func additionalVersions(minecraft: String, kind: ModLoader) async throws -> [LoaderVersion] {
        guard kind.supports(minecraft) else { return [] }
        let versions: [String]
        var recommended: String?
        switch kind {
        case .forge:
            struct Promotions: Decodable { let promos: [String: String] }
            let base = URL(string: "https://files.minecraftforge.net/net/minecraftforge/forge/")!
            async let promotions = data(base.appendingPathComponent("promotions_slim.json"))
            let catalog = try await data(base.appendingPathComponent("maven-metadata.json"))
            let entries = try JSONDecoder().decode([String: [String]].self, from: catalog)[minecraft] ?? []
            let prefix = minecraft + "-"
            versions = entries.filter { $0.hasPrefix(prefix) }.map { String($0.dropFirst(prefix.count)) }
            recommended = try? await JSONDecoder().decode(Promotions.self, from: promotions).promos[minecraft + "-recommended"]
        case .neoforge:
            let xml = try await data(URL(string: "https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml")!)
            versions = ModLoader.neoVersions(String(decoding: xml, as: UTF8.self), minecraft: minecraft)
        case .quilt:
            struct Entry: Decodable { struct Loader: Decodable { let version: String }; let loader: Loader }
            let url = URL(string: "https://meta.quiltmc.org/v3/versions/loader")!.appendingPathComponent(minecraft)
            do {
                let entries = try await JSONDecoder().decode([Entry].self, from: data(url))
                versions = entries.map(\.loader.version)
            } catch MojangError.http(404) { return [] }
        default: return []
        }
        try Task.checkCancellation()
        let sorted = Set(versions.filter(LoaderConfiguration.validVersion)).sorted {
            $0.compare($1, options: .numeric) == .orderedDescending
        }
        let preferred = recommended.flatMap { sorted.contains($0) ? $0 : nil } ?? sorted.first { !$0.contains("-") }
        return sorted.map { LoaderVersion(version: $0, stable: !$0.contains("-"), recommendation: $0 == preferred) }
    }
}
