import AppKit
import WebKit
import Foundation

let app = NSApplication.shared
app.setActivationPolicy(.regular)
let local = "https://credbroker.invalid/"
let english = ProcessInfo.processInfo.environment["CB_UI_LANGUAGE"]?.lowercased() == "en"
func tr(_ cs: String, _ en: String) -> String { english ? en : cs }
func windowTitle(_ english: Bool) -> String {
    "CredBroker · " + (english ? "Access management" : "Správa přístupů")
}
func readPacket() -> [String:Any]? {
    guard let line = readLine(), let data = line.data(using: .utf8) else { return nil }
    return (try? JSONSerialization.jsonObject(with: data)) as? [String:Any]
}
func emit(_ str: String) {
    FileHandle.standardOutput.write(Data((str + "\n").utf8))
}
func pick() -> URL? {
    let picker = NSOpenPanel()
    picker.canChooseDirectories = false
    picker.allowsMultipleSelection = false
    return picker.runModal() == .OK ? picker.url : nil
}

func prompt(_ req: [String:Any]) -> [String:String]? {
    let alert = NSAlert()
    alert.messageText = req["title"] as? String ?? "CredBroker"
    alert.informativeText = req["detail"] as? String ?? ""
    alert.addButton(withTitle:tr("Zrušit", "Cancel"))
    alert.addButton(withTitle:tr("Potvrdit", "Confirm"))
    if alert.runModal() != .alertSecondButtonReturn { return nil }
    var result = [String:String]()
    if req["pickFile"] as? Bool == true {
        guard let file = pick() else { return nil }
        result["path"] = file.path
    }
    for field in req["fields"] as? [[String:Any]] ?? [] {
        guard let name = field["name"] as? String, let label = field["label"] as? String else { return nil }
        let ask = NSAlert()
        ask.messageText = label + ((field["optional"] as? Bool == true) ? tr(" (volitelné)", " (optional)") : "")
        ask.informativeText = alert.informativeText
        let box = NSSecureTextField(frame: NSRect(x:0,y:0,width:400,height:26))
        ask.accessoryView = box
        ask.window.initialFirstResponder = box
        ask.addButton(withTitle:tr("Pokračovat", "Continue"))
        ask.addButton(withTitle:tr("Ze souboru…", "From file…"))
        ask.addButton(withTitle:tr("Zrušit", "Cancel"))
        switch ask.runModal() {
        case .alertFirstButtonReturn:
            result[name] = box.stringValue
        case .alertSecondButtonReturn:
            guard let url = pick(), let handle = try? FileHandle(forReadingFrom: url) else { return nil }
            defer { try? handle.close() }
            guard let bytes = try? handle.read(upToCount:24577), bytes.count <= 24576 else { return nil }
            if name.hasSuffix("Base64") { result[name] = bytes.base64EncodedString() }
            else {
                guard let text = String(data:bytes,encoding:.utf8) else { return nil }
                result[name] = text.hasPrefix("\u{feff}") ? String(text.dropFirst()) : text
            }
        default: return nil
        }
    }
    return result
}

final class ViewHost: NSObject, WKScriptMessageHandler, WKNavigationDelegate, NSWindowDelegate {
    let window = NSWindow(contentRect:NSRect(x:0,y:0,width:1160,height:800),
                          styleMask:[.titled,.closable,.resizable,.miniaturizable],backing:.buffered,defer:false)
    var web: WKWebView!
    func start() {
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .nonPersistent()
        config.preferences.javaScriptCanOpenWindowsAutomatically = false
        config.userContentController.add(self, name:"credBroker")
        web = WKWebView(frame:.zero,configuration:config)
        web.navigationDelegate = self
        window.delegate = self
        window.title = windowTitle(english)
        window.contentView = web
        window.center()
        window.makeKeyAndOrderFront(nil)
        NSWorkspace.shared.notificationCenter.addObserver(self,selector:#selector(shutdown),
            name:NSWorkspace.sessionDidResignActiveNotification,object:nil)
        NSWorkspace.shared.notificationCenter.addObserver(self,selector:#selector(shutdown),
            name:NSWorkspace.willSleepNotification,object:nil)
        DistributedNotificationCenter.default().addObserver(self,selector:#selector(shutdown),
            name:Notification.Name("com.apple.screenIsLocked"),object:nil)
        DispatchQueue.global().async {
            while let packet = readPacket() {
                DispatchQueue.main.async { self.update(packet) }
            }
            DispatchQueue.main.async { app.terminate(nil) }
        }
    }
    @objc func shutdown(_ note:Notification) { app.terminate(nil) }
    func windowWillClose(_ notification: Notification) { app.terminate(nil) }
    func userContentController(_ controller:WKUserContentController,didReceive message:WKScriptMessage) {
        let origin = message.frameInfo.securityOrigin
        guard message.frameInfo.isMainFrame, origin.protocol == "https", origin.host == "credbroker.invalid",
              let raw = message.body as? String, raw.utf8.count <= 512000,
              !raw.contains("\n"), !raw.contains("\r") else { return }
        emit(raw)
    }
    func webView(_ view:WKWebView,decidePolicyFor action:WKNavigationAction,
                 decisionHandler:@escaping (WKNavigationActionPolicy)->Void) {
        let target = action.request.url?.absoluteString.components(separatedBy:"#").first
        decisionHandler(target == local && action.targetFrame?.isMainFrame == true ? .allow : .cancel)
    }
    func update(_ packet:[String:Any]) {
        if let html = packet["html"] as? String {
            if let regex = try? NSRegularExpression(pattern: #"<html\b[^>]*\blang\s*=\s*["']?([^\s"'>]+)"#, options: .caseInsensitive),
               let match = regex.firstMatch(in: html, range: NSRange(html.startIndex..., in: html)),
               let range = Range(match.range(at: 1), in: html) {
                window.title = windowTitle(html[range].lowercased().split(separator: "-").first == "en")
            }
            web.loadHTMLString(html,baseURL:URL(string:local + (packet["fragment"] as? String ?? "")))
        } else if let reply = packet["reply"] as? String {
            web.evaluateJavaScript("window.cbReceive(" + reply + ")",completionHandler:nil)
        }
    }
}

app.activate(ignoringOtherApps:true)
if CommandLine.arguments.last == "dialog" {
    if let req = readPacket(), let result = prompt(req),
       let data = try? JSONSerialization.data(withJSONObject:result) {
        emit(String(decoding:data,as:UTF8.self))
    }
} else {
    let host = ViewHost()
    host.start()
    app.run()
}
