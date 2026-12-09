import AppKit
import PullPingCore
import SwiftUI
import XCTest
@testable import PullPing

/// Pop-up styles: stack math and the Island's contrast. Pure, no windows.
@MainActor
final class PopupStyleTests: XCTestCase {
    func test_stackOffsets() {
        XCTAssertEqual(NotificationPanels.stackOffsets([120, 44, 36, 36], gap: 8, room: 600), [0, 128, 180, 224])
        XCTAssertEqual(NotificationPanels.stackOffsets([120, 120], gap: 8, room: 100), [0, 0], "clamps to the last slot that fits")
    }

    /// Every stack that can be on screen with grouping off, a style picked per case, a note or a Preview beside a pill: opening
    /// any pill (hover or pin) pushes the panels below it down, never covers them; panels above it, and the open one, stay put;
    /// "+N more" stays last; everything fits a small laptop screen (room = visibleFrame below the menu bar, minus the margin).
    func test_stackNeverCovers() {
        func model(_ c: PopupCase, _ style: AlertStyle) -> PanelModel {
            let m = PanelModel.sample(c)
            m.style = style
            return m
        }
        let room: CGFloat = 640  // a 13" MacBook Air at its largest text size: ~670 pt visible
        let stacks: [[PanelModel]] = [
            [model(.review, .hairline), model(.direct, .capsule), model(.comments, .island), model(.more, .island)],  // default ladder, grouping off
            [model(.comments, .island), model(.direct, .island), model(.ready, .capsule), model(.more, .capsule)],     // pills picked in Settings
            [model(.review, .capsule), model(.fix, .capsule), model(.direct, .capsule), model(.more, .island)],
            [model(.note, .hairline), model(.comments, .island)],                                                    // a note beside a pill
            [model(.comments, .island), model(.update, .capsule)],                                                   // Preview beside a pill
        ]
        for (n, stack) in stacks.enumerated() {
            let closed = NotificationPanels.stackOffsets(stack.map(\.visualHeight), gap: 8, room: room)
            for (i, opened) in stack.enumerated() where opened.style.collapsed != nil && opened.moreCount == nil && opened.visualHeight < opened.style.expanded.height {
                opened.hovered = true
                let heights = stack.map(\.visualHeight)
                let offsets = NotificationPanels.stackOffsets(heights, gap: 8, room: room)
                XCTAssertEqual(offsets[i], closed[i], "stack \(n): the opened panel stays put")
                XCTAssertEqual(Array(offsets[..<i]), Array(closed[..<i]), "stack \(n): panels above stay put")
                var drawn = heights  // what is on screen: the opened pill at its full height, whatever the layout reserved
                drawn[i] = opened.style.expanded.height
                for k in 1..<stack.count {
                    XCTAssertGreaterThanOrEqual(offsets[k], offsets[k - 1] + drawn[k - 1], "stack \(n), panel \(i) open: \(k) is not covered")
                }
                XCTAssertLessThanOrEqual(offsets.last! + drawn.last!, room, "stack \(n): inside the screen")
                opened.hovered = false
            }
            XCTAssertEqual(NotificationPanels.stackOffsets(stack.map(\.visualHeight), gap: 8, room: room), closed, "stack \(n): back up when it closes")
        }
    }

    /// Hairline's height reserves the open card; a compact style its row, unless pinned or a note; the summary never opens.
    func test_visualHeight() {
        let model = PanelModel.sample(.comments)
        model.style = .island
        XCTAssertEqual(model.visualHeight, 36)
        model.pinned = true
        XCTAssertEqual(model.visualHeight, 128)
        let note = PanelModel.sample(.note)
        note.style = .capsule
        XCTAssertEqual(note.visualHeight, 116)
        let more = PanelModel.sample(.more)
        (more.style, more.pinned) = (.capsule, true)
        XCTAssertEqual(more.visualHeight, 44)
        let card = PanelModel.sample(.review)
        XCTAssertEqual(card.visualHeight, 120)
    }

    /// Bursts: one item keeps its own style, a second folds them into a Digest, later ones join it; grouping off stacks.
    func test_digestPlacement() {
        typealias P = NotificationPanels
        XCTAssertEqual(P.placement(itemPanels: 0, digestShowing: false, grouping: true), .own)
        XCTAssertEqual(P.placement(itemPanels: 1, digestShowing: false, grouping: true), .newDigest)
        XCTAssertEqual(P.placement(itemPanels: 3, digestShowing: false, grouping: true), .newDigest)
        XCTAssertEqual(P.placement(itemPanels: 0, digestShowing: true, grouping: true), .intoDigest)
        XCTAssertEqual(P.placement(itemPanels: 1, digestShowing: false, grouping: false), .own)
        XCTAssertEqual(P.placement(itemPanels: 0, digestShowing: true, grouping: false), .own)
        XCTAssertTrue(P.isItemPanel("PR_1", note: false))
        for (id, note) in [(nil, false), (P.previewID, false), (P.digestID, false), ("note:x", true)] as [(String?, Bool)] {
            XCTAssertFalse(P.isItemPanel(id, note: note), id ?? "summary")
        }
    }

    /// The hide timer leaves alerts, pinned panels and a Digest with an alert or an offer row; a Digest of banners hides.
    func test_staysUp() {
        let digest = PanelModel.sampleDigest(6)
        digest.alert = false
        digest.rows.forEach { $0.alert = false }
        XCTAssertTrue(NotificationPanels.staysUp(digest), "the update row offers Run Deploy Preview")
        digest.rows.removeAll { !$0.actions.isEmpty }
        XCTAssertFalse(NotificationPanels.staysUp(digest), "banners only")
        digest.rows[0].alert = true
        XCTAssertTrue(NotificationPanels.staysUp(digest))
        let offer = PanelModel.sample(.update)
        offer.alert = false
        XCTAssertFalse(NotificationPanels.staysUp(offer), "a single panel relies on its pin")
        offer.pinned = true
        XCTAssertTrue(NotificationPanels.staysUp(offer))
        XCTAssertEqual(AlertStyle.perCase, [.hairline, .capsule, .island])
    }

    /// The Digest grows a row at a time up to five; more go to the footer, which the app words.
    func test_digestContent() {
        XCTAssertEqual(PanelModel.sampleDigest(2).visualHeight, 36 + 2 * 50 + 44)
        XCTAssertEqual(PanelModel.sampleDigest(6).visualHeight, AlertStyle.digest.expandedHeight, "capped at five rows")
        func content(_ model: PanelModel) -> PopupContent {
            NotificationContent(model: model, onOpen: {}, onSnooze: {}, onMute: {}, onDismiss: {}, onHover: { _ in }).content
        }
        let six = content(PanelModel.sampleDigest(6))
        XCTAssertEqual(six.rows.count, 6)
        XCTAssertEqual(six.detail, "+1 more in the window")
        XCTAssertEqual(six.state, "6 pull request updates")
        XCTAssertEqual(six.rows.first?.meta, "acme/api #214 · now")
        XCTAssertEqual(six.rows[2].meta, "acme/cli #131 · 4 min")
        XCTAssertNil(content(PanelModel.sampleDigest(5)).detail)
        XCTAssertEqual(content(PanelModel.sampleDigest(1)).state, "1 pull request update")
        XCTAssertEqual(NotificationContent.ago(Date(timeIntervalSince1970: 0), now: Date(timeIntervalSince1970: 3 * 3600)), "3 h")
    }

    /// Every sample really is its case, so Preview and the pictures show what they say.
    func test_samplesMatchTheirCase() {
        for c in PopupCase.allCases where c != .note && c != .more {
            let model = PanelModel.sample(c)
            XCTAssertEqual(Notify.popupCase(model.events, pr: model.pr), c, c.rawValue)
        }
    }

    /// Every text token of every theme reaches 4.5:1, light and dark: ink, secondary ink and each level hue on the opaque card
    /// surface and on the Island, and the filled button's text on each hue. A new theme is checked by adding it to `all`.
    func test_themeContrast() {
        var dark = EnvironmentValues()
        dark.colorScheme = .dark
        var light = EnvironmentValues()
        light.colorScheme = .light
        typealias RGB = (Double, Double, Double)
        func rgb(_ color: Color, _ env: EnvironmentValues, over base: RGB) -> RGB {
            let r = color.resolve(in: env)  // red/green/blue are gamma-encoded sRGB; blend there, as the screen does
            let a = Double(r.opacity)
            return (Double(r.red) * a + base.0 * (1 - a), Double(r.green) * a + base.1 * (1 - a), Double(r.blue) * a + base.2 * (1 - a))
        }
        func ratio(_ a: RGB, _ b: RGB) -> Double {
            func lin(_ c: Double) -> Double { c <= 0.04045 ? c / 12.92 : pow((c + 0.055) / 1.055, 2.4) }
            func lum(_ c: RGB) -> Double { 0.2126 * lin(c.0) + 0.7152 * lin(c.1) + 0.0722 * lin(c.2) }
            let (x, y) = (lum(a), lum(b))
            return (max(x, y) + 0.05) / (min(x, y) + 0.05)
        }
        XCTAssertEqual(ratio((1, 1, 1), (0, 0, 0)), 21, accuracy: 0.01, "the formula: white on black is 21:1")
        XCTAssertEqual(ratio(rgb(.white, light, over: (0, 0, 0)), rgb(.black, light, over: (1, 1, 1))), 21, accuracy: 0.01)
        XCTAssertNotEqual(rgb(Theme.needsYou, dark, over: (0, 0, 0)).0, rgb(Theme.needsYou, light, over: (0, 0, 0)).0, accuracy: 0.01,
                          "dynamic hues resolve per environment")
        for theme in PopupTheme.all {
            // (background, environment): the card in light and dark, and the Island (always dark).
            for (place, background, env) in [("card light", theme.surfaceOpaque, light), ("card dark", theme.surfaceOpaque, dark),
                                              ("island", theme.islandFill, dark)] {
                let base = rgb(background, env, over: (1, 1, 1))
                var texts: [(String, Color)] = [("ink", theme.ink), ("secondaryInk", theme.secondaryInk)]
                texts += PopupLevel.allCases.map { ("\($0)", theme.hue($0)) }
                for (name, color) in texts {
                    XCTAssertGreaterThanOrEqual(ratio(rgb(color, env, over: base), base), 4.5, "\(theme.id) \(place): \(name)")
                }
                for level in PopupLevel.allCases {
                    let fill = rgb(theme.hue(level), env, over: base)
                    XCTAssertGreaterThanOrEqual(ratio(rgb(theme.onSignal, env, over: fill), fill), 4.5, "\(theme.id) \(place): onSignal on \(level)")
                }
            }
        }
    }
}

/// Review renders for Roy: every style × case × light/dark, the default ladder, a stack, Settings › Pop-ups and the Guide pages,
/// with an index.html. Skipped unless RENDER_STYLES is set (1 = build/popup-styles).
///   RENDER_STYLES=1 swift test --filter ScreenshotRenderTests/test_renderStyles
extension ScreenshotRenderTests {
    func test_renderStyles() throws {
        guard let flag = ProcessInfo.processInfo.environment["RENDER_STYLES"] else { throw XCTSkip("set RENDER_STYLES=1 to render") }
        let dir = URL(fileURLWithPath: flag == "1" ? FileManager.default.currentDirectoryPath + "/build/popup-styles" : flag)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        var sections: [(title: String, note: String, images: [String])] = []
        func file(_ name: String) -> URL { dir.appendingPathComponent(name + ".png") }

        func content(_ model: PanelModel, open: Bool) -> NotificationContent {
            NotificationContent(model: model, onOpen: {}, onSnooze: {}, onMute: {}, onDismiss: {}, onHover: { _ in }, forceExpanded: open)
        }
        /// A panel on a desktop-like backdrop, `pad` around its whole (fixed) frame.
        @discardableResult
        func shot(_ name: String, _ model: PanelModel, open: Bool, dark: Bool, appearance: NSAppearance.Name? = nil,
                  theme: PopupTheme = .nativeGlass) throws -> NSBitmapImageRep {
            let size = model.style.panelSize
            return try render(content(model, open: open).environment(\.popupTheme, theme).padding(16).background(Self.backdrop(dark)),
                              size: NSSize(width: size.width + 32, height: size.height + 32), dark: dark, appearance: appearance, to: file(name))
        }
        func styled(_ c: PopupCase, _ style: AlertStyle, edit: (PanelModel) -> Void = { _ in }) -> PanelModel {
            let model = PanelModel.sample(c)
            model.style = style
            edit(model)
            return model
        }
        let modes = [("light", false), ("dark", true)]

        // The default ladder: each case as it first appears.
        var ladder: [String] = []
        for c in PopupCase.allCases {
            for (mode, dark) in modes {
                let name = "ladder-\(c.rawValue)-\(mode)"
                let model = styled(c, c.defaultStyle) { $0.pinned = $0.actions.contains { $0.id != Automation.handlerID } && $0.note == nil }
                try shot(name, model, open: false, dark: dark)
                ladder.append(name)
            }
        }
        sections.append(("Default ladder", "Each case in its default style, as it first appears (an offer starts open; notes are always open).", ladder))

        // A real stack: three panels and the "+N more" summary in slot 4, at the live offsets.
        var stack: [String] = []
        for hover in [false, true] {
            for (mode, dark) in modes {
                let models = [PopupCase.review, .direct, .comments, .more].map { styled($0, $0.defaultStyle) }
                models[1].hovered = hover  // the open Capsule pushes the panels below it down
                let offsets = NotificationPanels.stackOffsets(models.map(\.visualHeight), gap: 8, room: 900)
                let height = zip(models, offsets).map { $1 + $0.visualHeight }.max()! + 32 + 18
                let view = ZStack(alignment: .topTrailing) {
                    ForEach(Array(models.enumerated()), id: \.offset) { i, model in
                        content(model, open: hover && i == 1)
                            .offset(x: model.style.inset, y: offsets[i])
                            .zIndex(hover && i == 1 ? 10 : Double(i))
                    }
                }
                .padding(EdgeInsets(top: 16, leading: 16, bottom: 16, trailing: 16 + 24))
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topTrailing)
                .background(Self.backdrop(dark))
                let name = "stack\(hover ? "-hover" : "")-\(mode)"
                try render(view, size: NSSize(width: Theme.panelWidth + 32 + 48, height: height), dark: dark, to: file(name))
                stack.append(name)
            }
        }
        sections.append(("Stack (grouping off)", "With Group bursts off: review (Hairline), mention (Capsule), comment (Island) and the \"3 more\" summary (Island) in slot 4. -hover: the Capsule opened by the pointer pushes the panels below it down.", stack))

        // Every theme × style × case, collapsed (c) and open (x): a new theme or shape is rendered here without edits.
        for theme in PopupTheme.all {
        for style in AlertStyle.perCase {
            var images: [String] = []
            for c in PopupCase.allCases {
                let states: [(String, Bool)] = style == .hairline || c == .note ? [("x", true)] : c == .more ? [("c", false)] : [("c", false), ("x", true)]
                for (state, open) in states {
                    for (mode, dark) in modes {
                        let name = "\(theme.id)-\(style.rawValue)-\(c.rawValue)-\(state)-\(mode)"
                        let bitmap = try shot(name, styled(c, style), open: open, dark: dark, theme: theme)
                        images.append(name)
                        if style == .island, dark, let light = NSBitmapImageRep(data: try Data(contentsOf: file(name.replacingOccurrences(of: "-dark", with: "-light")))) {
                            // The Island is the same in both appearances, minus the backdrop: compare its middle row.
                            let y = 16 + 18
                            for x in stride(from: 40, to: Int(Theme.panelWidth) - 40, by: 7) {
                                XCTAssertEqual(Self.pixel(bitmap, (x + 16 + 24) * 2, y * 2), Self.pixel(light, (x + 16 + 24) * 2, y * 2), "\(name) x=\(x)")
                            }
                        }
                    }
                }
            }
            for extra in ["offer", "long"] {
                for (state, open) in style == .hairline || extra == "offer" ? [("x", true)] : [("c", false), ("x", true)] {
                    for (mode, dark) in modes {
                        let name = "\(theme.id)-\(style.rawValue)-\(extra)-\(state)-\(mode)"
                        try shot(name, extra == "offer" ? Self.offer(style) : Self.long(style), open: open, dark: dark, theme: theme)
                        images.append(name)
                    }
                }
            }
            sections.append(("\(theme.name) · \(style.rawValue.capitalized)", "c = collapsed, x = open (forced; live it opens on hover or the pin). offer = Run buttons + Handle with Agent; long = long title, repo and \"Team review requested · 3 updates\".", images))
        }

        }

        // The Digest: 2 rows, 5 rows, and 6 (five shown, "+1 more" in the footer).
        var digests: [String] = []
        for theme in PopupTheme.all {
            for count in [2, 5, 6] {
                for (mode, dark) in modes {
                    let name = "\(theme.id)-digest-\(count)-\(mode)"
                    try shot(name, PanelModel.sampleDigest(count), open: true, dark: dark, theme: theme)
                    digests.append(name)
                }
            }
        }
        sections.insert(("Digest", "The default when two or more notifications are on screen together (Settings › Pop-ups › Group bursts into a Digest). Newest first; each row has its own button; the footer holds the one filled button.", digests), at: 0)

        // Click-through guard: a collapsed compact panel's frame is transparent where only the open card would draw.
        for style in [AlertStyle.capsule, .island, .digest] {
            let model = style == .digest ? PanelModel.sampleDigest(2) : styled(.comments, style)
            let size = style.panelSize
            let bitmap = try render(content(model, open: false), size: NSSize(width: size.width, height: size.height), dark: false,
                                    transparent: true, to: file("alpha-\(style.rawValue)"))
            let below = style == .digest ? Int(model.visualHeight) + 40 : 100  // the Digest: past its last row
            XCTAssertEqual(bitmap.colorAt(x: Int(size.width), y: below * 2)?.alphaComponent, 0, "\(style) collapsed: empty below the row")
            XCTAssertGreaterThan(bitmap.colorAt(x: Int(size.width), y: 10 * 2)?.alphaComponent ?? 0, 0.9, "\(style) collapsed: the row is opaque")
            try? FileManager.default.removeItem(at: file("alpha-\(style.rawValue)"))
        }

        // Settings › Pop-ups (defaults, and one changed so Restore Defaults is on), plus two older tabs at the new 650 width.
        var settings: [String] = []
        let changed = Fixtures.sampleStore()
        changed.settings.alertStyles = [.comments: .capsule]
        for (mode, dark) in modes {
            for (name, view, height) in [("settings-popups", AnyView(PopupStyleTab(store: Fixtures.sampleStore())), PopupStyleTab.height),
                                         ("settings-popups-changed", AnyView(PopupStyleTab(store: changed)), PopupStyleTab.height),
                                         ("settings-notifications-650", AnyView(NotificationsTab(store: Fixtures.sampleStore())), NotificationsTab.height),
                                         ("settings-general-650", AnyView(GeneralTab(store: Fixtures.sampleStore())), GeneralTab.height)] {
                try render(view, size: NSSize(width: 650, height: height), dark: dark, to: file("\(name)-\(mode)"))
                settings.append("\(name)-\(mode)")
            }
        }
        sections.append(("Settings › Pop-ups", "New tab after Notifications; the Settings window is 650 pt wide now (was 580) so nine toolbar tabs fit — toolbar overflow is a live-only check.", settings))

        // The Guide and What's New pages this change adds or updates, as the guide window shows them.
        var guide: [String] = []
        for (mode, dark) in modes {
            for (list, ids) in [(GuideApp.tour, ["notifications", "pop-up-style"]), (GuideApp.news, ["pop-up-styles", "digest", "style-per-case"])] {
                let isNews = list.first?.list == .news
                // As a user updating from 0.8.1 sees them: What's New badges, tour capsules for new and updated pages.
                let labels = isNews ? list.map { GuidePageLabel(badge: GuideSchedule.badge($0, seen: "0.8.1").text) }
                    : list.map { GuidePageLabel(badge: GuideSchedule.tourCapsule($0, tourSeen: "0.8.1")) }
                for id in ids {
                    let model = GuideModel(pages: list, labels: labels, isNews: isNews)
                    model.page = try XCTUnwrap(list.firstIndex { $0.id == id })
                    let name = "\(isNews ? "news" : "tour")-\(id)-\(mode)"
                    try render(GuideView(model: model, close: {}), size: NSSize(width: 560, height: 520), dark: dark, to: file(name))
                    guide.append(name)
                }
            }
        }
        sections.insert(("Guide + What's New", "What's New: pop-up-styles (hero) and style-per-case; tour: pop-up-style (new, after notifications) and notifications (stamped updated NEXT). Badges read \"New in NEXT\" until the release stamps them.", guide), at: 0)

        try Self.writeIndex(sections, to: dir)
    }

    static func pixel(_ rep: NSBitmapImageRep, _ x: Int, _ y: Int) -> [Int] {
        var p = [Int](repeating: 0, count: 4)
        rep.getPixel(&p, atX: x, y: y)
        return p
    }

    static func backdrop(_ dark: Bool) -> some View {
        LinearGradient(colors: dark ? [Color(white: 0.16), Color(white: 0.26)] : [Color(white: 0.80), Color(white: 0.90)],
                       startPoint: .topLeading, endPoint: .bottomTrailing)
    }

    /// Run buttons and Handle with Agent with its chevron: the compact button row.
    static func offer(_ style: AlertStyle) -> PanelModel {
        let model = PanelModel.sample(.update)
        model.style = style
        model.actions += [PanelAction(id: UUID(), title: "Run Changelog") {}, PanelAction(id: UUID(), title: "Run Cleanup") {},
                          PanelAction(id: Automation.handlerID, title: "Handle with Agent") {},
                          PanelAction(id: Automation.handlerMenuActionID, title: "More Handle with Agent choices", run: {}, menu: { NSMenu() })]
        model.pinned = true
        return model
    }

    static func long(_ style: AlertStyle) -> PanelModel {
        let model = PanelModel.sample(.review)
        model.style = style
        model.pr.repo = "acme-platform/payments-reconciliation-service"
        model.pr.number = 10482
        model.pr.title = "Move the nightly reconciliation job to the new queue and retry failed batches with backoff"
        model.pr.roles = [.teamReviewRequested]
        model.events = (1...3).map {
            PREvent(id: "L\($0)", prID: model.pr.id, kind: .reviewRequested, actor: "riley", at: Date(timeIntervalSince1970: 1_796_000_000),
                    summary: "via team core", url: nil, isOwn: false)
        }
        return model
    }

    static func writeIndex(_ sections: [(title: String, note: String, images: [String])], to dir: URL) throws {
        var html = """
        <!doctype html><meta charset="utf-8"><title>PullPing pop-up styles</title>
        <style>body{font:14px -apple-system;margin:24px;background:#f4f4f6}h2{margin-top:36px}p{color:#555;max-width:900px}
        .g{display:flex;flex-wrap:wrap;gap:14px}figure{margin:0;background:#fff;padding:8px;border-radius:8px}
        figcaption{font:12px ui-monospace,monospace;color:#666;margin-top:4px}img{display:block;max-width:100%;height:auto}</style>
        <h1>PullPing pop-up styles (feature/popup-styles)</h1>
        <p>Offscreen renders at 2×, shown at 1×. Material renders flat offscreen (no blur of what is behind). Animations show their first frame.</p>

        """
        for section in sections {
            html += "<h2>\(section.title)</h2><p>\(section.note)</p><div class=g>"
            for image in section.images {
                let width = (NSImage(contentsOf: dir.appendingPathComponent(image + ".png"))?.size.width ?? 400)
                html += "<figure><img src=\"\(image).png\" width=\(Int(width))><figcaption>\(image)</figcaption></figure>"
            }
            html += "</div>\n"
        }
        try html.write(to: dir.appendingPathComponent("index.html"), atomically: true, encoding: .utf8)
    }
}
