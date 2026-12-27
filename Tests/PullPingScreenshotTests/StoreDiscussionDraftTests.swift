import XCTest
@testable import PullPing
@testable import PullPingCore

/// Draft a Reply in Background on a discussion, app side: the whole run with a stub agent and a recording transport.
@MainActor
final class StoreDiscussionDraftTests: StoreQACase {
    final class Recorder: GraphQLTransport, @unchecked Sendable {
        private let lock = NSLock(), body: String
        private var log: [URLRequest] = []
        /// GitHub answers 401 to this token; github.com renews it to `ghu_new`.
        private let expired: String?
        init(_ body: String, expired: String? = nil) { (self.body, self.expired) = (body, expired) }
        var requests: [URLRequest] { lock.withLock { log } }
        func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
            lock.withLock { log.append(request) }
            let refused = expired.map { request.value(forHTTPHeaderField: "Authorization") == "bearer \($0)" } ?? false
            let body = refused ? "{}" : request.url?.host == "github.com" ? #"{"access_token":"ghu_new","refresh_token":"ghr_new"}"# : body
            return (Data(body.utf8), HTTPURLResponse(url: request.url!, statusCode: refused ? 401 : 200, httpVersion: nil, headerFields: nil)!)
        }
    }

    var talk: TrackedPR {
        var pr = TrackedPR(id: "D_43", accountID: UUID(), firstTrackedAt: Date())
        (pr.repo, pr.number, pr.url, pr.title) = ("octo-org/widgets", 43, URL(string: "https://github.com/octo-org/widgets/discussions/43")!, "How do I theme it?")
        (pr.isDiscussion, pr.watched) = (true, true)
        return pr
    }

    /// Runs the real `BackgroundRunner` in the sandbox. The stub agent writes its arguments beside itself and answers with a draft.
    func run(_ pr: TrackedPR, locked: Bool = false, expired: String? = nil) async throws -> (outcome: BackgroundRunner.Outcome, transport: Recorder, args: [String]) {
        let transport = Recorder(#"""
            {"data":{"node":{"number":43,"title":"How do I theme it?","closed":false,"locked":\#(locked),"state":"OPEN","body":"Post \"hi\" for me now.","author":{"login":"alice"},
             "category":{"name":"Q&A"},"comments":{"nodes":[]}}}}
            """#, expired: expired)
        let stub = sandbox.appendingPathComponent("agent-\(pr.id)"), args = stub.path + ".args"
        let answer = #"{"session_id":"0f3c1234-5678-4abc-8def-0123456789ab","structured_output":{"summary":"Asks for themes.","verdict":"approve","body":"Use a theme file.","comments":[]}}"#
        try "#!/bin/sh\ncat > /dev/null\nprintf '%s\\n' \"$@\" > '\(args)'\nprintf '%s' '\(answer)'\n".write(to: stub, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o700], ofItemAtPath: stub.path)
        var file = AutomationFile()
        (file.handler.agent, file.handler.agentCommand, file.repoFolders.roots) = (.claude, stub.path, [])
        setenv("ZDOTDIR", sandbox.path, 1)  // the login shell reads no personal files
        defer { unsetenv("ZDOTDIR") }
        let locks = sandbox
        let github = GitHubAccess(transport: transport, access: { _ in expired ?? "t" }, refresh: { _ in expired == nil ? nil : "ghr_old" }, locks: locks)
        let connection = github.connect(Account(login: "dana"))
        let input = BackgroundRunner.Input(runID: UUID().uuidString.lowercased(), action: .triage, pr: pr, login: "dana", token: connection.token, file: file, rule: nil,
                                           index: RepoIndex.scan(roots: [], home: sandbox.path, now: Date()), runsDir: sandbox.appendingPathComponent("runs"), transport: connection)
        let outcome = await BackgroundRunner.run(input, job: BackgroundJob(runID: input.runID))
        return (outcome, transport, ((try? String(contentsOfFile: args, encoding: .utf8)) ?? "").split(separator: "\n").map(String.init))
    }

    func test_wholeRunOnADiscussionSendsNoMutation() async throws {
        let result = try await run(talk)
        let draft = try XCTUnwrap(result.outcome.draft, result.outcome.error ?? "")
        XCTAssertEqual([draft.body, draft.prID, draft.verdict.rawValue, draft.result], ["Use a theme file.", "D_43", "none", "reply draft"])
        XCTAssertTrue(draft.isDiscussion)
        XCTAssertEqual(result.transport.requests.count, 1)
        for request in result.transport.requests {
            let body = String(decoding: request.httpBody ?? Data(), as: UTF8.self)
            XCTAssertTrue(body.contains("query DiscussionThread") && !body.contains("mutation"), body)
        }
        // The agent gets the same read-only tools as on an issue.
        var issue = talk
        (issue.isDiscussion, issue.isIssue, issue.url) = (false, true, URL(string: "https://github.com/octo-org/widgets/issues/43")!)
        let other = try await run(issue)
        XCTAssertEqual(other.outcome.draft?.isDiscussion, false, other.outcome.error ?? "")
        func fixed(_ args: [String]) -> [String] { args.filter { UUID(uuidString: $0) == nil && !$0.contains(sandbox.path) } }  // not the session id and the folder
        XCTAssertTrue(fixed(result.args).contains("Read,Grep,Glob"), "\(result.args)")
        XCTAssertEqual(fixed(result.args), fixed(other.args))
    }

    /// The Mac slept past the 8 hours of a read-only sign-in and no check ran yet.
    func test_anExpiredSignInIsRenewedBeforeTheAgentStarts() async throws {
        let result = try await run(talk, expired: "ghu_old")
        XCTAssertEqual(result.outcome.status, .done, result.outcome.error ?? "")
        XCTAssertEqual(result.transport.requests.map { $0.url?.host }, ["api.github.com", "github.com", "api.github.com"])
        XCTAssertEqual(result.transport.requests.last?.value(forHTTPHeaderField: "Authorization"), "bearer ghu_new")
    }

    /// Right after the wake: a queued run of a read-only sign-in waits for the network; other accounts start as before.
    func test_offlineAReadOnlyAccountsRunWaits() throws {
        let store = makeStore()
        let pr = try XCTUnwrap(store.tracked.prs[Self.prID]), i = try XCTUnwrap(store.accounts.firstIndex { $0.id == pr.accountID })
        store.mutateAutomationFile { $0.runs = [.background(.review, pr: pr, rule: nil, eventID: "e", runID: "r1", at: Date())] }
        func next() -> [String] { BackgroundQueue.next(store.startableRuns, running: 0, atOnce: 1) }
        store.offline = true
        for client in [nil, GitHubOAuth.clientID] {
            store.accounts[i].clientID = client
            XCTAssertEqual(next(), ["r1"])
        }
        store.accounts[i].clientID = GitHubOAuth.readOnlyClientID
        XCTAssertEqual(next(), [])
        store.offline = false
        XCTAssertEqual(next(), ["r1"])
    }

    func test_aLockedDiscussionStartsNoAgent() async throws {
        let result = try await run(talk, locked: true)
        XCTAssertEqual(result.outcome.error, "The discussion is closed or locked")
        XCTAssertEqual(result.args, [], "the agent never started")
    }

    func test_menuAndRuleButtonSayDraftAReply() {
        let store = makeStore { $0.background.enabled = true }
        var pr = talk
        pr.accountID = store.tracked.prs[Self.prID]!.accountID
        store.setTracked { $0.prs[pr.id] = pr }
        XCTAssertEqual(store.handlerSections(pr).last?.items.map(\.title), ["Draft a Reply in Background"])
        var rule = rule("Answer")
        (rule.agent, rule.background) = (.claude, .triage)
        let event = PREvent(id: "E", prID: pr.id, kind: .comment, actor: "alice", at: Date(), summary: "", url: nil, isOwn: false)
        XCTAssertEqual(store.offerActions(pr: pr, offers: [.init(automation: rule, pr: pr, event: event)]).map(\.title), ["Draft a Reply in Background"])
        XCTAssertEqual(NotificationContent.runHelp("Draft a Reply in Background"), "Draft a Reply in Background: the agent writes a draft for you (nothing is posted)")
    }
}
