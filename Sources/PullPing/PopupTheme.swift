import AppKit
import SwiftUI

// Pop-up kit, part 1 of 2: themes. App-neutral (no app types), so it can move into a shared vendored kit unchanged.
// A new theme is one more `static let` below, added to `all`; the shapes (PopupStyles.swift) read only these tokens.

/// How much a pop-up asks of the user; the theme gives each level its hue. Always shown with a symbol and a word too.
enum PopupLevel: CaseIterable, Sendable { case needsYou, good, bad, merged, neutral, info }

/// Every colour, font, radius and stroke a pop-up shape draws with. Colours are dynamic (light/dark, and Increase Contrast where
/// a theme gives it); the Island resolves them as dark.
struct PopupTheme: Identifiable {
    let id: String
    let name: String

    // Hairline and Capsule surface: `material` with `surfaceTint` over it; `surfaceOpaque` under Increase Contrast.
    var material: Material
    var surfaceTint: Color
    var surfaceOpaque: Color
    /// The card's edge: neutral, never a level hue.
    var stroke: Color
    var strokeWidth: CGFloat
    var shadow: Color

    // The Island: always dark.
    var islandFill: Color
    var islandShadow: Color

    // Text and symbols.
    var ink: Color
    var secondaryInk: Color
    /// Text on a filled (prominent) button, over the level hue.
    var onSignal: Color
    var needsYou: Color
    var good: Color
    var bad: Color
    var merged: Color
    var neutral: Color
    /// News that asks nothing of its own (a Digest's header and its Open button).
    var info: Color

    // Buttons: a soft fill of `ink` at these opacities (no outline; an edge only under Increase Contrast).
    var buttonFill: Double
    var buttonHoverFill: Double

    // Type (nothing under 11 pt).
    var stateFont: Font
    var titleFont: Font
    var rowTitleFont: Font
    var metaFont: Font
    var smallFont: Font
    var buttonFont: Font
    var iconFont: Font
    /// A branch name.
    var monoFont: Font

    // Radii.
    var cardRadius: CGFloat
    var capsuleRadius: CGFloat
    var islandRadius: CGFloat
    var islandOpenRadius: CGFloat
    var buttonRadius: CGFloat

    func hue(_ level: PopupLevel) -> Color {
        switch level {
        case .needsYou: needsYou
        case .good: good
        case .bad: bad
        case .merged: merged
        case .neutral: neutral
        case .info: info
        }
    }

    /// Today's look: system glass, deep hues in light mode and bright ones in dark (≥ 4.5:1 as text).
    static let nativeGlass = PopupTheme(
        id: "nativeGlass", name: "Native Glass",
        material: .regularMaterial, surfaceTint: .clear, surfaceOpaque: Color(nsColor: .windowBackgroundColor),
        stroke: Color.primary.opacity(0.15), strokeWidth: 1, shadow: .black.opacity(0.3),
        islandFill: .black, islandShadow: .black.opacity(0.45),
        ink: .primary, secondaryInk: Color.primary.opacity(0.65),
        onSignal: dyn(light: .white, dark: rgb(0x0D1117)),
        needsYou: dyn(light: rgb(0x7D4E00), dark: rgb(0xE3A93A)),  // amber
        good: dyn(light: rgb(0x116329), dark: rgb(0x46C35A)),      // green
        bad: dyn(light: rgb(0xA40E26), dark: rgb(0xFF6B61)),       // red
        merged: dyn(light: rgb(0x6639BA), dark: rgb(0xB48CFA)),    // purple
        neutral: Color.primary.opacity(0.65),
        info: dyn(light: rgb(0x006A85), dark: rgb(0x3DE1FF)),     // teal
        buttonFill: 0.08, buttonHoverFill: 0.14,
        stateFont: .system(size: 12, weight: .semibold), titleFont: .system(size: 14, weight: .semibold),
        rowTitleFont: .system(size: 13, weight: .semibold), metaFont: .system(size: 12), smallFont: .system(size: 11),
        buttonFont: .callout.weight(.semibold), iconFont: .system(size: 11, weight: .semibold),
        monoFont: .system(size: 11, design: .monospaced),
        cardRadius: 10, capsuleRadius: 22, islandRadius: 18, islandOpenRadius: 20, buttonRadius: 7)

    /// Every theme; renders and the contrast test loop over it.
    static let all: [PopupTheme] = [nativeGlass]

    /// A dynamic colour from a light/dark pair (Increase Contrast uses the pair too).
    static func dyn(light: NSColor, dark: NSColor) -> Color {
        Color(nsColor: NSColor(name: nil) {
            $0.bestMatch(from: [.aqua, .darkAqua, .accessibilityHighContrastAqua, .accessibilityHighContrastDarkAqua])
                .map { [.darkAqua, .accessibilityHighContrastDarkAqua].contains($0) } == true ? dark : light
        })
    }

    static func rgb(_ hex: UInt32) -> NSColor {
        NSColor(srgbRed: CGFloat(hex >> 16 & 0xFF) / 255, green: CGFloat(hex >> 8 & 0xFF) / 255, blue: CGFloat(hex & 0xFF) / 255, alpha: 1)
    }
}

private struct PopupThemeKey: EnvironmentKey {
    static let defaultValue = PopupTheme.nativeGlass
}

extension EnvironmentValues {
    /// The pop-up theme the shapes draw with.
    var popupTheme: PopupTheme {
        get { self[PopupThemeKey.self] }
        set { self[PopupThemeKey.self] = newValue }
    }
}
