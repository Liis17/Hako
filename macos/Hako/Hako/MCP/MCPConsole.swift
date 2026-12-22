import Foundation
import Darwin

nonisolated struct MCPConsole: Sendable {
    let text: String
    let next: Int
    let total: Int
    let reset: Bool

    // Match on an ASCII projection, preserving byte positions even across multibyte characters.
    private static let secrets = try! NSRegularExpression(
        pattern: #"(?i)(?:(?:access[_-]?token|refresh[_-]?token|bearer|client[_-]?token|sessionid)["'\s:=,]+(?:bearer\s+)?|(?=eyJ[A-Za-z0-9_-]{8}))([^\s"',;\]}]+)"#
    )

    private static let authorization = try! NSRegularExpression(
        pattern: #"(?i)authorization["'\t :=,]+([^\r\n]+)"#
    )

    private static func mask(_ bytes: inout [UInt8], clipped: Bool) {
        let ascii = String(decoding: bytes.map { $0 < 128 ? $0 : 120 }, as: UTF8.self)
        if clipped {
            for i in bytes.indices {
                if [9, 10, 13, 32].contains(bytes[i]) { break }
                bytes[i] = 42
            }
        }
        for pattern in [authorization, secrets] {
            for match in pattern.matches(in: ascii, range: NSRange(location: 0, length: bytes.count)) {
                let range = match.range(at: 1)
                for i in range.location..<NSMaxRange(range) { bytes[i] = 42 }
            }
        }
    }

    static func redact(_ string: String) -> String {
        var bytes = Array(string.utf8)
        mask(&bytes, clipped: false)
        return String(decoding: bytes, as: UTF8.self)
    }

    @concurrent static func read(root: URL, offset: Int?, limit: Int, accessToken: String? = nil) async throws -> Self {
        let directory = open(root.path, O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC)
        guard directory >= 0 else { throw CocoaError(.fileReadNoPermission) }
        defer { close(directory) }
        let fd = openat(directory, "minecraft/logs/hako-launch.log", O_RDONLY | O_NOFOLLOW_ANY | O_NONBLOCK | O_CLOEXEC)
        guard fd >= 0 else {
            if errno == ENOENT { return Self(text: "", next: 0, total: 0, reset: (offset ?? 0) > 0) }
            throw CocoaError(.fileReadNoPermission)
        }
        let file = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        defer { try? file.close() }
        var statInfo = stat()
        guard fstat(fd, &statInfo) == 0, statInfo.st_mode & S_IFMT == S_IFREG, statInfo.st_nlink == 1 else {
            throw CocoaError(.fileReadNoPermission)
        }
        let total = Int(statInfo.st_size)
        let reset = (offset ?? 0) > total
        let start = reset ? 0 : offset ?? max(0, total - limit)
        let token = Data((accessToken ?? "").utf8)
        let base = max(0, start - max(8192, token.count))
        try file.seek(toOffset: UInt64(base))
        var data = try file.read(upToCount: start - base + limit + max(64, token.count)) ?? Data()
        if !token.isEmpty {
            var from = 0
            while let match = data.range(of: token, in: from..<data.count) {
                data.replaceSubrange(match, with: repeatElement(UInt8(42), count: token.count))
                from = match.upperBound
            }
        }
        var bytes = Array(data)
        mask(&bytes, clipped: base > 0)
        var lower = min(start - base, bytes.count)
        var upper = min(lower + limit, bytes.count)
        while lower < bytes.count && bytes[lower] & 0xc0 == 0x80 { lower += 1 }
        while upper > lower && upper < bytes.count && bytes[upper] & 0xc0 == 0x80 { upper -= 1 }
        if upper == lower && lower < bytes.count && offset != nil {
            throw MCPFailure("Increase max_bytes to fit the next UTF-8 character")
        }
        // A writer may have flushed only the first bytes of a scalar. Retry it at the same offset.
        if upper == bytes.count, upper > lower {
            var lead = upper - 1
            while lead > lower && bytes[lead] & 0xc0 == 0x80 { lead -= 1 }
            let width = switch bytes[lead] {
            case 0xc2...0xdf: 2
            case 0xe0...0xef: 3
            case 0xf0...0xf4: 4
            default: 1
            }
            if lead + width > upper { upper = lead }
        }
        upper = max(lower, upper)
        return Self(text: String(decoding: bytes[lower..<upper], as: UTF8.self), next: base + upper, total: total, reset: reset)
    }
}
