import AppKit
import PullPingCore
import SwiftUI
import XCTest
@testable import PullPing

/// The open pop-up: its words, colours by whose turn it is, the ring, and the selection and keys of its list.
@MainActor
final class LookTests: XCTestCase {
    private let store = Fixtures.sampleStore()
    private func pr(_ id: String) -> TrackedPR { store.tracked.prs[id]! }

    func test_headlineSaysHowThingsAre() {
        func say(_ needs: Int, _ open: Int, accounts: Bool = true, firstSync: Bool = false, failed: Bool = false) -> String {
            LookText.headline(needs: needs, open: open, accounts: accounts, firstSync: firstSync, failed: failed)
        }
        XCTAssertEqual(say(10, 20), "10 of 20 need you")
        XCTAssertEqual(say(1, 20), "1 of 20 needs you")
        XCTAssertEqual(say(0, 20), "All clear. Nothing needs you")
        XCTAssertEqual(say(0, 0), "Nothing open. Enjoy the quiet")
        XCTAssertEqual(say(0, 0, firstSync: true), "Getting your pull requests")
        XCTAssertEqual(say(0, 0, firstSync: true, failed: true), "Nothing loaded yet")
        XCTAssertEqual(say(0, 0, accounts: false), "Welcome! Connect GitHub to start")
    }

    /// The colour is whose turn it is, the icon the kind; the header's number is the Needs Me list's and the menu bar's.
    func test_statesAndKinds() {
        XCTAssertEqual(["PR_2", "PR_1", "PR_3", "PR_10", "PR_8", "PR_4", "PR_7", "PR_6"].map { LookState(pr($0)) },
                       [.fix, .ready, .turn, .waiting, .waiting, .quiet, .done, .quiet])
        XCTAssertEqual(["PR_2", "PR_3", "I_1", "D_1"].map { pr($0).kindSymbol }, [PullGlyph.symbol, "eye", Filter.issues.symbol, Filter.discussions.symbol])
        XCTAssertEqual(["PR_2", "PR_3", "I_1", "D_1"].map { pr($0).kindWord }, ["Pull request", "Review", "Issue", "Discussion"])
        let summary = LookSummary(store: store, scope: .all), needs = store.prs(.all, .needsMe).count
        XCTAssertEqual(summary.counts.filter(\.state.needsMe).reduce(0) { $0 + $1.count }, needs)
        XCTAssertEqual(summary.headline, "\(needs) of \(summary.counts.reduce(0) { $0 + $1.count }) need you")
        XCTAssertLessThanOrEqual(summary.counts.count, 5, "more arcs than that are unreadable")
    }

    /// Every item that needs me says why in words, not only by its colour.
    func test_needsMeAlwaysHasAPill() {
        for pr in store.prs(.all, .needsMe) {
            let state = LookState(pr)
            XCTAssertTrue(pr.pills(counting: Set(NeedReason.counted)).contains { $0.level == state.level }, "\(pr.id): \(state)")
        }
        XCTAssertEqual(pr("I_6").pills(counting: Set(NeedReason.counted)).first?.text, "Waiting for your reply")
        XCTAssertEqual(pr("PR_10").pills(counting: Set(NeedReason.counted)).map(\.text), pr("PR_10").chips.map(\.text), "nothing added when it waits on others")
    }

    func test_detailsAreFullSentences() {
        func details(_ id: String, agent: [String] = []) -> [String: [String]] {
            Dictionary(uniqueKeysWithValues: LookText.details(pr(id), counting: Set(NeedReason.counted), me: "dana", agent: agent, now: Date()).map { ($0.heading, $0.lines) })
        }
        let fix = details("PR_2", agent: ["A Claude session is linked to it."])
        XCTAssertEqual(fix["Your turn"], ["Address the review, then push."])
        XCTAssertEqual(fix["Reviewers"], ["carol asked for changes."])
        XCTAssertEqual(fix["Checks"], ["test (macos-14) failed. 1 of 2 passed."])
        XCTAssertEqual(fix["Agent"], ["A Claude session is linked to it."])
        XCTAssertEqual(details("PR_9")["Reviewers"], ["You asked for changes."])
        XCTAssertEqual(details("PR_1")["Checks"], ["All 2 checks passed."])
        XCTAssertEqual(details("PR_12")["Branch"]?.last, "GitHub merges it by itself when it is ready.")
        XCTAssertEqual(details("D_1")["Discussion"], ["Opened by dana in Q&A.", "No answer is marked yet."])
        XCTAssertNil(details("I_1")["Reviewers"], "pull requests only")
    }

    /// The arcs fill the circle in order, and a small share still shows.
    func test_ringArcs() {
        let arcs = LookRing.arcs([1, 200, 3])
        XCTAssertEqual(arcs.count, 3)
        XCTAssertTrue(arcs.allSatisfy { $0.to - $0.from > 0.01 })
        XCTAssertTrue(zip(arcs, arcs.dropFirst()).allSatisfy { $0.to < $1.from })
        XCTAssertLessThanOrEqual(arcs.last!.to, 1)
        XCTAssertTrue(LookRing.arcs([]).isEmpty)
        XCTAssertEqual(LookRing.arcs([4]).first?.to, 1, "one state: a closed ring")
    }

    func test_rangeSelection() {
        let rows = ["a", "b", "c", "d"]
        XCTAssertEqual(StatusPanelView.range("b", "d", rows), ["b", "c", "d"])
        XCTAssertEqual(StatusPanelView.range("d", "b", rows), ["b", "c", "d"])
        XCTAssertEqual(StatusPanelView.range(nil, "c", rows), ["c"])
        XCTAssertEqual(StatusPanelView.range("gone", "c", rows), ["c"])
        XCTAssertEqual(StatusPanelView.range("a", "gone", rows), [])
        XCTAssertEqual(StatusPanelView.clicked("b", [], ["a", "c"], anchor: "a", rows), ["b"])
        XCTAssertEqual(StatusPanelView.clicked("b", .command, ["a"], anchor: "a", rows), ["a", "b"])
        XCTAssertEqual(StatusPanelView.clicked("a", .command, ["a"], anchor: "a", rows), [])
        XCTAssertEqual(StatusPanelView.clicked("c", .shift, ["a"], anchor: "a", rows), ["a", "b", "c"])
    }

    // MARK: Keys

    /// Says it is key without ever being on screen, so SwiftUI gives the list its focus.
    private final class KeyWindow: NSWindow {
        override var isKeyWindow: Bool { true }
        override var canBecomeKey: Bool { true }
    }

    private func open(_ store: Store) -> NSWindow {
        let defaults = UserDefaults(suiteName: "look-\(UUID().uuidString)")!
        let host = NSHostingView(rootView: StatusPanelView(store: store).defaultAppStorage(defaults))
        host.frame = NSRect(origin: .zero, size: StatusPanelView.size)
        let window = KeyWindow(contentRect: host.frame, styleMask: [.borderless], backing: .buffered, defer: false)
        window.isReleasedWhenClosed = false
        window.contentView = host
        host.layoutSubtreeIfNeeded()
        settle()
        return window
    }

    private func settle() { RunLoop.main.run(until: Date().addingTimeInterval(0.15)) }

    private func press(_ window: NSWindow, _ characters: String, code: UInt16 = 0, _ flags: NSEvent.ModifierFlags = []) {
        for type in [NSEvent.EventType.keyDown, .keyUp] {
            window.sendEvent(NSEvent.keyEvent(with: type, location: .zero, modifierFlags: flags, timestamp: ProcessInfo.processInfo.systemUptime,
                                              windowNumber: window.windowNumber, context: nil, characters: characters, charactersIgnoringModifiers: characters,
                                              isARepeat: false, keyCode: code)!)
        }
        settle()
    }

    private let down = String(UnicodeScalar(NSDownArrowFunctionKey)!), up = String(UnicodeScalar(NSUpArrowFunctionKey)!)
    private func rows(_ store: Store) -> [String] { Filter.needsMe.sections(store.prs(.all, .needsMe)).flatMap(\.prs).map(\.id) }
    private func muted(_ store: Store) -> Set<String> { Set(store.tracked.prs.values.filter(\.muted).map(\.id)).subtracting(["PR_6"]) }

    /// Arrows walk the list from the top without a click, ⇧ extends, and the letter keys act on the selection (M mutes).
    func test_keysWalkAndAct() {
        let rows = rows(store)
        let window = open(store)
        press(window, down, code: 125, .function)
        press(window, down, code: 125, .function)
        press(window, up, code: 126, .function)
        press(window, down, code: 125, [.function, .shift])
        press(window, "m", code: 46)
        XCTAssertEqual(muted(store), Set(rows.prefix(2)))
        XCTAssertTrue(window.firstResponder?.tryToPerform(#selector(NSResponder.selectAll(_:)), with: nil) ?? false, "⌘A's menu item reaches the list")
        settle()
        press(window, "h", code: 4)
        XCTAssertTrue(Set(rows).isSubset(of: store.tracked.prs.values.filter(\.hidden).map(\.id) + rows.prefix(2)))
    }
}
