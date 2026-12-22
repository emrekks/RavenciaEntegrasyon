import Capacitor
import UIKit

/// Printing for the panel: `window.print()` does nothing in a WKWebView.
@objc(RavenciaShellPlugin)
final class RavenciaShellPlugin: CAPPlugin, CAPBridgedPlugin {
    let identifier = "RavenciaShellPlugin"
    let jsName = "RavenciaShell"
    let pluginMethods: [CAPPluginMethod] = [
        CAPPluginMethod(name: "print", returnType: CAPPluginReturnPromise),
        CAPPluginMethod(name: "printHtml", returnType: CAPPluginReturnPromise)
    ]

    /// Prints the page the web view shows.
    @objc(print:) func printPage(_ call: CAPPluginCall) {
        DispatchQueue.main.async {
            guard let webView = self.bridge?.webView else {
                call.reject("The web view is not available.")
                return
            }
            self.present(webView.viewPrintFormatter(), for: call)
        }
    }

    /// Prints the given HTML document.
    @objc func printHtml(_ call: CAPPluginCall) {
        guard let html = call.getString("html"), !html.isEmpty else {
            call.reject("html is required.")
            return
        }
        DispatchQueue.main.async {
            self.present(UIMarkupTextPrintFormatter(markupText: html), for: call)
        }
    }

    /// Resolves once the print sheet is on screen, whatever the user then chooses.
    private func present(_ formatter: UIPrintFormatter, for call: CAPPluginCall) {
        guard UIPrintInteractionController.isPrintingAvailable, let view = bridge?.webView else {
            call.reject("Printing is not available on this device.")
            return
        }
        let info = UIPrintInfo.printInfo()
        info.jobName = "Ravencia"
        info.outputType = .general

        let controller = UIPrintInteractionController.shared
        controller.printInfo = info
        controller.printFormatter = formatter

        // The iPad shows the sheet as a popover, which needs an anchor.
        let presented = view.traitCollection.userInterfaceIdiom == .pad
            ? controller.present(from: CGRect(x: view.bounds.midX, y: view.bounds.midY, width: 1, height: 1), in: view, animated: true)
            : controller.present(animated: true)
        if presented {
            call.resolve()
        } else {
            call.reject("The print sheet could not be opened.")
        }
    }
}
