import AuthenticationServices
import Capacitor
import CryptoKit
import UIKit
import UserNotifications
import WebKit

/// What the panel asks of the app itself: printing (`window.print()` does nothing in a WKWebView), the app lock, iOS's question whether
/// to save a password, and the parts of the phone notifications @capacitor/push-notifications does not have.
@objc(RavenciaShellPlugin)
final class RavenciaShellPlugin: CAPPlugin, CAPBridgedPlugin {
    let identifier = "RavenciaShellPlugin"
    let jsName = "RavenciaShell"
    let pluginMethods: [CAPPluginMethod] = [
        CAPPluginMethod(name: "print", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "printHtml", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "lockStatus", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "setLock", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "setBadge", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "takeLaunchPush", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "pushEnvironment", returnType: CAPPluginReturnPromise)
    ] + RavenciaShellPlugin.passwordMethods

    /// Not in a debug build: there Capacitor's bridge writes the options of every call to the console.
    private static var passwordMethods: [CAPPluginMethod] {
        #if DEBUG
        return []
        #else
        return [CAPPluginMethod(name: "savePassword", returnType: CAPPluginReturnPromise)]
        #endif
    }

    /// The document `printHtml` prints; kept until its print sheet closes, because the sheet draws its pages from it.
    private var document: PrintDocument?

    /// iOS's question about a password is on screen, and when the last one closed (main queue only).
    private var askingAboutPassword = false
    private var askedAboutPassword: ContinuousClock.Instant?
    /// So that a script in the page cannot bring the question up again and again, whatever it says. Long enough to be worthless for
    /// that; short enough that signing in and then changing the password in the settings by hand always takes longer.
    private static let passwordPause = Duration.seconds(30)

    /// Prints the page the web view shows.
    @objc(print:) func printPage(_ call: CAPPluginCall) {
        DispatchQueue.main.async {
            // Both kinds of printing use the one shared print controller.
            guard self.document == nil else {
                call.reject("Another document is being printed.")
                return
            }
            guard let webView = self.bridge?.webView else {
                call.reject("The web view is not available.")
                return
            }
            self.present(webView.viewPrintFormatter(), for: call)
        }
    }

    /// Prints the given HTML document from a web view of its own: labels carry their barcode as inline SVG.
    @objc func printHtml(_ call: CAPPluginCall) {
        guard let html = call.getString("html"), !html.isEmpty else {
            call.reject("html is required.")
            return
        }
        DispatchQueue.main.async {
            guard self.document == nil else {
                call.reject("Another document is being printed.")
                return
            }
            let document = PrintDocument()
            self.document = document
            document.load(html) { error in
                if let error {
                    self.document = nil
                    call.reject("The document could not be loaded.", nil, error)
                } else {
                    self.present(document.webView.viewPrintFormatter(), for: call) { self.document = nil }
                }
            }
        }
    }

    /// Resolves once the print sheet is on screen, whatever the user then chooses. `closed` runs when nothing is printed any more.
    private func present(_ formatter: UIPrintFormatter, for call: CAPPluginCall, closed: @escaping () -> Void = {}) {
        guard UIPrintInteractionController.isPrintingAvailable, let view = bridge?.webView else {
            closed()
            call.reject("Printing is not available on this device.")
            return
        }
        let info = UIPrintInfo.printInfo()
        info.jobName = "Ravencia"
        info.outputType = .general

        let controller = UIPrintInteractionController.shared
        controller.printInfo = info
        controller.printFormatter = formatter

        let completion: UIPrintInteractionController.CompletionHandler = { _, _, _ in closed() }
        // The iPad shows the sheet as a popover, which needs an anchor.
        let presented = view.traitCollection.userInterfaceIdiom == .pad
            ? controller.present(from: CGRect(x: view.bounds.midX, y: view.bounds.midY, width: 1, height: 1), in: view, animated: true, completionHandler: completion)
            : controller.present(animated: true, completionHandler: completion)
        if presented {
            call.resolve()
        } else {
            closed()
            call.reject("The print sheet could not be opened.")
        }
    }

    // MARK: The app lock

    @objc func lockStatus(_ call: CAPPluginCall) {
        DispatchQueue.main.async { call.resolve(AppLock.shared.status) }
    }

    /// Answers the state after the change; a cancelled prompt is no error.
    @objc func setLock(_ call: CAPPluginCall) {
        guard let enabled = call.getBool("enabled") else {
            call.reject("enabled is required.")
            return
        }
        DispatchQueue.main.async {
            AppLock.shared.set(enabled) { call.resolve(AppLock.shared.status) }
        }
    }

    // MARK: The password

    /// Hands the account and the password the panel has just accepted to iOS, which asks the person itself whether to save them in the
    /// password app of their choice. The app keeps, logs and answers neither. Only for the panel's own address, which is also the
    /// one address the app is associated with (App.entitlements); Capacitor passes on calls of the page itself only, never of a frame.
    /// Before iOS 26.2 nothing happens: the older call, SecAddSharedWebCredential, does not ask for a new account.
    @objc func savePassword(_ call: CAPPluginCall) {
        guard let user = call.getString("user"), let password = call.getString("password"),
              (1...256).contains(user.count), (1...256).contains(password.count) else {
            call.reject("user and password are required.")
            return
        }
        let changed = call.getBool("changed") ?? false
        // When the server last saw the password change; in milliseconds, like every time in the page.
        let changedAt = call.getDouble("changedAt").map { Date(timeIntervalSince1970: $0 / 1000) }
        DispatchQueue.main.async {
            guard let webView = self.bridge?.webView, let window = webView.window, let page = webView.url,
                  page.scheme == "https", page.host == PasswordOffers.host, page.port == nil else {
                call.reject("Only the panel can offer a password.")
                return
            }
            guard #available(iOS 26.2, *), changed || PasswordOffers.isDue(for: user, changedAt: changedAt) else {
                call.resolve()
                return
            }
            guard !self.askingAboutPassword, self.askedAboutPassword.map({ ContinuousClock.now - $0 >= Self.passwordPause }) ?? true else {
                call.reject("iOS was asked about a password a moment ago.")
                return
            }
            self.askingAboutPassword = true
            Task { @MainActor in
                defer {
                    self.askingAboutPassword = false
                    self.askedAboutPassword = .now
                }
                do {
                    try await ASCredentialDataManager().save(
                        password: ASPasswordCredential(user: user, password: password),
                        for: ASAutoFillURLScope(host: PasswordOffers.host),
                        anchor: window
                    )
                } catch let error as ASAuthorizationError where error.code == .canceled {
                    // An answer as well: noted below, so that the next sign-in does not ask again.
                } catch {
                    call.reject("iOS did not take the password.")
                    return
                }
                PasswordOffers.note(user, changedAt: changedAt)
                call.resolve()
            }
        }
    }

    // MARK: Notifications

    @objc func setBadge(_ call: CAPPluginCall) {
        guard let count = call.getInt("count"), count >= 0 else {
            call.reject("count is required.")
            return
        }
        UNUserNotificationCenter.current().setBadgeCount(count) { error in
            if let error {
                call.reject("The badge could not be set.", nil, error)
            } else {
                call.resolve()
            }
        }
    }

    @objc func takeLaunchPush(_ call: CAPPluginCall) {
        DispatchQueue.main.async {
            if let path = PushTaps.shared.takeLaunchPath() {
                call.resolve(["href": path])
            } else {
                call.resolve(["href": NSNull()])
            }
        }
    }

    /// The APNs environment this build is signed for (APS_ENVIRONMENT in the project, App.entitlements).
    @objc func pushEnvironment(_ call: CAPPluginCall) {
        #if DEBUG
        call.resolve(["value": "SANDBOX"])
        #else
        call.resolve(["value": "PRODUCTION"])
        #endif
    }
}

/// When iOS was last asked to save an account's password. iOS says neither what the person answered nor whether it showed anything, so
/// every call it accepted counts as asked, and a sign-in asks once a month at most, or sooner when the password is
/// newer than the last question. Kept on this phone for that month: a salted hash of
/// the account's address and the time, nothing else.
private enum PasswordOffers {
    static let host = "panel.ravencia.com"

    private static let offersKey = "PasswordOffers"
    private static let saltKey = "PasswordOffersSalt"
    private static let interval: TimeInterval = 30 * 24 * 60 * 60

    static func isDue(for user: String, changedAt: Date?) -> Bool {
        guard let last = offers[key(user)] else { return true }
        return Date().timeIntervalSince(last) >= interval || changedAt.map { $0 > last } ?? false
    }

    /// The later of now and the change it was asked for: on a phone whose clock is behind the server's, that change is asked about once.
    /// A change more than a day ahead is no clock's doing and is not kept.
    static func note(_ user: String, changedAt: Date?) {
        let now = Date()
        var noted = offers.filter { now.timeIntervalSince($0.value) < interval }
        noted[key(user)] = changedAt.map { $0 > now && $0 < now + 24 * 60 * 60 ? $0 : now } ?? now
        UserDefaults.standard.set(noted, forKey: offersKey)
    }

    private static var offers: [String: Date] {
        UserDefaults.standard.dictionary(forKey: offersKey) as? [String: Date] ?? [:]
    }

    private static func key(_ user: String) -> String {
        let salt = UserDefaults.standard.string(forKey: saltKey) ?? UUID().uuidString
        UserDefaults.standard.set(salt, forKey: saltKey)
        return SHA256.hash(data: Data((salt + user.lowercased()).utf8)).map { String(format: "%02x", $0) }.joined()
    }
}

/// An HTML document in an off-screen web view: no scripts, no stored data, no base address, nothing from the network and no way to
/// another page. What it shows has to be inside the document.
private final class PrintDocument: NSObject, WKNavigationDelegate {
    let webView: WKWebView
    private var finished: ((Error?) -> Void)?
    private var opened = false

    private static let loadLimit: TimeInterval = 15
    private static let blockNetwork = #"[{"trigger": {"url-filter": "^https?:"}, "action": {"type": "block"}}]"#

    override init() {
        let configuration = WKWebViewConfiguration()
        configuration.websiteDataStore = .nonPersistent()
        configuration.defaultWebpagePreferences.allowsContentJavaScript = false
        // A4 at 72 dpi; the print formatter lays the pages out again for the chosen paper.
        webView = WKWebView(frame: CGRect(x: 0, y: 0, width: 595, height: 842), configuration: configuration)
        super.init()
        webView.navigationDelegate = self
    }

    func load(_ html: String, finished: @escaping (Error?) -> Void) {
        self.finished = finished
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.loadLimit) { [weak self] in
            self?.finish(URLError(.timedOut))
        }
        WKContentRuleListStore.default().compileContentRuleList(forIdentifier: "print", encodedContentRuleList: Self.blockNetwork) { rules, error in
            guard let rules else {
                self.finish(error ?? URLError(.unknown))
                return
            }
            self.webView.configuration.userContentController.add(rules)
            self.webView.loadHTMLString(html, baseURL: nil)
        }
    }

    private func finish(_ error: Error?) {
        finished?(error)
        finished = nil
    }

    /// The document itself, and nothing after it: a meta refresh, a frame or a link goes nowhere.
    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        decisionHandler(opened ? .cancel : .allow)
        opened = true
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        finish(nil)
    }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) {
        finish(error)
    }

    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
        finish(error)
    }

    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) {
        finish(WKError(.webContentProcessTerminated))
    }
}
