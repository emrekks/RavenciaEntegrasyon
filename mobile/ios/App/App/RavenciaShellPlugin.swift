import Capacitor
import UIKit
import UserNotifications
import WebKit

/// What the panel asks of the app itself: printing (`window.print()` does nothing in a WKWebView), the app lock, and the parts of the
/// phone notifications @capacitor/push-notifications does not have.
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
    ]

    /// The document `printHtml` prints; kept until its print sheet closes, because the sheet draws its pages from it.
    private var document: PrintDocument?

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
