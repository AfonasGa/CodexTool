import AppKit
import Darwin

final class DiscordPresence {
    private var connection: Int32 = -1
    private var published: String?

    func update(started: Int?, details: String, showTimer: Bool) -> String {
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
        let signature = "\(details)|\(started)|\(showTimer)"
        if published != signature {
            var activity: [String: Any] = ["details": details]
            if showTimer { activity["timestamps"] = ["start": started] }
            guard sendFrame(1, [
                "cmd": "SET_ACTIVITY",
                "args": ["pid": Int(getpid()), "activity": activity],
                "nonce": UUID().uuidString
            ]) else {
                disconnect()
                return "Переподключение к Discord"
            }
            published = signature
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
    private var showTimer: Bool { UserDefaults.standard.object(forKey: "showTimer") as? Bool ?? true }
    private var detectCLI: Bool { UserDefaults.standard.object(forKey: "detectCLI") as? Bool ?? true }
    private var cliStarted: Int?
    private var checking = false
    private var timer: Timer?

    func applicationDidFinishLaunching(_ notification: Notification) {
        item.button?.title = "Codex RPC"
        let menu = NSMenu()
        menu.addItem(status)
        toggle.target = self
        toggle.action = #selector(togglePause)
        menu.addItem(toggle)
        let settings = NSMenuItem(title: "Настройки…", action: #selector(openSettings), keyEquivalent: ",")
        settings.target = self
        menu.addItem(settings)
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

    @objc private func openSettings() {
        let alert = NSAlert()
        alert.messageText = "Настройки Discord RPC"
        let cli = NSButton(checkboxWithTitle: "Показывать Codex CLI", target: nil, action: nil)
        let clock = NSButton(checkboxWithTitle: "Показывать таймер", target: nil, action: nil)
        cli.state = detectCLI ? .on : .off
        clock.state = showTimer ? .on : .off
        let controls = NSStackView(views: [cli, clock])
        controls.orientation = .vertical
        controls.alignment = .leading
        controls.frame.size = controls.fittingSize
        alert.accessoryView = controls
        alert.addButton(withTitle: "Сохранить")
        alert.addButton(withTitle: "Отмена")
        NSApp.activate(ignoringOtherApps: true)
        if alert.runModal() == .alertFirstButtonReturn {
            UserDefaults.standard.set(cli.state == .on, forKey: "detectCLI")
            UserDefaults.standard.set(clock.state == .on, forKey: "showTimer")
            refresh()
        }
    }

    private static func cliRunning() -> Bool {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/ps")
        process.arguments = ["-U", NSUserName(), "-o", "comm="]
        let output = Pipe()
        process.standardOutput = output
        do { try process.run() } catch { return false }
        let data = output.fileHandleForReading.readDataToEndOfFile()
        process.waitUntilExit()
        guard process.terminationStatus == 0 else { return false }
        let names = ["codex", "codex-aarch64-apple-darwin", "codex-x86_64-apple-darwin"]
        return String(decoding: data, as: UTF8.self).split(separator: "\n").contains {
            let path = $0.trimmingCharacters(in: .whitespaces)
            return !path.contains("/Codex.app/") && names.contains((path as NSString).lastPathComponent)
        }
    }

    private func refresh() {
        toggle.state = paused ? .on : .off
        guard !checking else { return }
        checking = true
        let codex = NSWorkspace.shared.runningApplications.first {
            $0.bundleIdentifier == "com.openai.codex" || $0.bundleURL?.lastPathComponent == "Codex.app"
        }
        let desktopStarted = codex?.launchDate.map { Int($0.timeIntervalSince1970) }
        let paused = self.paused
        let detectCLI = self.detectCLI
        let showTimer = self.showTimer
        queue.async { [weak self] in
            guard let self else { return }
            if detectCLI && (Self.cliRunning()) {
                if self.cliStarted == nil { self.cliStarted = Int(Date().timeIntervalSince1970) }
            } else {
                self.cliStarted = nil
            }
            let started = paused ? nil : desktopStarted ?? self.cliStarted
            let details = desktopStarted == nil ? "Codex CLI открыт" : "Codex открыт"
            let message = self.rpc.update(started: started, details: details, showTimer: showTimer)
            DispatchQueue.main.async {
                self.checking = false
                self.status.title = message
                if paused != self.paused || detectCLI != self.detectCLI || showTimer != self.showTimer {
                    self.refresh()
                }
            }
        }
    }
}

let app = NSApplication.shared
let delegate = MenuApp()
app.setActivationPolicy(.accessory)
app.delegate = delegate
app.run()
