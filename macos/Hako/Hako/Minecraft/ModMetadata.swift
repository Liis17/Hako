import Foundation

/// Best-effort inspection only. Unknown constraints must not disable a local mod.
nonisolated struct ModMetadata: Sendable {
    var name: String?
    var version: String?
    var icon: String?
    var compatible: Bool?

    static func read(_ file: URL, kind: ModLoader, minecraft: String = "", loader: String = "", java: Int = 0) async -> Self? {
        func entry(_ path: String) async -> Data? {
            try? await FabricClient.archiveEntry(path, in: file, limit: 1_048_576)
        }
        if kind.isForge {
            if kind == .neoforge, let data = await entry("META-INF/neoforge.mods.toml") {
                return forge(data, kind: kind, minecraft: minecraft, loader: loader)
            }
            // Early NeoForge versions also used META-INF/mods.toml.
            if let data = await entry("META-INF/mods.toml") {
                return forge(data, kind: kind, minecraft: minecraft, loader: loader)
            }
            if kind == .forge, await entry("META-INF/neoforge.mods.toml") != nil { return Self(compatible: false) }
            if await entry("fabric.mod.json") != nil { return Self(compatible: false) }
            if await entry("quilt.mod.json") != nil { return Self(compatible: false) }
            return nil
        }
        if kind == .quilt, let data = await entry("quilt.mod.json") {
            return quilt(data, minecraft: minecraft, loader: loader, java: java)
        }
        guard let data = await entry("fabric.mod.json") else {
            if kind == .quilt {
                if await entry("META-INF/neoforge.mods.toml") != nil { return Self(compatible: false) }
                if await entry("META-INF/mods.toml") != nil { return Self(compatible: false) }
            }
            return nil
        }
        guard let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return nil }
        var result = Self(name: json["name"] as? String, version: json["version"] as? String, icon: json["icon"] as? String)
        if let sizes = json["icon"] as? [String: String] {
            let icons = sizes.compactMap { key, path in Int(key).map { ($0, path) } }.filter { $0.0 > 0 }.sorted { $0.0 < $1.0 }
            result.icon = (icons.first { $0.0 >= 80 } ?? icons.last)?.1
        }
        if let metadata = try? JSONDecoder().decode(FabricModMetadata.self, from: data) {
            if kind == .fabric, !loader.isEmpty, (try? metadata.depends?["fabricloader"]?.matches(loader)) == false {
                result.compatible = false
            } else if java > 0, (try? metadata.depends?["java"]?.matches(String(java))) == false {
                result.compatible = false
            } else {
                result.compatible = try? metadata.depends?["minecraft"]?.matches(minecraft)
            }
        }
        return result
    }

    static func quilt(_ data: Data, minecraft: String, loader: String, java: Int) -> Self? {
        guard let json = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
              let info = json["quilt_loader"] as? [String: Any] else { return nil }
        let meta = info["metadata"] as? [String: Any]
        var result = Self(name: meta?["name"] as? String, version: info["version"] as? String, icon: meta?["icon"] as? String)
        for case let rule as [String: Any] in info["depends"] as? [Any] ?? [] {
            guard let id = rule["id"] as? String, let range = rule["versions"] as? String,
                  rule["unless"] == nil, rule["optional"] as? Bool != true,
                  let value = ["minecraft": minecraft, "quilt_loader": loader, "java": java > 0 ? String(java) : ""][id],
                  !value.isEmpty, let matches = try? FabricVersionPredicate(range).matches(value) else { continue }
            if !matches { result.compatible = false; break }
            if id == "minecraft" { result.compatible = true }
        }
        return result
    }

    /// Only simple scalar declarations in [[mods]] and [[dependencies.<id>]] are relevant.
    /// loaderVersion at the top level refers to the language provider, not the Forge build.
    static func forge(_ data: Data, kind: ModLoader, minecraft: String, loader: String) -> Self {
        var result = Self(), section = "", fields: [String: String] = [:]
        var multiline: String?
        func finish() {
            if section == "[[mods]]", result.name == nil {
                result.name = fields["displayName"] ?? fields["modId"]
                result.icon = fields["logoFile"]
                if let version = fields["version"], !version.contains("$") { result.version = version }
            }
            guard section.hasPrefix("[[dependencies."), fields["mandatory"] != "false",
                  fields["type", default: "required"] == "required", fields["side"] != "SERVER",
                  let id = fields["modId"], result.compatible != false else { return }
            if (id == "forge" || id == "neoforge") && id != kind.rawValue {
                result.compatible = false
                return
            }
            guard let value = ["minecraft": minecraft, kind.rawValue: loader][id],
                  let range = fields["versionRange"], let matches = maven(range, contains: value) else { return }
            if !matches || id == "minecraft" { result.compatible = matches }
        }
        for raw in String(decoding: data, as: UTF8.self).split(whereSeparator: \.isNewline) {
            let line = raw.trimmingCharacters(in: .whitespaces)
            if let marker = multiline {
                if line.contains(marker) { multiline = nil }
                continue
            }
            if line.hasPrefix("[") {
                finish()
                fields.removeAll(keepingCapacity: true)
                section = String(line.prefix { $0 != "#" }).trimmingCharacters(in: .whitespaces)
                continue
            }
            guard !line.hasPrefix("#"), let separator = line.firstIndex(of: "=") else { continue }
            let key = line[..<separator].trimmingCharacters(in: .whitespaces)
            let value = line[line.index(after: separator)...].trimmingCharacters(in: .whitespaces)
            let marker = String(value.prefix(3))
            if marker == "\"\"\"" || marker == "'''" {
                if !value.dropFirst(3).contains(marker) { multiline = marker }
            } else if let quote = value.first, quote == "\"" || quote == "'" {
                fields[key] = String(value.dropFirst().prefix { $0 != quote })
            } else if key == "mandatory" {
                fields[key] = String(value.prefix { $0.isLetter })
            }
        }
        finish()
        return result
    }

    /// Numeric Maven intervals, including open bounds and exact [x]. Unions and qualifiers are unknown.
    static func maven(_ range: String, contains value: String) -> Bool? {
        guard let start = range.first, let end = range.last, "[(".contains(start), "])".contains(end) else { return nil }
        let bounds = range.dropFirst().dropLast().components(separatedBy: ",").map { $0.trimmingCharacters(in: .whitespaces) }
        func numbers(_ raw: String) -> [Int]? {
            let parts = raw.components(separatedBy: ".")
            let numeric = parts.compactMap(Int.init)
            guard !raw.isEmpty, parts.count == numeric.count else { return nil }
            return numeric
        }
        guard let current = numbers(value), bounds.count == 2 || (bounds.count == 1 && start == "[" && end == "]") else { return nil }
        for (i, bound) in bounds.enumerated() where !bound.isEmpty {
            guard let other = numbers(bound) else { return nil }
            let count = max(current.count, other.count)
            let lhs = current + Array(repeating: 0, count: count - current.count)
            let rhs = other + Array(repeating: 0, count: count - other.count)
            if bounds.count == 1 { return lhs == rhs }
            if i == 0 && (lhs.lexicographicallyPrecedes(rhs) || lhs == rhs && start == "(") { return false }
            if i == 1 && (rhs.lexicographicallyPrecedes(lhs) || lhs == rhs && end == ")") { return false }
        }
        return true
    }
}
