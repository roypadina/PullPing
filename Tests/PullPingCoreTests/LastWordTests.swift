import XCTest
@testable import PullPingCore

final class LastWordTests: XCTestCase {
    let account = Account(login: "dana")
    let hub = FakeDiscussions()
    let clock = Clock()
    var store = StateStore(url: nil)

    func at(_ seconds: TimeInterval) -> Date { t0.addingTimeInterval(seconds) }

    @discardableResult func poll(_ seconds: TimeInterval, discussions: Bool = false, bots: Bool = false) async throws -> AccountResult {
        let clock = clock
        clock.now = at(seconds)
        let poller = Poller(transport: hub.transport, tokenProvider: { _ in "t" }, state: store, settings: {
            var settings = AppSettings()
            settings.trackDiscussions = discussions
            settings.countBotIssues = bots
            return settings
        }, now: { clock.now })
        let result = await poller.poll(account: account)
        return try XCTUnwrap(result)
    }

    /// Issue `id` in `repo` with its comments, as GitHub has it at `updated`.
    func issue(_ id: String = "I_1", repo: String = "Dana/app", author: String = "alice", bot: Bool = false, updated: Date = t0,
               comments: [FakeDiscussions.Said] = [], older: Int = 0, state: String = "OPEN") {
        hub.github.prs[id] = .init(updatedAt: updated, state: state, node: issueNode(id, number: 1, author: author, updatedAt: updated, state: state, repo: repo,
                                                                                     createdAt: at(-9000)), issue: true)
        hub.github.watched = state == "OPEN" ? Array(Set(hub.github.watched + [id])).sorted() : hub.github.watched.filter { $0 != id }
        hub.issueComments[id] = (author: author, bot: bot, comments: comments, older: older)
    }

    func item(_ id: String = "I_1") throws -> TrackedPR { try XCTUnwrap(store.state.prs[id]) }
    func asked() -> [[String]] {
        hub.transport.requests.map(FakeTransport.operation).filter { $0.name == "LastWords" }.map { $0.variables["ids"] as? [String] ?? [] }
    }

    /// An issue tracked before the update, already read: found waiting, without an event, until I reply.
    func testWaitsForMeUntilIReply() async throws {
        issue(comments: [.init(author: "dana", at: at(-500)), .init(author: "bob", at: at(-400))])
        try await poll(0)
        store.update { $0.prs["I_1"]?.lastWord = nil }  // state written before the update
        let result = try await poll(180)
        XCTAssertTrue(result.events.isEmpty)
        XCTAssertEqual(result.stats.lastWords, 1)
        XCTAssertEqual(try item().lastWord, LastWord(login: "bob", at: at(-400), waits: true, seen: t0))
        XCTAssertEqual(Attention.needReason(try item()), .waitingReply)
        try await poll(360)
        XCTAssertEqual(asked().count, 2, "nothing changed, nothing asked")

        issue(updated: at(400), comments: [.init(author: "bob", at: at(-400)), .init(author: "Dana", at: at(400))])
        try await poll(540)
        XCTAssertEqual(try item().lastWord?.waits, false)
        XCTAssertNil(Attention.needReason(try item()))

        // A new comment is new first; read, it waits for me.
        issue(updated: at(600), comments: [.init(author: "bob", at: at(600))])
        try await poll(720)
        store.update { Attention.markRead(&$0.prs["I_1"]!, now: self.at(720)) }
        XCTAssertEqual(Attention.needReason(try item()), .waitingReply)
    }

    func testTheOpeningCountsWithoutComments() async throws {
        issue()
        issue("I_2", author: "dana")
        try await poll(0)
        XCTAssertEqual([try item().lastWord?.waits, try item("I_2").lastWord?.waits], [true, false])
    }

    func testBotsNeverHaveTheLastWord() async throws {
        let bots = (0..<5).map { FakeDiscussions.Said(author: "helper", at: at(-Double($0)), bot: true) }
        issue(comments: [.init(author: "bob", at: at(-900))] + bots.dropLast())
        issue("I_2", comments: bots, older: 3)  // nobody knows who wrote before them
        issue("I_3", author: "helper", bot: true)
        try await poll(0)
        XCTAssertEqual(try item().lastWord?.login, "bob")
        XCTAssertEqual([try item("I_2").lastWord?.waits, try item("I_3").lastWord?.waits], [false, false])
        try await poll(180)
        XCTAssertEqual(asked().count, 1, "not asked again")
    }

    /// Count issues opened by bots: what was read before follows without another request, and an answer takes it off.
    func testIssuesOpenedByBotsWaitWithTheSetting() async throws {
        let bot = FakeDiscussions.Said(author: "helper", at: at(-50), bot: true)
        issue(author: "helper", bot: true, comments: [bot])
        issue("I_2", author: "helper", bot: true, comments: [bot], older: 3)
        issue("I_3", author: "helper", bot: true, comments: [.init(author: "dana", at: at(-60)), bot])
        try await poll(0)
        func waits() throws -> [Bool?] { try ["I_1", "I_2", "I_3"].map { try item($0).lastWord?.waits } }
        XCTAssertEqual(try waits(), [false, false, false])
        let on = try await poll(180, bots: true)
        XCTAssertTrue(on.events.isEmpty)
        XCTAssertEqual(try waits(), [true, false, false], "only the one nobody answered")
        XCTAssertEqual(try item().lastWord?.at, at(-9000), "since it was opened")
        store.countBotIssues(false)
        XCTAssertEqual(try waits(), [false, false, false])
        XCTAssertEqual(asked().count, 1, "not asked again")

        issue("I_4", author: "helper", bot: true, updated: at(200))
        try await poll(360, bots: true)
        XCTAssertEqual(try item("I_4").lastWord?.waits, true)
        issue(author: "helper", bot: true, updated: at(400), comments: [.init(author: "Dana", at: at(400))])
        try await poll(540, bots: true)
        XCTAssertEqual(try item().lastWord?.waits, false)
    }

    func testMutedClosedAndSomeoneElsesRepository() async throws {
        issue()
        issue("I_2", repo: "octo-org/widgets")
        issue("I_3", repo: "dana-org/app")
        try await poll(0)
        XCTAssertEqual(asked(), [["I_1"]])
        XCTAssertNil(try item("I_2").lastWord)
        XCTAssertNil(try item("I_3").lastWord)
        store.update { $0.prs["I_1"]?.muted = true }
        XCTAssertNil(Attention.needReason(try item()))
        store.update { $0.prs["I_1"]?.muted = false }
        XCTAssertEqual(Attention.needReason(try item()), .waitingReply)
        issue(updated: at(100), state: "CLOSED")
        try await poll(180)
        XCTAssertNil(Attention.needReason(try item()))
        XCTAssertEqual(asked().count, 1, "closed: not asked")
    }

    func testAtMostAHundredAPollAndAFailureIsTriedAgain() async throws {
        for i in 1...120 { issue("I_\(i)", updated: at(-Double(i))) }
        hub.override["LastWords"] = (500, [:], Data("oops".utf8))
        let failed = try await poll(0)
        XCTAssertEqual(failed.status, .ok)
        XCTAssertNil(try item().lastWord)
        hub.override = [:]
        try await poll(180)
        try await poll(360)
        try await poll(540)
        XCTAssertEqual(asked().map(\.count), [100, 100, 20])
        XCTAssertTrue(store.state.prs.values.allSatisfy { $0.lastWord?.waits == true })
    }

    func testDiscussions() async throws {
        hub.items["D_1"] = .init(comments: [.init(id: "C_1", author: "dana", at: at(-300), replies: [.init(id: "R_1", author: "bob", at: at(-100))]),
                                            .init(id: "C_2", author: "helper", at: at(-50), bot: true)])
        hub.items["D_2"] = .init(comments: [.init(id: "C_3", author: "bob", at: at(-300), replies: [.init(id: "R_2", author: "dana", at: at(-100))])])
        hub.items["D_3"] = .init(comments: [.init(id: "C_4", author: "helper", at: at(-300), bot: true, olderReplies: 2)])
        hub.items["D_4"] = .init()
        try await poll(0, discussions: true)
        XCTAssertEqual(try item("D_1").lastWord, LastWord(login: "bob", at: at(-100), waits: true, seen: t0))
        XCTAssertEqual(Attention.needReason(try item("D_1")), .waitingReply)
        XCTAssertEqual([try item("D_2").lastWord?.waits, try item("D_3").lastWord?.waits, try item("D_4").lastWord?.waits], [false, false, true])
        XCTAssertTrue(asked().isEmpty, "read with the discussion")
        hub.items["D_1"]!.closedAt = at(100)
        try await poll(180, discussions: true)
        XCTAssertNil(try item("D_1").lastWord)
    }

    func testDiscussionInSomeoneElsesRepository() {
        var s = PRSnapshot(id: "D_1")
        (s.isDiscussion, s.repo, s.authorLogin) = (true, "octo-org/widgets", "alice")
        XCTAssertNil(LastWord.of(s, logins: ["dana"]))
        XCTAssertEqual(LastWord.of(s, logins: ["octo-org"])?.waits, true)
    }
}
