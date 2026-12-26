import LocalAuthentication
import UIKit

/// What the lock shows over the panel: the brand alone while the app leaves the front unlocked (the app switcher); with the reason and
/// the button while it is locked, in the app switcher too.
final class LockCoverViewController: UIViewController {
    var unlock: () -> Void = {}

    /// True while the app is locked, also in the app switcher.
    var asksToUnlock = false {
        didSet {
            card.isHidden = !asksToUnlock
            note.isHidden = !asksToUnlock
            showMethod()
        }
    }

    /// The last prompt was cancelled or failed; false again when the next one starts.
    var attemptFailed = false {
        didSet {
            guard attemptFailed != oldValue else { return }
            showMethod()
            if attemptFailed { UIAccessibility.post(notification: .layoutChanged, argument: reason) }
        }
    }

    // The panel's dark theme (tokens.css) where it has the colour: --rv-color-primary and --rv-color-primary-fill.
    private static let background = color(0x0b0d17)
    private static let accent = color(0x8b5cf6)
    private static let buttonFill = color(0x7c3aed)
    private static let cardFill = color(0x14172a)
    private static let line = color(0x262a45)
    private static let outerRing = color(0x1a1d33)
    private static let circleFill = color(0x1f2340)
    private static let text = color(0xf1f2f8)
    private static let quietText = color(0xaeb3cb)

    private static let cardMargin: CGFloat = 20

    private let card = UIView()
    private let symbol = UIImageView()
    private let reason = LockCoverViewController.label(.subheadline, LockCoverViewController.quietText)
    private let note = UIStackView()
    private lazy var button = UIButton(configuration: .filled(), primaryAction: UIAction { [weak self] _ in self?.unlock() })

    override var preferredStatusBarStyle: UIStatusBarStyle { .lightContent }

    override func viewDidLoad() {
        super.viewDidLoad()
        view.backgroundColor = Self.background

        // Scrolls only when large text or a low screen needs more room than there is.
        let scroll = UIScrollView()
        scroll.contentInsetAdjustmentBehavior = .never
        scroll.alwaysBounceVertical = false
        scroll.clipsToBounds = false // the rings reach behind the clock
        let content = UIView()
        let brand = makeBrand()
        fillCard()
        fillNote()
        add(scroll, to: view)
        add(content, to: scroll)
        for item in [brand, card, note] { add(item, to: content) }

        let safe = view.safeAreaLayoutGuide, page = scroll.contentLayoutGuide
        let fillsScreen = content.heightAnchor.constraint(equalTo: scroll.frameLayoutGuide.heightAnchor)
        fillsScreen.priority = .defaultHigh
        // The wished places; on a low screen the distances below win.
        let brandPlace = NSLayoutConstraint(item: brand, attribute: .centerY, relatedBy: .equal, toItem: content, attribute: .bottom, multiplier: 0.23, constant: 0)
        let cardPlace = NSLayoutConstraint(item: card, attribute: .centerY, relatedBy: .equal, toItem: content, attribute: .bottom, multiplier: 0.58, constant: 0)
        let cardWidth = card.widthAnchor.constraint(equalTo: content.widthAnchor, constant: -2 * Self.cardMargin)
        for wish in [brandPlace, cardPlace] { wish.priority = UILayoutPriority(500) }
        cardWidth.priority = .defaultHigh

        NSLayoutConstraint.activate([
            scroll.topAnchor.constraint(equalTo: safe.topAnchor),
            scroll.bottomAnchor.constraint(equalTo: safe.bottomAnchor),
            scroll.leadingAnchor.constraint(equalTo: safe.leadingAnchor),
            scroll.trailingAnchor.constraint(equalTo: safe.trailingAnchor),
            content.topAnchor.constraint(equalTo: page.topAnchor),
            content.bottomAnchor.constraint(equalTo: page.bottomAnchor),
            content.leadingAnchor.constraint(equalTo: page.leadingAnchor),
            content.trailingAnchor.constraint(equalTo: page.trailingAnchor),
            content.widthAnchor.constraint(equalTo: scroll.frameLayoutGuide.widthAnchor),
            fillsScreen,
            brand.centerXAnchor.constraint(equalTo: content.centerXAnchor),
            brand.topAnchor.constraint(greaterThanOrEqualTo: content.topAnchor, constant: 16),
            brandPlace,
            card.centerXAnchor.constraint(equalTo: content.centerXAnchor),
            card.topAnchor.constraint(greaterThanOrEqualTo: brand.bottomAnchor, constant: 28),
            card.widthAnchor.constraint(lessThanOrEqualToConstant: 420),
            cardWidth, cardPlace,
            note.topAnchor.constraint(greaterThanOrEqualTo: card.bottomAnchor, constant: 20),
            note.bottomAnchor.constraint(equalTo: content.bottomAnchor, constant: -12),
            note.centerXAnchor.constraint(equalTo: content.centerXAnchor),
            note.widthAnchor.constraint(lessThanOrEqualTo: content.widthAnchor, constant: -2 * Self.cardMargin)
        ])
        showMethod()
    }

    /// The sign-in page's mark and wordmark, with two rings around the mark. Decoration: VoiceOver passes over it.
    private func makeBrand() -> UIView {
        let mark = UIImageView(image: UIImage(named: "BrandMark"))
        let wordmark = UIImageView(image: UIImage(named: "BrandWordmark"))
        let brand = UIView()
        for (diameter, color) in [(CGFloat(236), Self.line), (CGFloat(372), Self.outerRing)] {
            let ring = UIView()
            ring.layer.borderWidth = 1
            ring.layer.borderColor = color.cgColor
            ring.layer.cornerRadius = diameter / 2
            add(ring, to: brand)
            NSLayoutConstraint.activate([
                ring.widthAnchor.constraint(equalToConstant: diameter),
                ring.heightAnchor.constraint(equalToConstant: diameter),
                ring.centerXAnchor.constraint(equalTo: brand.centerXAnchor),
                ring.centerYAnchor.constraint(equalTo: brand.centerYAnchor)
            ])
        }
        add(mark, to: brand)
        add(wordmark, to: brand)
        NSLayoutConstraint.activate([
            mark.topAnchor.constraint(equalTo: brand.topAnchor),
            mark.centerXAnchor.constraint(equalTo: brand.centerXAnchor),
            wordmark.topAnchor.constraint(equalTo: mark.bottomAnchor, constant: 16),
            wordmark.leadingAnchor.constraint(equalTo: brand.leadingAnchor),
            wordmark.trailingAnchor.constraint(equalTo: brand.trailingAnchor),
            wordmark.bottomAnchor.constraint(equalTo: brand.bottomAnchor)
        ])
        brand.isUserInteractionEnabled = false
        brand.accessibilityElementsHidden = true
        return brand
    }

    private func fillCard() {
        card.backgroundColor = Self.cardFill
        card.layer.cornerRadius = 16
        card.layer.cornerCurve = .continuous
        card.layer.borderWidth = 1
        card.layer.borderColor = Self.line.cgColor

        let accent = UIView()
        accent.backgroundColor = Self.accent
        accent.layer.cornerRadius = 1

        let circle = UIView()
        circle.backgroundColor = Self.circleFill
        circle.layer.cornerRadius = 26
        symbol.tintColor = Self.text
        symbol.contentMode = .center
        symbol.preferredSymbolConfiguration = UIImage.SymbolConfiguration(pointSize: 24, weight: .regular)
        add(symbol, to: circle)
        let circleRow = UIView()
        add(circle, to: circleRow)

        let title = Self.label(.headline, Self.text)
        title.text = "Uygulama Kilitli"
        title.accessibilityTraits.insert(.header)

        let column = UIStackView(arrangedSubviews: [circleRow, title, reason, button])
        column.axis = .vertical
        column.spacing = 6
        column.setCustomSpacing(14, after: circleRow)
        column.setCustomSpacing(20, after: reason)
        add(column, to: card)
        add(accent, to: card)
        NSLayoutConstraint.activate([
            accent.topAnchor.constraint(equalTo: card.topAnchor),
            accent.heightAnchor.constraint(equalToConstant: 2),
            accent.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 20),
            accent.trailingAnchor.constraint(equalTo: card.trailingAnchor, constant: -20),
            circle.widthAnchor.constraint(equalToConstant: 52),
            circle.heightAnchor.constraint(equalToConstant: 52),
            circle.topAnchor.constraint(equalTo: circleRow.topAnchor),
            circle.bottomAnchor.constraint(equalTo: circleRow.bottomAnchor),
            circle.centerXAnchor.constraint(equalTo: circleRow.centerXAnchor),
            symbol.centerXAnchor.constraint(equalTo: circle.centerXAnchor),
            symbol.centerYAnchor.constraint(equalTo: circle.centerYAnchor),
            column.topAnchor.constraint(equalTo: card.topAnchor, constant: 24),
            column.bottomAnchor.constraint(equalTo: card.bottomAnchor, constant: -20),
            column.leadingAnchor.constraint(equalTo: card.leadingAnchor, constant: 20),
            column.trailingAnchor.constraint(equalTo: card.trailingAnchor, constant: -20),
            button.heightAnchor.constraint(greaterThanOrEqualToConstant: 46)
        ])
    }

    private func fillNote() {
        let lock = UIImageView(image: UIImage(systemName: "lock.fill"))
        lock.tintColor = Self.quietText
        lock.preferredSymbolConfiguration = UIImage.SymbolConfiguration(textStyle: .caption1)
        lock.setContentHuggingPriority(.required, for: .horizontal)
        lock.setContentCompressionResistancePriority(.required, for: .horizontal)
        let text = Self.label(.footnote, Self.quietText)
        text.text = "Panel içeriği kilitliyken gizlenir."
        note.addArrangedSubview(lock)
        note.addArrangedSubview(text)
        note.spacing = 6
        note.alignment = .center
    }

    /// The words and the symbol of what this phone will ask for.
    private func showMethod() {
        let context = LAContext()
        // The kind is known only after this call. Not usable, because none is enrolled or it is locked out: iOS asks for the passcode.
        let usable = context.canEvaluatePolicy(.deviceOwnerAuthenticationWithBiometrics, error: nil)
        let method: (symbol: String, reason: String, button: String)
        switch usable ? context.biometryType : .none {
        case .faceID: method = ("faceid", "Devam etmek için Face ID ile doğrulayın.", "Face ID ile Aç")
        case .touchID: method = ("touchid", "Devam etmek için Touch ID ile doğrulayın.", "Touch ID ile Aç")
        default: method = ("lock.fill", "Devam etmek için telefon parolanızı girin.", "Parola ile Aç")
        }
        symbol.image = UIImage(systemName: method.symbol)
        reason.text = attemptFailed ? "Doğrulama tamamlanmadı. Yeniden deneyin." : method.reason

        var configuration = UIButton.Configuration.filled()
        configuration.title = method.button
        configuration.image = UIImage(systemName: method.symbol)
        configuration.imagePadding = 8
        configuration.preferredSymbolConfigurationForImage = UIImage.SymbolConfiguration(textStyle: .headline)
        configuration.titleAlignment = .center
        configuration.titleTextAttributesTransformer = UIConfigurationTextAttributesTransformer { attributes in
            var attributes = attributes
            attributes.font = UIFont.preferredFont(forTextStyle: .headline)
            return attributes
        }
        configuration.baseBackgroundColor = Self.buttonFill
        configuration.baseForegroundColor = .white
        configuration.cornerStyle = .fixed
        configuration.background.cornerRadius = 12
        button.configuration = configuration
        button.accessibilityLabel = method.button
    }

    private func add(_ child: UIView, to parent: UIView) {
        child.translatesAutoresizingMaskIntoConstraints = false
        parent.addSubview(child)
    }

    private static func label(_ style: UIFont.TextStyle, _ color: UIColor) -> UILabel {
        let label = UILabel()
        label.font = .preferredFont(forTextStyle: style)
        label.adjustsFontForContentSizeCategory = true
        label.textColor = color
        label.textAlignment = .center
        label.numberOfLines = 0
        return label
    }

    private static func color(_ hex: Int) -> UIColor {
        UIColor(red: CGFloat(hex >> 16 & 0xff) / 255, green: CGFloat(hex >> 8 & 0xff) / 255, blue: CGFloat(hex & 0xff) / 255, alpha: 1)
    }
}
