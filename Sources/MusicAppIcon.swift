#if os(iOS) || os(tvOS)
import UIKit

@MainActor
enum MusicAppIcon {
    static func restoreDefault() async {
        let app = UIApplication.shared
        // Keep the identical dark alternate registered so upgrades can reset a previous selection.
        guard app.supportsAlternateIcons, app.alternateIconName != nil else { return }
        try? await app.setAlternateIconName(nil)
    }
}
#endif
