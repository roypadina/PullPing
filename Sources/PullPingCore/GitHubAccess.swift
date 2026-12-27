import Foundation

/// The only way to talk to GitHub as an account: `connect` sends with its token and renews an expired Sign in with GitHub first (read-only
/// sign-ins last 8 hours). The app and the `pullping` command share the tokens (the keychain) and the lock.
public struct GitHubAccess: Sendable {
    let transport: GraphQLTransport
    let access: @Sendable (Account) -> String?
    let refresh: @Sendable (Account) -> String?
    let save: @Sendable (Account, OAuthTokens) async -> Bool
    let locks: URL

    /// How long to wait for another renewal of the same account: longer than its request can take (URLSession gives up after 60 s).
    static let lockWait: TimeInterval = 90

    /// `refresh`: the refresh token, nil or empty for a token that can't be renewed. `save` returns false when the pair was not saved (keychain
    /// write failed, account removed meanwhile). `locks`: the folder of the lock files.
    public init(transport: GraphQLTransport, access: @escaping @Sendable (Account) -> String?, refresh: @escaping @Sendable (Account) -> String? = { _ in nil },
                save: @escaping @Sendable (Account, OAuthTokens) async -> Bool = { _, _ in true }, locks: URL = StateStore.defaultURL.deletingLastPathComponent()) {
        (self.transport, self.access, self.refresh, self.save, self.locks) = (transport, access, refresh, save, locks)
    }

    /// The tokens in the keychain.
    public static func keychain(save: @escaping @Sendable (Account, OAuthTokens) async -> Bool) -> GitHubAccess {
        GitHubAccess(transport: URLSessionTransport(), access: { Keychain.get($0.tokenService) }, refresh: { Keychain.get($0.refreshService) }, save: save)
    }

    /// Reads the account's token now. For one poll or one run, not to keep.
    public func connect(_ account: Account) -> AccountTransport { AccountTransport(account: account, github: self, token: access(account) ?? "") }

    /// A working token in place of `rejected`; nil when there is none to get (not renewable, or GitHub refused). Throws when GitHub could not be
    /// asked or the new pair was not saved.
    func renew(_ account: Account, rejected: String) async throws -> String? {
        guard refresh(account)?.isEmpty == false else { return nil }
        // Not part of the caller's task: a window that closes must not cancel this between GitHub's answer and the save.
        return try await Task.detached { try await locked(account) { try await renewed(account, rejected: rejected) } }.value
    }

    /// Runs under the lock: a refresh token works once, so a second renewal at the same time would lose the sign-in.
    private func renewed(_ account: Account, rejected: String) async throws -> String? {
        if let token = access(account), !token.isEmpty, token != rejected { return token }  // renewed while waiting for the lock
        guard let old = refresh(account), !old.isEmpty else { return nil }
        let tokens: OAuthTokens
        do {
            tokens = try await DeviceFlow.refresh(old, clientID: account.clientID ?? GitHubOAuth.clientID, transport: transport)
        } catch DeviceFlowError.badRefreshToken {
            // GitHub rejected it for good: forget it so it is not re-sent every poll. The account stays "Token rejected".
            _ = await save(account, OAuthTokens(access: rejected, refresh: ""))
            return nil
        } catch is DeviceFlowError {
            return nil
        }
        guard await save(account, tokens) else { throw AccountStatus.failed("Could not save the renewed GitHub sign-in to the keychain.") }
        return tokens.access
    }

    /// `flock` on the account's lock file. Never goes on without the lock: failing now is harmless, the next check tries again.
    private func locked<R>(_ account: Account, _ body: () async throws -> R) async throws -> R {
        try? FileManager.default.createDirectory(at: locks, withIntermediateDirectories: true)
        let fd = open(locks.appendingPathComponent("renew-\(account.id.uuidString).lock").path, O_RDWR | O_CREAT | O_CLOEXEC, 0o600)
        guard fd >= 0 else { throw AccountStatus.failed("Could not lock the GitHub sign-in to renew it.") }
        defer { close(fd) }  // unlocks too
        let giveUp = Date().addingTimeInterval(Self.lockWait)
        while flock(fd, LOCK_EX | LOCK_NB) != 0 {
            guard [EWOULDBLOCK, EINTR].contains(errno), Date() < giveUp else { throw AccountStatus.failed("Could not lock the GitHub sign-in to renew it.") }
            try? await Task.sleep(for: .milliseconds(50))
        }
        return try await body()
    }
}

/// Sends an account's requests. When GitHub rejects the token (401: the request had no effect), renews it and sends the request once more.
public final class AccountTransport: GraphQLTransport, @unchecked Sendable {
    private let account: Account, github: GitHubAccess, first: String
    private let lock = NSLock()
    private var current: String

    init(account: Account, github: GitHubAccess, token: String) {
        (self.account, self.github, first, current) = (account, github, token, token)
    }

    /// Empty: the account has none.
    public var token: String { lock.withLock { current } }

    public func send(_ request: URLRequest) async throws -> (Data, HTTPURLResponse) {
        let used = token
        let answer = try await github.transport.send(signed(request, used))
        // Renewed once: a new token that is rejected too stays rejected.
        guard answer.1.statusCode == 401, used == first, let new = try await github.renew(account, rejected: used) else { return answer }
        lock.withLock { current = new }
        return try await github.transport.send(signed(request, new))
    }

    private func signed(_ request: URLRequest, _ token: String) -> URLRequest {
        var request = request
        request.setValue("bearer \(token)", forHTTPHeaderField: "Authorization")
        return request
    }
}
