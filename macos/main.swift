import AppKit
import Darwin

final class DiscordPresence {
    private var connection: Int32 = -1
    private var published: Int?

    func update(started: Int?) -> String {
        guard let started else {
            if connection >= 0 && published != nil {
                _ = sendFrame(1, [
                    "cmd": "SET_ACTIVITY",
                    "args": ["pid": Int(getpid()), "activity": NSNull()],
                    "nonce": UUID().uuidString
                ])
            }
            disconnect()
            return "Codex закрыт или публикация на паузе"
        }
        if connection < 0 && !connect() { return "Ожидание Discord" }

        var buffer = [UInt8](repeating: 0, count: 8192)
        // Drain Discord's responses and detect a restart without blocking the menu.
        let received = buffer.withUnsafeMutableBytes {
            recv(connection, $0.baseAddress, $0.count, Int32(MSG_DONTWAIT))
        }
        if received == 0 || (received < 0 && errno != EAGAIN && errno != EWOULDBLOCK) {
            disconnect()
            return "Переподключение к Discord"
        }
        if published != started {
            let activity: [String: Any] = [
                "details": "Codex открыт",
                "timestamps": ["start": started]
            ]
            guard sendFrame(1, [
                "cmd": "SET_ACTIVITY",
                "args": ["pid": Int(getpid()), "activity": activity],
                "nonce": UUID().uuidString
            ]) else {
                disconnect()
                return "Переподключение к Discord"
            }
            published = started
        }
        return "Запрос активности отправлен в Discord"
    }

    private func connect() -> Bool {
        let environment = ProcessInfo.processInfo.environment
        let directories = [environment["XDG_RUNTIME_DIR"], environment["TMPDIR"],
                           environment["TMP"], environment["TEMP"], NSTemporaryDirectory(), "/tmp"]
        var tried = Set<String>()
        for directory in directories.compactMap({ $0 }).filter({ !$0.isEmpty }) {
            for index in 0..<10 {
                let path = URL(fileURLWithPath: directory).appendingPathComponent("discord-ipc-\(index)").path
                guard tried.insert(path).inserted else { continue }
                var address = sockaddr_un()
                let bytes = path.utf8CString
                guard bytes.count <= MemoryLayout.size(ofValue: address.sun_path) else { continue }
                address.sun_len = UInt8(MemoryLayout<sockaddr_un>.size)
                address.sun_family = sa_family_t(AF_UNIX)
                withUnsafeMutableBytes(of: &address.sun_path) { storage in
                    for (offset, byte) in bytes.enumerated() { storage[offset] = UInt8(bitPattern: byte) }
                }
                let fd = socket(AF_UNIX, SOCK_STREAM, 0)
                guard fd >= 0 else { continue }
                var noSigPipe: Int32 = 1
                var timeout = timeval(tv_sec: 1, tv_usec: 0)
                guard setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size)) == 0,
                      setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &timeout, socklen_t(MemoryLayout<timeval>.size)) == 0 else {
                    close(fd)
                    continue
                }
                let result = withUnsafePointer(to: &address) {
                    $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                        Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_un>.size))
                    }
                }
                if result == 0 {
                    connection = fd
                    if sendFrame(0, ["v": 1, "client_id": "1576673497202163781"]) { return true }
                    disconnect()
                } else {
                    close(fd)
                }
            }
        }
        return false
    }

    private func sendFrame(_ opcode: UInt32, _ payload: [String: Any]) -> Bool {
        guard let body = try? JSONSerialization.data(withJSONObject: payload) else { return false }
        var header = [opcode.littleEndian, UInt32(body.count).littleEndian]
        var frame = header.withUnsafeMutableBytes { Data($0) }
        frame.append(body)
        return frame.withUnsafeBytes { bytes in
            guard let base = bytes.baseAddress else { return false }
            var offset = 0
            while offset < bytes.count {
                let count = send(connection, base.advanced(by: offset), bytes.count - offset, 0)
                if count < 0 && errno == EINTR { continue }
                guard count > 0 else { return false }
                offset += count
            }
            return true
        }
    }

    private func disconnect() {
        if connection >= 0 { close(connection) }
        connection = -1
        published = nil
    }
}

final class MenuApp: NSObject, NSApplicationDelegate {
    private let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
    private let status = NSMenuItem(title: "Проверка Discord", action: nil, keyEquivalent: "")
    private let toggle = NSMenuItem(title: "Пауза Discord RPC", action: nil, keyEquivalent: "")
    private let rpc = DiscordPresence()
    private let queue = DispatchQueue(label: "CodexTool.Discord")
    private var paused = UserDefaults.standard.bool(forKey: "discordPaused")
    private var timer: Timer?

    func applicationDidFinishLaunching(_ notification: Notification) {
        item.button?.title = "Codex RPC"
        let menu = NSMenu()
        menu.addItem(status)
        toggle.target = self
        toggle.action = #selector(togglePause)
        menu.addItem(toggle)
        menu.addItem(.separator())
        menu.addItem(withTitle: "Выйти", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        item.menu = menu
        refresh()
        timer = Timer.scheduledTimer(withTimeInterval: 3, repeats: true) { [weak self] _ in self?.refresh() }
    }

    @objc private func togglePause() {
        paused.toggle()
        UserDefaults.standard.set(paused, forKey: "discordPaused")
        refresh()
    }

    private func refresh() {
        toggle.state = paused ? .on : .off
        let codex = NSWorkspace.shared.runningApplications.first {
            $0.bundleIdentifier == "com.openai.codex" || $0.bundleURL?.lastPathComponent == "Codex.app"
        }
        let started = paused ? nil : codex?.launchDate.map { Int($0.timeIntervalSince1970) }
        queue.async { [weak self] in
            guard let self else { return }
            let message = self.rpc.update(started: started)
            DispatchQueue.main.async { self.status.title = message }
        }
    }
}

let app = NSApplication.shared
let delegate = MenuApp()
app.setActivationPolicy(.accessory)
app.delegate = delegate
app.run()
