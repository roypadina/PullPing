import XCTest
@testable import PullPing
@testable import PullPingCore

/// The app beside the `pullping` command: one preferences store in memory, both writing it.
@MainActor
final class StoreConfigTests: XCTestCase {
    private func command(_ line: String..., prefs: Prefs) {
        let result = AutomationCLI.run(line, store: AutomationStore(url: nil), env: [:], now: Date(), prefs: prefs)
        XCTAssertEqual(result.status, 0, result.error)
    }

    func testACommandReachesTheAppAndNeitherLosesTheOthersChange() throws {
        let store = Fixtures.sampleStore(), prefs = Prefs.memory()
        prefs.set(DefaultsKey.settings, try JSONEncoder().encode(store.settings))
        prefs.set(DefaultsKey.accounts, try JSONEncoder().encode(store.accounts))
        store.prefs = prefs

        command("settings", "set", "updateKindsByRepo", #"{"octo-org/widgets":["merged"]}"#, "--merge", prefs: prefs)
        command("accounts", "disable", store.accounts[0].login, prefs: prefs)
        XCTAssertTrue(store.settings.updateKindsByRepo.isEmpty, "not told yet")
        // The app saves before it was told: another entry of the same object, and another field of the same account.
        store.settings.updateKindsByRepo["octo-org/api"] = []
        store.accounts[0].label = "Work"
        XCTAssertEqual(prefs.settings.updateKindsByRepo, ["octo-org/widgets": [.merged], "octo-org/api": []])
        XCTAssertEqual([prefs.accounts[0].label, "\(prefs.accounts[0].enabled)"], ["Work", "false"])

        prefs.changed = false
        store.pickUp()
        XCTAssertEqual(store.settings, prefs.settings)
        XCTAssertFalse(store.accounts[0].enabled)
        XCTAssertFalse(prefs.changed, "taking a change in writes nothing: that could undo the next one")
    }
}
