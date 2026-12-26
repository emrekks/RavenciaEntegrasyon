import Capacitor
import WebKit

/// Without the bar iOS puts above the keyboard for a page's form (previous field, next field, done). WebKit asks the web view for that
/// bar as for any `inputAccessoryView`. The keyboard's own suggestions, with the saved password, are not part of it and stay.
private final class PanelWebView: WKWebView {
    override var inputAccessoryView: UIView? { nil }
}

/// The bridge view controller with the app's own plugin, and the status bar and the scroll view's background that follow the page.
final class RavenciaViewController: CAPBridgeViewController {
    private var pageColor: NSKeyValueObservation?

    override func webViewConfiguration(for instanceConfiguration: InstanceConfiguration) -> WKWebViewConfiguration {
        let configuration = super.webViewConfiguration(for: instanceConfiguration)
        // The panel opens some links with window.open() after an awaited request, when the tap no longer counts; iOS would drop
        // those silently. Acceptable because this web view only ever loads the panel's own origin and the app's own offline page.
        configuration.preferences.javaScriptCanOpenWindowsAutomatically = true
        return configuration
    }

    override func webView(with frame: CGRect, configuration: WKWebViewConfiguration) -> WKWebView {
        PanelWebView(frame: frame, configuration: configuration)
    }

    override func capacitorDidLoad() {
        guard let bridge, let webView else { return }
        // In place of the bar's done button, beside a tap outside the field: dragging the page down over the keyboard closes it.
        webView.scrollView.keyboardDismissMode = .interactive
        NotificationCenter.default.addObserver(self, selector: #selector(letInnerScrollersCloseTheKeyboard), name: UIResponder.keyboardWillShowNotification, object: nil)
        bridge.registerPluginInstance(RavenciaShellPlugin())
        PushTaps.shared.router = bridge.notificationRouter

        // WebKit blends this colour from the backgrounds of <html> and <body>, which the panel sets per theme (it has no theme-color).
        matchStatusBar()
        pageColor = webView.observe(\.underPageBackgroundColor) { [weak self] _, _ in
            DispatchQueue.main.async {
                self?.matchStatusBar()
                self?.matchScrollView()
            }
        }

        let scripts = webView.configuration.userContentController
        scripts.addUserScript(WKUserScript(source: Self.signInInset, injectionTime: .atDocumentStart, forMainFrameOnly: true))
        #if DEBUG
        // For the simulator job (mobile/scripts/simulator-screenshots.sh): a script to run on the loaded page.
        if let script = ProcessInfo.processInfo.environment["PANEL_SCRIPT"] {
            scripts.addUserScript(WKUserScript(source: script, injectionTime: .atDocumentEnd, forMainFrameOnly: true))
        }
        #endif
    }

    /// The same drag inside the panel's own windows and lists: WebKit gives each scrolling part of the page a scroll view inside the main
    /// one. Looked up as the keyboard comes, because a window's scroll view exists only while it is open.
    @objc private func letInnerScrollersCloseTheKeyboard() {
        var views: [UIView] = webView?.scrollView.subviews ?? []
        while let view = views.popLast() {
            (view as? UIScrollView)?.keyboardDismissMode = .interactive
            views += view.subviews
        }
    }

    /// The panel's pages keep their content below the clock themselves (env(safe-area-inset-top)); only the sign-in page does not.
    /// A constructed style sheet, because the panel's CSP refuses an added <style>.
    private static let signInInset = """
        (() => {
          const sheet = new CSSStyleSheet()
          sheet.replaceSync(`
            html body .rv-auth-page { box-sizing: border-box; padding-top: env(safe-area-inset-top); }
            html body .rv-auth-page > .rv-auth-atmosphere { top: env(safe-area-inset-top); }
          `)
          document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet]
        })()
        """

    /// iOS 26 fades the page under the clock into the scroll view's own background once it is scrolled. Capacitor sets that to
    /// `backgroundColor` of capacitor.config.ts, the dark of the launch screen, and WebKit leaves a colour the app has set alone: over
    /// the light theme the fade was a dark band. Only from the page's first own colour on; until then the launch colour stays.
    private func matchScrollView() {
        guard let webView, let color = webView.underPageBackgroundColor else { return }
        webView.scrollView.backgroundColor = color
    }

    /// Dark text over a light page, light text over a dark one.
    private func matchStatusBar() {
        var red: CGFloat = 0, green: CGFloat = 0, blue: CGFloat = 0
        guard let color = webView?.underPageBackgroundColor, color.getRed(&red, green: &green, blue: &blue, alpha: nil) else { return }
        setStatusBarStyle(0.299 * red + 0.587 * green + 0.114 * blue > 0.5 ? .darkContent : .lightContent)
    }
}
