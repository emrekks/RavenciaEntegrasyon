import LocalAuthentication
import UIKit

/// The app lock: Face ID, Touch ID or the phone's passcode before the panel is seen. The setting is kept on this phone. It is no
/// sign-in: the panel's session keeps its own rules.
@MainActor
final class AppLock: NSObject {
    static let shared = AppLock()

    private static let settingKey = "AppLockEnabled"
    /// Away for less than this, the app opens without asking again.
    private static let gracePeriod = Duration.seconds(60)

    /// A window of its own, above every sheet the app presents (print, share, scanner).
    private var window: UIWindow?
    private let cover = LockCoverViewController()
    private var locked = false
    /// The prompt opens by itself once per lock. After a cancelled one the button asks: closing the prompt makes the app active
    /// again, so asking on every activation would never end.
    private var promptDue = false
    private var asking = false
    private var leftAt: ContinuousClock.Instant?
    /// The app's own windows while the app is locked, and the one the keyboard belonged to.
    private var blocked: [UIWindow] = []
    private weak var formerKeyWindow: UIWindow?

    var isCovering: Bool { locked || window?.isHidden == false }

    /// Called before the first scene exists.
    func start() {
        let center = NotificationCenter.default
        center.addObserver(self, selector: #selector(sceneWillConnect(_:)), name: UIScene.willConnectNotification, object: nil)
        center.addObserver(self, selector: #selector(sceneWillDeactivate), name: UIScene.willDeactivateNotification, object: nil)
        center.addObserver(self, selector: #selector(sceneDidEnterBackground), name: UIScene.didEnterBackgroundNotification, object: nil)
        center.addObserver(self, selector: #selector(sceneWillEnterForeground), name: UIScene.willEnterForegroundNotification, object: nil)
        center.addObserver(self, selector: #selector(sceneDidActivate), name: UIScene.didActivateNotification, object: nil)
        // The app's window may come after the cover, and a page can focus a field without a tap.
        center.addObserver(self, selector: #selector(inputMayReachTheApp), name: UIWindow.didBecomeKeyNotification, object: nil)
        center.addObserver(self, selector: #selector(inputMayReachTheApp), name: UIResponder.keyboardWillShowNotification, object: nil)
        if isOn { lock() }
    }

    // MARK: The setting

    /// `available`: the phone has Face ID, Touch ID or a passcode to ask for.
    var status: [String: Bool] { ["available": canAsk, "enabled": isOn] }

    /// Turning the lock on asks once; a cancelled or failed prompt leaves it off.
    func set(_ enabled: Bool, done: @escaping () -> Void) {
        guard !locked, enabled != isOn else { return done() }
        guard enabled else {
            UserDefaults.standard.set(false, forKey: Self.settingKey)
            return done()
        }
        authenticate("Uygulama kilidi bu cihazda kullanılacak.") { passed, _ in
            if passed { UserDefaults.standard.set(true, forKey: Self.settingKey) }
            done()
        }
    }

    /// A phone whose passcode was removed has nothing to ask for: the lock is off there, so nobody is shut out.
    private var isOn: Bool { UserDefaults.standard.bool(forKey: Self.settingKey) && !passcodeIsMissing }

    private var canAsk: Bool { LAContext().canEvaluatePolicy(.deviceOwnerAuthentication, error: nil) }

    private var passcodeIsMissing: Bool {
        var error: NSError?
        return !LAContext().canEvaluatePolicy(.deviceOwnerAuthentication, error: &error) && error?.code == LAError.Code.passcodeNotSet.rawValue
    }

    // MARK: The app's life

    @objc private func sceneWillConnect(_ notification: Notification) {
        guard let scene = notification.object as? UIWindowScene else { return }
        let window = UIWindow(windowScene: scene)
        window.windowLevel = .alert + 1
        window.rootViewController = cover
        window.isHidden = true
        self.window = window
        cover.unlock = { [weak self] in self?.ask() }
        if locked { showCover() }
    }

    /// Before the app switcher shows the app; also under a system prompt, where the cover leaves with it.
    @objc private func sceneWillDeactivate() {
        if isOn { showCover() }
    }

    @objc private func sceneDidEnterBackground() {
        guard isOn else { return }
        showCover()
        if !locked { leftAt = .now }
    }

    @objc private func sceneWillEnterForeground() {
        if locked {
            promptDue = true
        } else if isOn, let leftAt, ContinuousClock.now - leftAt >= Self.gracePeriod {
            lock()
            showCover()
        }
        leftAt = nil
    }

    @objc private func sceneDidActivate() {
        #if DEBUG
        // For the simulator job: the cover as the app switcher shows it.
        if UserDefaults.standard.bool(forKey: "ShowSwitcherCover") { return showCover() }
        #endif
        guard locked else { return hideCover() }
        showCover()
        if promptDue { ask() }
    }

    // MARK: Locking

    private func lock() {
        locked = true
        promptDue = true
    }

    private func ask() {
        guard locked, !asking else { return }
        asking = true
        promptDue = false
        cover.attemptFailed = false
        authenticate("Ravencia'yı açmak için kimliğinizi doğrulayın.") { [self] passed, code in
            asking = false
            guard passed || code == .passcodeNotSet else {
                cover.attemptFailed = true
                return
            }
            locked = false
            // Otherwise the cover leaves when the app becomes active.
            if window?.windowScene?.activationState == .foregroundActive { hideCover() }
        }
    }

    private func authenticate(_ reason: String, answered: @escaping @MainActor (Bool, LAError.Code?) -> Void) {
        let context = LAContext()
        context.evaluatePolicy(.deviceOwnerAuthentication, localizedReason: reason) { passed, error in
            let code = (error as? LAError)?.code
            #if DEBUG
            print("App lock: passed \(passed), \(error.map { "\($0)" } ?? "no error")")
            #endif
            DispatchQueue.main.async {
                context.invalidate()
                answered(passed, code)
            }
        }
    }

    private func showCover() {
        cover.asksToUnlock = locked
        window?.isHidden = false
        if locked { blockInput() }
    }

    @objc private func inputMayReachTheApp() {
        if locked { blockInput() }
    }

    /// Touches, keys and VoiceOver reach the cover only. Every other window counts: a sheet may have one of its own.
    private func blockInput() {
        guard let window, !window.isHidden, let scene = window.windowScene else { return }
        for other in scene.windows where other !== window {
            if !blocked.contains(other) {
                blocked.append(other)
                other.isUserInteractionEnabled = false
                other.accessibilityElementsHidden = true
            }
            other.endEditing(true)
        }
        window.accessibilityViewIsModal = true
        guard !window.isKeyWindow else { return }
        if let key = scene.keyWindow { formerKeyWindow = key }
        window.makeKey()
    }

    private func allowInput() {
        let app = blocked.first
        for other in blocked {
            other.isUserInteractionEnabled = true
            other.accessibilityElementsHidden = false
        }
        blocked = []
        (formerKeyWindow ?? app)?.makeKey()
        formerKeyWindow = nil
    }

    private func hideCover() {
        window?.isHidden = true
        allowInput()
        PushTaps.shared.deliver()
    }
}
