import Foundation

extension GraphQL {
    /// The newest comments of issues in my own repositories, asked only for the ones that changed (`GitHubClient.readLastWords`).
    static let lastWords = """
    query LastWords($ids: [ID!]!) {
      nodes(ids: $ids) { ... on Issue { id createdAt author { __typename login } comments(last: 5) { totalCount nodes { createdAt author { __typename login } } } } }
      rateLimit { cost remaining resetAt }
    }
    """
}

/// An issue's opening and newest comments, for `LastWord` only.
struct RawLastWords: Decodable {
    struct Said: Decodable { var createdAt: Date; var author: Login? }
    struct Comments: Decodable { var totalCount: Int; var nodes: [Said?]? }
    var id: String
    var createdAt: Date
    var author: Login?
    var comments: Comments
}

extension LastWord {
    /// Someone wrote something: the opening, a comment or a reply.
    typealias Said = (login: String, at: Date, bot: Bool)

    /// `logins`: mine, lowercased.
    static func owns(_ repo: String, _ logins: Set<String>) -> Bool {
        logins.contains(repo.prefix { $0 != "/" }.lowercased())
    }

    /// The newest comment by a person, else the opening. `older`: there are comments that were not read, so when all the read
    /// ones are a bot's nobody knows who spoke last: it waits for nobody (an empty login keeps it from being read again).
    /// `countBots`: an opening by a bot that no person answered waits for me too.
    static func of(opening: Said, comments: [Said], older: Bool, logins: Set<String>, seen: Date, countBots: Bool = false) -> LastWord {
        let person = comments.filter { !$0.bot }.max { $0.at < $1.at } ?? (older || opening.bot ? nil : opening)
        let botOnly = person == nil && !older
        return LastWord(login: person?.login ?? "", at: person?.at ?? (botOnly ? opening.at : seen),
                        waits: person.map { !logins.contains($0.login.lowercased()) } ?? (botOnly && countBots), seen: seen, botOnly: botOnly)
    }

    /// A refreshed discussion's; nil when it is closed or not in a repository of mine.
    static func of(_ s: PRSnapshot, logins: Set<String>) -> LastWord? {
        guard s.state == .open, owns(s.repo, logins) else { return nil }
        let comments = s.timeline.filter { $0.type == "IssueComment" }.map { (login: $0.actor, at: $0.at, bot: $0.actorIsBot) }
        return of(opening: (login: s.authorLogin, at: s.createdAt ?? s.updatedAt, bot: s.authorIsBot), comments: comments, older: s.hasOlderComments,
                  logins: logins, seen: s.updatedAt)
    }
}

extension StateStore {
    /// Issues a bot opened and nobody answered wait for me, or not (`AppSettings.countBotIssues`): what was read before follows.
    public func countBotIssues(_ on: Bool) {
        func differs(_ pr: TrackedPR) -> Bool { pr.isIssue && pr.lastWord.map { $0.botOnly && $0.waits != on } ?? false }
        guard state.prs.values.contains(where: differs) else { return }
        update { state in for (id, pr) in state.prs where differs(pr) { state.prs[id]?.lastWord?.waits = on } }
    }
}

extension GitHubClient {
    static let maxLastWords = 100

    /// Reads who spoke last on this account's open issues in my own repositories that changed since it was last read: one
    /// request, none when nothing changed, the most recently updated 100 first. Never an event. Returns how many it read.
    func readLastWords(_ account: UUID, logins: Set<String>, countBots: Bool, store: StateStore) async throws -> Int {
        store.countBotIssues(countBots)
        let due = store.state.prs.values.filter {
            $0.isIssue && $0.state == .open && $0.accountID == account && LastWord.owns($0.repo, logins) && $0.lastWord?.seen != $0.updatedAt
        }.sorted { ($0.updatedAt, $0.id) > ($1.updatedAt, $1.id) }.prefix(Self.maxLastWords)
        guard !due.isEmpty else { return 0 }
        let data: NodesData<RawLastWords> = try await run(GraphQL.lastWords, ["ids": due.map(\.id)])
        let seen = Dictionary(due.map { ($0.id, $0.updatedAt) }, uniquingKeysWith: { a, _ in a })
        func said(_ raw: RawLastWords.Said) -> LastWord.Said { (login: raw.author?.login ?? "ghost", at: raw.createdAt, bot: raw.author?.isBot ?? false) }
        let read = data.nodes.compactMap { $0 }
        store.update { state in
            for raw in read {
                guard let at = seen[raw.id] else { continue }
                let comments = (raw.comments.nodes ?? []).compactMap { $0 }
                state.prs[raw.id]?.lastWord = .of(opening: said(.init(createdAt: raw.createdAt, author: raw.author)), comments: comments.map(said),
                                                  older: raw.comments.totalCount > comments.count, logins: logins, seen: at, countBots: countBots)
            }
        }
        return read.count
    }
}
