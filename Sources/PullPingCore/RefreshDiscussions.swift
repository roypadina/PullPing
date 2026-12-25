import Foundation

extension GraphQL {
    /// First page and the following ones (`after`). GitHub searches discussions only as a type of their own.
    static let discoverDiscussions = """
    query DiscoverDiscussions($q: String!, $after: String) {
      search(query: $q, type: DISCUSSION, first: 100, after: $after) { discussionCount pageInfo { hasNextPage endCursor } nodes { ... on Discussion { id updatedAt closed isAnswered } } }
      rateLimit { cost remaining resetAt }
    }
    """

    static let discussionStamps = "query DiscussionStamps($ids: [ID!]!) { nodes(ids: $ids) { ... on Discussion { id updatedAt closed isAnswered } } rateLimit { cost remaining resetAt } }"

    /// Discussions have no timeline and no `since`: the newest comments and replies, compared with the last poll.
    static let refreshDiscussions = """
    query RefreshDiscussions($ids: [ID!]!) {
      nodes(ids: $ids) {
        ... on Discussion {
          id number title body createdAt updatedAt closed closedAt stateReason viewerCanClose viewerCanReopen
          author { __typename login }
          category { name isAnswerable }
          repository { nameWithOwner }
          isAnswered answerChosenAt answerChosenBy { __typename login } answer { id url }
          comments(last: 20) { totalCount nodes { id url createdAt body author { __typename login }
            replies(last: 10) { totalCount nodes { id url createdAt body author { __typename login } } } } }
        }
      }
      rateLimit { cost remaining resetAt }
    }
    """
}

struct DiscussionStamp: Decodable, Equatable {
    var id: String
    var updatedAt: Date
    var closed: Bool
    var isAnswered: Bool?

    /// The answer and the state are compared too: GitHub only promises a new date for what is written.
    func differs(from pr: TrackedPR) -> Bool {
        pr.updatedAt != updatedAt || (pr.state != .open) != closed || (pr.answered != nil && pr.answered != (isAnswered ?? false))
    }
}

struct DiscoverDiscussionsData: Decodable {
    struct Search: Decodable {
        var discussionCount: Int
        var pageInfo: PageInfo
        var nodes: [DiscussionStamp?]?
    }
    var search: Search
}

struct RawDiscussion: Decodable {
    struct Category: Decodable { var name: String; var isAnswerable: Bool }
    struct Repo: Decodable { var nameWithOwner: String }
    struct Answer: Decodable { var id: String; var url: String }
    struct Comments: Decodable {
        var totalCount: Int
        var nodes: [Comment?]?
        var items: [Comment] { nodes?.compactMap { $0 } ?? [] }
        var hasOlder: Bool { totalCount > items.count }
    }
    /// A comment, or a reply to one (no `replies`).
    struct Comment: Decodable {
        var id: String
        var url: String
        var createdAt: Date
        var body: String
        var author: Login?
        var replies: Comments?
    }

    var id: String
    var number: Int
    var title: String
    var body: String
    var createdAt: Date
    var updatedAt: Date
    var closed: Bool
    var closedAt: Date?
    var stateReason: String?
    var viewerCanClose: Bool
    var viewerCanReopen: Bool
    var author: Login?
    var category: Category
    var repository: Repo
    var isAnswered: Bool?
    var answerChosenAt: Date?
    var answerChosenBy: Login?
    var answer: Answer?
    var comments: Comments
}

extension GitHubClient {
    /// Open discussions in the search's order, at most 5 pages of 100, and how many it matches.
    func discoverDiscussions(_ query: String) async throws -> (stamps: [DiscussionStamp], count: Int) {
        var stamps: [DiscussionStamp] = [], count = 0, after: String?
        for _ in 0..<Self.maxPages {
            let data: DiscoverDiscussionsData = try await run(GraphQL.discoverDiscussions, ["q": query, "after": after ?? NSNull()])
            count = data.search.discussionCount
            // One that moved while paging comes twice.
            stamps += (data.search.nodes ?? []).compactMap { $0 }.filter { new in !stamps.contains { $0.id == new.id } }
            guard data.search.pageInfo.hasNextPage, let cursor = data.search.pageInfo.endCursor else { break }
            after = cursor
        }
        return (stamps, count)
    }

    /// Stamps for tracked discussions the search did not return, ≤ 100 ids per call; `missing` = null nodes.
    func discussionStamps(_ ids: [String]) async throws -> (stamps: [DiscussionStamp], missing: [String]) {
        var stamps: [DiscussionStamp] = [], missing: [String] = []
        for batch in ids.chunked(100) {
            let data: NodesData<DiscussionStamp> = try await run(GraphQL.discussionStamps, ["ids": batch])
            for (id, node) in zip(batch, data.nodes) {
                if let node { stamps.append(node) } else { missing.append(id) }
            }
        }
        return (stamps, missing)
    }

    /// Full refresh of ≤ 20 discussions (the caller batches); null nodes are skipped.
    func refreshDiscussions(_ ids: [String]) async throws -> [PRSnapshot] {
        let data: NodesData<RawDiscussion> = try await run(GraphQL.refreshDiscussions, ["ids": ids])
        return data.nodes.compactMap { $0.map(Self.snapshot) }
    }

    static func snapshot(_ raw: RawDiscussion) -> PRSnapshot {
        var s = PRSnapshot(id: raw.id)
        s.isDiscussion = true
        s.repo = raw.repository.nameWithOwner
        s.number = raw.number
        s.title = raw.title
        // Not GitHub's own address: an organization's discussions say orgs/<owner>/discussions/<n>, without the repository that
        // links and commands need. GitHub redirects this one there.
        s.url = URL(string: "https://github.com/\(s.repo)/discussions/\(raw.number)") ?? s.url
        s.authorLogin = raw.author?.login ?? "ghost"
        s.authorIsBot = raw.author?.isBot ?? false
        s.body = raw.body
        s.category = raw.category.name
        s.answered = raw.category.isAnswerable ? raw.isAnswered ?? false : nil
        s.state = raw.closed ? .closed : .open
        s.stateReason = raw.stateReason
        s.createdAt = raw.createdAt
        s.updatedAt = raw.updatedAt
        s.closedAt = raw.closedAt
        s.viewerMayClose = raw.viewerCanClose || raw.viewerCanReopen
        s.hasOlderComments = raw.comments.hasOlder || raw.comments.items.contains { $0.replies?.hasOlder == true }
        // shortcut: a reply under a comment older than the last 20, or before the last 10 replies of one comment, is missed (the
        // discussion still shows as updated); page the comments if busy discussions need it.
        for comment in raw.comments.items {
            s.timeline.append(node(comment, id: comment.id))
            s.timeline += (comment.replies?.items ?? []).map { node($0, id: "reply:" + $0.id) }
        }
        if let answer = raw.answer, let at = raw.answerChosenAt {
            s.timeline.append(TimelineNode(id: "answered:" + answer.id, type: "Answered", at: at, actor: raw.answerChosenBy?.login ?? "ghost",
                                           url: URL(string: answer.url), actorIsBot: raw.answerChosenBy?.isBot ?? false))
        }
        return s
    }

    /// Comments and replies are to the engine what an issue's comments are.
    private static func node(_ comment: RawDiscussion.Comment, id: String) -> TimelineNode {
        TimelineNode(id: id, type: "IssueComment", at: comment.createdAt, actor: comment.author?.login ?? "ghost", body: comment.body,
                     url: URL(string: comment.url), actorIsBot: comment.author?.isBot ?? false)
    }
}
