import Capacitor

/// The bridge view controller with the app's own plugin.
final class RavenciaViewController: CAPBridgeViewController {
    override func capacitorDidLoad() {
        bridge?.registerPluginInstance(RavenciaShellPlugin())
    }
}
