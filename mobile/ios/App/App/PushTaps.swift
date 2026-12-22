import Capacitor
import UserNotifications

/// The notification centre's delegate for the whole life of the app (`handleApplicationNotifications` is off in
/// capacitor.config.ts, so Capacitor's router does not take its place). iOS wants a delegate before the launch ends, when no web
/// view exists yet, and a tap has to wait while the lock cover is up. Everything else goes on to Capacitor's router.
@MainActor
final class PushTaps: NSObject, UNUserNotificationCenterDelegate {
    static let shared = PushTaps()

    /// Set once the web view exists.
    var router: NotificationRouter?
    private var waiting: UNNotificationResponse?
    /// True once the web has asked for the launch tap: from then on it listens to the plugin's event.
    private var webListens = false

    /// The path of the tap that launched the app, once. Nil while the app is locked: `deliver` sends it after the unlock.
    func takeLaunchPath() -> String? {
        webListens = true
        guard !AppLock.shared.isCovering, let response = waiting else { return nil }
        waiting = nil
        return Self.panelPath(of: response)
    }

    /// Sends a waiting tap to the web as the plugin's `pushNotificationActionPerformed`.
    func deliver() {
        guard webListens, !AppLock.shared.isCovering, let router, let response = waiting else { return }
        waiting = nil
        router.userNotificationCenter(.current(), didReceive: response) {}
    }

    /// `href` as the server writes it (ApnsClient.cs), when it is a path of the panel; anything else is dropped.
    private static func panelPath(of response: UNNotificationResponse) -> String? {
        guard let href = response.notification.request.content.userInfo["href"] as? String, href.count <= 500,
              href.hasPrefix("/"), !href.hasPrefix("//"), !href.contains("\\"),
              href.rangeOfCharacter(from: .controlCharacters) == nil else { return nil }
        return href
    }

    nonisolated func userNotificationCenter(
        _ center: UNUserNotificationCenter,
        didReceive response: UNNotificationResponse,
        withCompletionHandler completionHandler: @escaping () -> Void
    ) {
        DispatchQueue.main.async {
            if response.actionIdentifier == UNNotificationDefaultActionIdentifier, Self.panelPath(of: response) != nil {
                self.waiting = response
                self.deliver()
            }
            completionHandler()
        }
    }

    nonisolated func userNotificationCenter(
        _ center: UNUserNotificationCenter,
        willPresent notification: UNNotification,
        withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void
    ) {
        DispatchQueue.main.async {
            guard let router = self.router else { return completionHandler([.badge, .sound, .banner, .list]) }
            router.userNotificationCenter(center, willPresent: notification, withCompletionHandler: completionHandler)
        }
    }
}
