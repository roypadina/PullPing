import XCTest
@testable import PullPingCore

/// Renewing an expired sign-in outside the poller, with a made-up GitHub and keychain (the poller's own: `PollerTests`).
final class GitHubAccessTests: XCTestCase {
    /// GitHub and the keychain in one: a refresh token works once, and a renewal ends the access token before it.
    final class World: @unchecked Sendable {
        private let lock = NSLock()
        private var pair = OAuthTokens(access: "ghu_0", refresh: "ghr_0")
        private var valid = OAuthTokens(access: "expired", refresh: "ghr_0")
        private var count = 0
        /// In place of the renewal's answer.
        var renewal: (() throws -> FakeTransport.Reply)?
        var reads: [String: String] { lock.withLock { ["access": pair.access, "refresh": pair.refresh] } }
        var isSignedIn: Bool { lock.withLock { pair == valid } }

        func access() -> String { lock.withLock { pair.access } }
        func refresh() -> String { lock.withLock { pair.refresh } }
        func save(_ tokens: OAuthTokens) -> Bool { lock.withLock { pair = tokens }; return true }

        func reply(_ request: URLRequest) throws -> FakeTransport.Reply {
            if request.url?.host == "github.com" {
                if let renewal { return try renewal() }
                let form = String(decoding: request.httpBody ?? Data(), as: UTF8.self)
                return lock.withLock {
                    guard form.hasSuffix("refresh_token=\(valid.refresh)") else { return (200, [:], Data(#"{"error":"bad_refresh_token"}"#.utf8)) }
                    count += 1
                    valid = OAuthTokens(access: "ghu_\(count)", refresh: "ghr_\(count)")
                    return (200, [:], Data(#"{"access_token":"\#(valid.access)","refresh_token":"\#(valid.refresh)","expires_in":28800}"#.utf8))
                }
            }
            guard request.value(forHTTPHeaderField: "Authorization") == "bearer \(lock.withLock { valid.access })" else { return (401, [:], Data("{}".utf8)) }
            return (200, [:], Data(#"{"data":{"viewer":{"login":"dana"},"node":{"headRefOid":"abc","state":"OPEN"}}}"#.utf8))
        }
    }

    let world = World()
    let account = Account(login: "dana", authKind: .oauth, clientID: GitHubOAuth.readOnlyClientID)
    let locks = FileManager.default.temporaryDirectory.appendingPathComponent("pullping-locks-\(UUID().uuidString)")
    lazy var fake = FakeTransport(delay: 20_000_000) { [world] in try world.reply($0) }
    var renewals: Int { fake.requests.filter { $0.url?.host == "github.com" }.count }

    override func tearDown() { try? FileManager.default.removeItem(at: locks) }

    func github() -> GitHubAccess {
        GitHubAccess(transport: fake, access: { [world] _ in world.access() }, refresh: { [world] _ in world.refresh() }, save: { [world] in world.save($1) }, locks: locks)
    }

    func status(_ connection: AccountTransport) async -> AccountStatus {
        do { return try await GitHubClient(transport: connection, token: connection.token).me().status } catch { return error as? AccountStatus ?? .failed("\(error)") }
    }

    func testAnExpiredTokenIsRenewedOnceForAllRequests() async throws {
        let connection = github().connect(account)
        for _ in 0..<3 { let status = await status(connection); XCTAssertEqual(status, .ok) }
        XCTAssertEqual(renewals, 1)
        XCTAssertEqual(fake.requests.count, 5, "rejected, renewed, sent again, two more")
        XCTAssertEqual(connection.token, "ghu_1")
        XCTAssertTrue(world.isSignedIn)
        let form = String(decoding: try XCTUnwrap(fake.requests[1].httpBody), as: UTF8.self)
        XCTAssertTrue(form.contains("client_id=\(GitHubOAuth.readOnlyClientID)&"))
    }

    /// The poller, background runs and the `pullping` command, each with its own access, all find the token expired at the same time.
    func testRenewalsAtTheSameTimeKeepTheSignIn() async {
        let connections = (0..<6).map { _ in github().connect(account) }
        let results = await withTaskGroup(of: AccountStatus.self) { group in
            for connection in connections { group.addTask { await self.status(connection) } }
            return await group.reduce(into: []) { $0.append($1) }
        }
        XCTAssertEqual(results, Array(repeating: .ok, count: 6))
        XCTAssertEqual(renewals, 1)
        XCTAssertTrue(world.isSignedIn)
    }

    /// Another process holds the lock (`flock` belongs to the open file, so a second `open` stands for it) and renews meanwhile.
    func testWaitsForAnotherProcessAndTakesItsToken() async throws {
        try FileManager.default.createDirectory(at: locks, withIntermediateDirectories: true)
        let fd = open(locks.appendingPathComponent("renew-\(account.id.uuidString).lock").path, O_RDWR | O_CREAT, 0o600)
        XCTAssertEqual(flock(fd, LOCK_EX | LOCK_NB), 0)
        let connection = github().connect(account)
        async let result = status(connection)
        try await Task.sleep(for: .milliseconds(300))
        XCTAssertEqual(renewals, 0, "waits")
        let tokens = try await DeviceFlow.refresh("ghr_0", clientID: "other-process", transport: FakeTransport { [world] in try world.reply($0) })
        XCTAssertTrue(world.save(tokens))
        close(fd)
        let status = await result
        XCTAssertEqual(status, .ok)
        XCTAssertEqual(renewals, 0)
        XCTAssertTrue(world.isSignedIn)
    }

    func testARefusedRenewalIsTokenRejectedAndNotAskedAgain() async {
        world.renewal = { (200, [:], Data(#"{"error":"bad_refresh_token"}"#.utf8)) }
        for _ in 0..<2 { let status = await status(github().connect(account)); XCTAssertEqual(status, .badToken) }
        XCTAssertEqual(renewals, 1)
        XCTAssertEqual(world.reads, ["access": "ghu_0", "refresh": ""])
    }

    /// GitHub answered, but not about the token.
    func testAGatewayErrorIsNoRefusal() async {
        for reply in [(502, "<html>Bad gateway</html>"), (429, #"{"message":"Too many requests"}"#)] {
            world.renewal = { (reply.0, [:], Data(reply.1.utf8)) }
            let status = await status(github().connect(account))
            XCTAssertEqual(status, .failed("GitHub could not renew the sign-in right now."))
            XCTAssertEqual(world.refresh(), "ghr_0")
        }
    }

    func testOfflineThenOnline() async {
        let connection = github().connect(account)
        world.renewal = { throw URLError(.notConnectedToInternet) }
        let offline = await status(connection)
        XCTAssertEqual(offline, .offline)
        XCTAssertEqual(world.reads, ["access": "ghu_0", "refresh": "ghr_0"])
        world.renewal = nil
        let online = await status(connection)
        XCTAssertEqual(online, .ok)
        XCTAssertTrue(world.isSignedIn)
    }

    /// A window that closes cancels its request, not the renewal: the old refresh token is used up by then.
    func testACancelledCallerDoesNotLoseTheNewPair() async throws {
        let connection = github().connect(account)
        let caller = Task { await status(connection) }
        while renewals == 0 { try await Task.sleep(for: .milliseconds(1)) }
        caller.cancel()
        _ = await caller.value
        XCTAssertEqual(world.access(), "ghu_1")
        XCTAssertTrue(world.isSignedIn)
    }

    /// Classic and fine-grained tokens and a sign-in that never expires have no refresh token.
    func testOtherAccountsAreSentAsTheyAre() async {
        let direct = FakeTransport { ($0.value(forHTTPHeaderField: "Authorization") == "bearer good" ? 200 : 401, [:], Data(#"{"data":{"viewer":{"login":"dana"}}}"#.utf8)) }
        for (kind, client) in [(AuthKind.pat, nil), (.oauth, nil), (.oauth, GitHubOAuth.clientID)] as [(AuthKind, String?)] {
            for (token, expected) in [("good", AccountStatus.ok), ("bad", .badToken)] {
                let before = direct.requests.count
                let access = GitHubAccess(transport: direct, access: { _ in token }, refresh: { _ in "" }, save: { _, _ in XCTFail("saved"); return true }, locks: locks)
                let status = await status(access.connect(Account(login: "dana", authKind: kind, clientID: client)))
                XCTAssertEqual(status, expected)
                XCTAssertEqual(direct.requests.count, before + 1)
            }
        }
        XCTAssertFalse(FileManager.default.fileExists(atPath: locks.path), "no lock taken")
    }

    /// A post that GitHub rejected with 401 did nothing, so it goes out again, once.
    func testAPostIsSentAgainOnceAfterTheRenewal() async {
        let connection = github().connect(account)
        _ = try? await GitHubClient(transport: connection, token: connection.token).postReview(prID: "PR_1", commitOID: "abc", event: .comment, body: "Hi")
        let posts = fake.requests.filter { $0.url?.host == "api.github.com" }
        XCTAssertEqual(posts.map { $0.value(forHTTPHeaderField: "Authorization") }, ["bearer ghu_0", "bearer ghu_1"])
        XCTAssertEqual(posts.first?.httpBody, posts.last?.httpBody)
        XCTAssertEqual(renewals, 1)
    }

    /// `pullping session prune` and the app's daily cleanup.
    func testSessionCleanupRenews() async {
        let readers = SessionCleanup.readers([account], state: TrackedState(), github: github())
        let link = SessionLink(pr: PRRef(repo: "octo-org/widgets", number: 1), agent: .claude, sessionID: "s", cwd: "/tmp", setAt: t0, source: "cli", by: "")
        _ = await SessionCleanup.resolve([link], known: [:], readers: readers, transport: FakeTransport { _ in XCTFail("not as the account"); return (500, [:], Data()) })
        XCTAssertEqual(fake.requests.last?.value(forHTTPHeaderField: "Authorization"), "bearer ghu_1")
        XCTAssertTrue(world.isSignedIn)
    }
}
