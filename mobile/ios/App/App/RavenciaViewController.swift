import Capacitor
import WebKit

/// The bridge view controller with the app's own plugin.
final class RavenciaViewController: CAPBridgeViewController {
    override func webViewConfiguration(for instanceConfiguration: InstanceConfiguration) -> WKWebViewConfiguration {
        let configuration = super.webViewConfiguration(for: instanceConfiguration)
        // The panel opens some links with window.open() after an awaited request, when the tap no longer counts; iOS would drop
        // those silently. Acceptable because only the panel's own origin is ever loaded in this web view.
        configuration.preferences.javaScriptCanOpenWindowsAutomatically = true
        return configuration
    }

    override func capacitorDidLoad() {
        bridge?.registerPluginInstance(RavenciaShellPlugin())
    }
}
