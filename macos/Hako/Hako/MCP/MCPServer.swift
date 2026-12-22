import Foundation
import Observation
import Security

actor MCPSecret {
    private let backend: any HakoSessionKeychainBackend

    init(backend: any HakoSessionKeychainBackend = SecurityHakoSessionKeychainBackend(service: "com.Launcher.Hako.mcp")) {
        self.backend = backend
    }

    func token(rotate: Bool) throws -> String {
        if !rotate, let data = try backend.copySessionData() {
            guard data.count == 32 else { throw HakoSessionStoreError() }
            return data.base64EncodedString()
        }
        var bytes = [UInt8](repeating: 0, count: 32)
        guard SecRandomCopyBytes(kSecRandomDefault, bytes.count, &bytes) == errSecSuccess else { throw HakoSessionStoreError() }
        let data = Data(bytes)
        try backend.updateOrAddSessionData(data)
        return data.base64EncodedString()
    }
}

@MainActor @Observable final class MCPServer {
    static let address = "http://127.0.0.1:47821/mcp"
    private static let key = "mcpEnabled"
    private let secret = MCPSecret()
    private weak var services: HakoServices?
    private var http: MCPHTTP?
    private var tools: MCPTools?
    private var generation = UUID()
    @ObservationIgnored private var token: String?
    private(set) var enabled = false
    private(set) var ready = false
    private(set) var error: String?
    var available: Bool { services != nil }

    func start(_ services: HakoServices) {
        guard !services.startsInCharacterEditor, !services.startsInProfilePreview,
              ProcessInfo.processInfo.environment["XCODE_RUNNING_FOR_PREVIEWS"] != "1" else { return }
        self.services = services
        if services.appStorage.bool(forKey: Self.key) { setEnabled(true) }
    }

    func stop() {
        generation = UUID()
        http?.stop()
        http = nil
        tools?.active = false
        tools = nil
        ready = false
        token = nil
    }

    func setEnabled(_ value: Bool, rotate: Bool = false) {
        guard let services else { return }
        stop()
        error = nil
        enabled = value
        services.appStorage.set(value, forKey: Self.key)
        guard value else { return }
        let attempt = generation
        Task { [weak self] in
            guard let self else { return }
            do {
                let key = try await secret.token(rotate: rotate)
                guard generation == attempt else { return }
                let tools = MCPTools(services)
                self.tools = tools
                let server = try MCPHTTP(token: key) { data, headers in
                    guard tools.active else { return (503, Data()) }
                    return await MCPProtocol.respond(data, headers: headers, call: tools.call)
                }
                http = server
                server.start { [weak self] port in
                    guard let self, self.generation == attempt else { return }
                    if port == nil { self.listenFailed(); return }
                    self.token = key
                    self.ready = true
                }
            } catch {
                guard generation == attempt else { return }
                if error is HakoSessionStoreError {
                    self.error = String(appLocalized: "Не удалось прочитать или сохранить токен MCP в связке ключей.")
                } else { listenFailed() }
            }
        }
    }

    private func listenFailed() {
        stop()
        error = String(appLocalized: "Не удалось запустить MCP. Проверьте, свободен ли порт 47821.")
    }

    func configuration() -> String? {
        guard let token, ready else { return nil }
        let server: MCPObject = ["type": "http", "url": Self.address, "headers": ["Authorization": "Bearer " + token]]
        guard let data = try? JSONSerialization.data(withJSONObject: ["mcpServers": ["hako": server]],
                                                     options: [.prettyPrinted, .withoutEscapingSlashes]) else { return nil }
        return String(decoding: data, as: UTF8.self)
    }
}
