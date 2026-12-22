import Foundation
import Network

/// One bounded HTTP/1.1 request per TCP connection. No persistent sessions or streams.
@MainActor final class MCPHTTP {
    typealias Handler = @MainActor (Data, [String: String]) async -> (Int, Data)
    private let listener: NWListener
    private let token: String
    private let handler: Handler
    private var connections: [ObjectIdentifier: NWConnection] = [:]
    private var stopped = false

    init(token: String, port: UInt16 = 47821, handler: @escaping Handler) throws {
        self.token = token
        self.handler = handler
        let parameters = NWParameters.tcp
        parameters.requiredLocalEndpoint = .hostPort(host: .ipv4(.loopback), port: NWEndpoint.Port(rawValue: port)!)
        listener = try NWListener(using: parameters)
    }

    func start(_ state: @escaping @MainActor (UInt16?) -> Void) {
        listener.stateUpdateHandler = { [weak self] change in
            Task { @MainActor [weak self] in
                guard let self, !self.stopped else { return }
                switch change {
                case .ready: state(self.listener.port?.rawValue)
                case .failed, .waiting:
                    self.stop()
                    state(nil)
                default: break
                }
            }
        }
        listener.newConnectionHandler = { [weak self] connection in
            Task { @MainActor [weak self] in
                guard let self, !self.stopped, self.connections.count < 16 else { connection.cancel(); return }
                self.connections[ObjectIdentifier(connection)] = connection
                connection.start(queue: .main)
                self.receive(connection, Data())
                DispatchQueue.main.asyncAfter(deadline: .now() + 15) { [weak self] in
                    if self?.reading.contains(ObjectIdentifier(connection)) == true {
                        self?.close(connection)
                    }
                }
            }
        }
        listener.start(queue: .main)
    }

    private var reading = Set<ObjectIdentifier>()

    func stop() {
        stopped = true
        listener.cancel()
        for connection in connections.values { connection.cancel() }
        connections.removeAll()
        reading.removeAll()
    }

    private func close(_ connection: NWConnection) {
        reading.remove(ObjectIdentifier(connection))
        connections.removeValue(forKey: ObjectIdentifier(connection))
        connection.cancel()
    }

    private func receive(_ connection: NWConnection, _ buffer: Data) {
        reading.insert(ObjectIdentifier(connection))
        connection.receive(minimumIncompleteLength: 1, maximumLength: 16384) { [weak self] data, _, done, error in
            Task { @MainActor [weak self] in
                guard let self, self.connections[ObjectIdentifier(connection)] != nil else { return }
                guard let data, !data.isEmpty, error == nil else { self.close(connection); return }
                let bytes = buffer + data
                if let (status, body) = await self.parse(bytes, connection) {
                    self.reading.remove(ObjectIdentifier(connection))
                    self.send(connection, status, body)
                } else if done { self.close(connection) }
                else { self.receive(connection, bytes) }
            }
        }
    }

    private func parse(_ bytes: Data, _ connection: NWConnection) async -> (Int, Data)? {
        guard let boundary = bytes.range(of: Data("\r\n\r\n".utf8)) else {
            return bytes.count > 16384 ? (413, Data()) : nil
        }
        guard boundary.lowerBound <= 16384,
              let header = String(data: bytes[..<boundary.lowerBound], encoding: .ascii) else { return (400, Data()) }
        let lines = header.components(separatedBy: "\r\n")
        let request = lines[0].split(separator: " ")
        guard request.count == 3, request[2] == "HTTP/1.1" else { return (400, Data()) }
        var fields = [String: String]()
        for line in lines.dropFirst() {
            guard let colon = line.firstIndex(of: ":"), colon != line.startIndex,
                  !line.contains("\n"), !line.contains("\r") else { return (400, Data()) }
            let key = line[..<colon].lowercased()
            guard !key.contains(where: \.isWhitespace), fields[key] == nil else { return (400, Data()) }
            fields[key] = line[line.index(after: colon)...].trimmingCharacters(in: .whitespaces)
        }
        let host = "127.0.0.1:\(listener.port?.rawValue ?? 0)"
        guard fields["host"] == host, fields["origin"] == nil || fields["origin"] == "http://" + host else {
            return (403, Data())
        }
        guard fields["authorization"] == "Bearer " + token else { return (401, Data()) }
        guard request[1] == "/mcp" else { return (404, Data()) }
        guard request[0] == "POST" else { return (405, Data()) }
        guard fields["content-type"]?.lowercased().components(separatedBy: ";").first == "application/json" else {
            return (415, Data())
        }
        guard fields["transfer-encoding"] == nil, let raw = fields["content-length"],
              raw.allSatisfy(\.isNumber), let length = Int(raw) else { return (400, Data()) }
        let count = bytes.count - boundary.upperBound
        guard length <= 1048576 else {
            // Drain a bounded upload without retaining it. Closing mid-write can hide the 413 from URLSession.
            if length <= 2097152, count < length {
                await discard(connection, remaining: length - count)
            }
            return (413, Data())
        }
        guard count >= length else { return nil }
        guard count == length else { return (400, Data()) }
        reading.remove(ObjectIdentifier(connection))
        return await handler(Data(bytes.suffix(length)), fields)
    }

    private func discard(_ connection: NWConnection, remaining: Int) async {
        var left = remaining
        while left > 0 {
            let chunk = min(16384, left)
            let size: Int = await withCheckedContinuation { continuation in
                connection.receive(minimumIncompleteLength: 1, maximumLength: chunk) { data, _, _, _ in
                    continuation.resume(returning: data?.count ?? 0)
                }
            }
            guard size > 0 else { return }
            left -= size
        }
    }

    private func send(_ connection: NWConnection, _ status: Int, _ body: Data) {
        var header = "HTTP/1.1 \(status) \(status < 300 ? "OK" : "Error")\r\nConnection: close\r\nCache-Control: no-store\r\n"
        if status == 401 { header += "WWW-Authenticate: Bearer\r\n" }
        if status == 405 { header += "Allow: POST\r\n" }
        header += "Content-Type: application/json\r\nContent-Length: \(body.count)\r\n\r\n"
        connection.send(content: Data(header.utf8) + body, completion: .contentProcessed { [weak self] _ in
            Task { @MainActor [weak self] in self?.close(connection) }
        })
    }
}
