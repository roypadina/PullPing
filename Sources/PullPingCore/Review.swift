import Foundation

/// A background run's input, fetched by PullPing with the account's token before the agent starts (it has no network).
public struct BackgroundContext: Sendable, Equatable {
    /// The head commit when the discussion was fetched: the draft is pinned to it. "" for an issue or a discussion.
    public var head: String
    public var open: Bool
    public var isDraft: Bool
    /// `discussion.md`: description, reviews with their line comments, comments; capped (`BackgroundPlanner.discussionCap`).
    public var discussion: String
    public var discussionCut: BackgroundDraft.Cut?
}

extension GitHubClient {
    static let discussionQuery = """
    query Discussion($id: ID!) {
      node(id: $id) {
        ... on PullRequest {
          number title url state isDraft headRefOid headRefName baseRefName body createdAt
          author { login }
          reviews(last: 50) { nodes { author { login } state submittedAt body comments(first: 50) { nodes { path line body author { login } } } } }
          comments(last: 100) { nodes { author { login } createdAt body } }
        }
      }
      rateLimit { cost remaining resetAt }
    }
    """

    static let issueDiscussionQuery = """
    query IssueDiscussion($id: ID!) {
      node(id: $id) {
        ... on Issue {
          number title url state body createdAt
          author { login }
          labels(first: 20) { nodes { name } }
          repository { labels(first: 50) { nodes { name } } }
          comments(last: 100) { nodes { author { login } createdAt body } }
        }
      }
      rateLimit { cost remaining resetAt }
    }
    """

    /// shortcut: the newest 100 comments with their newest 50 replies, page when someone answers in longer discussions. `answer`:
    /// the marked answer, also when it is not among them.
    static let discussionThreadQuery = """
    query DiscussionThread($id: ID!) {
      node(id: $id) {
        ... on Discussion {
          number title url closed locked body createdAt
          author { login }
          category { name }
          answer { author { login } createdAt body }
          comments(last: 100) { nodes { author { login } createdAt isAnswer body replies(last: 50) { nodes { author { login } createdAt isAnswer body } } } }
        }
      }
      rateLimit { cost remaining resetAt }
    }
    """

    static let headQuery = "query Head($id: ID!) { node(id: $id) { ... on PullRequest { headRefOid state } } rateLimit { cost remaining resetAt } }"

    /// One of the three writes PullPing makes to GitHub, all on a click in the draft window: one review (`postReview`), or one
    /// comment on an issue (`postIssueComment`) or in a discussion (`postDiscussionComment`).
    static let addReviewMutation = """
    mutation AddReview($input: AddPullRequestReviewInput!) {
      addPullRequestReview(input: $input) { pullRequestReview { url state } }
    }
    """

    /// A triage draft's reply (`postIssueComment`).
    static let addCommentMutation = """
    mutation AddComment($input: AddCommentInput!) {
      addComment(input: $input) { commentEdge { node { url } } }
    }
    """

    /// A reply draft's comment in its discussion (`postDiscussionComment`).
    static let addDiscussionCommentMutation = """
    mutation AddDiscussionComment($input: AddDiscussionCommentInput!) {
      addDiscussionComment(input: $input) { comment { url } }
    }
    """

    /// My latest review of a pull request, or the newest comments of an issue or a discussion (`isPosted`).
    static let postedQuery = """
    query Posted($id: ID!) {
      node(id: $id) {
        ... on PullRequest { viewerLatestReview { state body submittedAt commit { oid } } }
        ... on Issue { comments(last: 50) { nodes { body createdAt viewerDidAuthor } } }
        ... on Discussion { comments(last: 50) { nodes { body createdAt viewerDidAuthor } } }
      }
      rateLimit { cost remaining resetAt }
    }
    """

    /// The discussion of a pull request (node id) as Markdown for `discussion.md`, and its head commit.
    public func backgroundContext(prID: String) async throws -> BackgroundContext {
        let data: DiscussionData = try await run(Self.discussionQuery, ["id": prID])
        guard let pr = data.node, let head = pr.headRefOid else { throw AccountStatus.failed("Not a pull request, or no access") }
        let discussion = BackgroundPlanner.capped(Data(Self.markdown(pr).utf8), cap: BackgroundPlanner.discussionCap, what: "discussion")
        return BackgroundContext(head: head, open: pr.state == "OPEN", isDraft: pr.isDraft ?? false, discussion: discussion.text, discussionCut: discussion.cut)
    }

    /// The issue (node id) as Markdown for `discussion.md`: description, comments, the repository's labels.
    public func issueContext(issueID: String) async throws -> BackgroundContext {
        let data: IssueDiscussionData = try await run(Self.issueDiscussionQuery, ["id": issueID])
        guard let issue = data.node, issue.number != nil else { throw AccountStatus.failed("Not an issue, or no access") }
        let discussion = BackgroundPlanner.capped(Data(Self.markdown(issue).utf8), cap: BackgroundPlanner.discussionCap, what: "discussion")
        return BackgroundContext(head: "", open: issue.state == "OPEN", isDraft: false, discussion: discussion.text, discussionCut: discussion.cut)
    }

    /// The discussion (node id) as Markdown for `discussion.md`: text, comments with their replies, the marked answer. `open` is
    /// false when it is closed or locked.
    public func discussionContext(discussionID: String) async throws -> BackgroundContext {
        let data: DiscussionThreadData = try await run(Self.discussionThreadQuery, ["id": discussionID])
        guard let thread = data.node, thread.number != nil else { throw AccountStatus.failed("Not a discussion, or no access") }
        let discussion = BackgroundPlanner.capped(Data(Self.markdown(thread).utf8), cap: BackgroundPlanner.discussionCap, what: "discussion")
        return BackgroundContext(head: "", open: thread.closed != true && thread.locked != true, isDraft: false, discussion: discussion.text, discussionCut: discussion.cut)
    }

    /// `diff.patch`: the pull request's diff (REST, `application/vnd.github.diff`), capped (`BackgroundPlanner.diffCap`).
    public func diff(repo: String, number: Int) async throws -> (text: String, cut: BackgroundDraft.Cut?) {
        guard LaunchPlanner.isValidRepo(repo), let url = URL(string: "https://api.github.com/repos/\(repo)/pulls/\(number)") else {
            throw AccountStatus.failed("Unexpected repository name: \(repo)")
        }
        var request = URLRequest(url: url)
        request.setValue("bearer \(token)", forHTTPHeaderField: "Authorization")
        request.setValue("application/vnd.github.diff", forHTTPHeaderField: "Accept")
        let data: Data, http: HTTPURLResponse
        do { (data, http) = try await transport.send(request) } catch { throw Self.status(for: error) }
        if http.statusCode == 406 || http.statusCode == 422 { throw AccountStatus.failed("GitHub can't produce this diff (too large)") }
        // On a private repository GitHub gives a diff only to a token that may read the code. Its list of files needs just Pull requests: Read.
        if http.statusCode == 403, String(decoding: data, as: UTF8.self).contains("Resource not accessible") { return try await diffFromFiles(repo: repo, number: number) }
        if let status = Self.status(http, errors: [], hasData: true) { throw status }
        return BackgroundPlanner.capped(data, cap: BackgroundPlanner.diffCap, what: "diff")
    }

    private struct RESTFile: Decodable { var filename: String, previous_filename: String?, status: String, changes: Int, patch: String? }

    /// A file name may hold a line break, which would fake a line of the diff.
    private static func oneLine(_ name: String) -> String {
        String(String.UnicodeScalarView(name.unicodeScalars.map { [.control, .lineSeparator, .paragraphSeparator].contains($0.properties.generalCategory) ? " " : $0 }))
    }

    /// The same diff, put together from the list of files. GitHub leaves out the patch of a very large file and stops at 3000 files: the text
    /// says so and `cut` is set, its `total` at least that much.
    private func diffFromFiles(repo: String, number: Int) async throws -> (text: String, cut: BackgroundDraft.Cut?) {
        var text = "", missing = 0
        for page in 1...30 {
            var request = URLRequest(url: URL(string: "https://api.github.com/repos/\(repo)/pulls/\(number)/files?per_page=100&page=\(page)")!)
            request.setValue("bearer \(token)", forHTTPHeaderField: "Authorization")
            request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
            let (data, http) = try await send(request)
            guard http.statusCode == 200, let files = try? Self.decoder.decode([RESTFile].self, from: data) else {
                throw Self.status(http, errors: [], hasData: false) ?? .failed("HTTP \(http.statusCode)")
            }
            for var file in files {
                file.filename = Self.oneLine(file.filename)
                let old = file.previous_filename.map(Self.oneLine) ?? file.filename
                text += "diff --git a/\(old) b/\(file.filename)\n"
                if old != file.filename { text += "\(file.status == "copied" ? "copy" : "rename") from \(old)\n\(file.status == "copied" ? "copy" : "rename") to \(file.filename)\n" }
                if let patch = file.patch {
                    text += "--- \(file.status == "added" ? "/dev/null" : "a/\(old)")\n+++ \(file.status == "removed" ? "/dev/null" : "b/\(file.filename)")\n\(patch)\n"
                } else if file.changes > 0 {
                    text += "[PullPing: GitHub left out \(file.changes) changed lines of this file (too large)]\n"
                    missing += file.changes
                } else if old == file.filename {
                    text += "[PullPing: \(file.status), no changed lines: a binary or empty file, or its mode]\n"
                }
            }
            if files.count < 100 { break }
            if page == 30 {
                text += "[PullPing: GitHub lists at most 3000 files; the rest is missing]\n"
                missing += 1
            }
        }
        var (diff, cut) = BackgroundPlanner.capped(Data(text.utf8), cap: BackgroundPlanner.diffCap, what: "diff")
        if missing > 0 { cut = BackgroundDraft.Cut(kept: cut?.kept ?? text.utf8.count, total: text.utf8.count + missing) }
        return (diff, cut)
    }

    /// The pull request's head commit and whether it is open, fresh, right before a post.
    public func pullRequestHead(prID: String) async throws -> (head: String, open: Bool) {
        let data: HeadData = try await run(Self.headQuery, ["id": prID])
        guard let node = data.node, let head = node.headRefOid else { throw AccountStatus.failed("Not a pull request, or no access") }
        return (head, node.state == "OPEN")
    }

    /// The request `postReview` sends (tests check it with a fake transport; nothing else builds a write).
    func reviewRequest(prID: String, commitOID: String, event: DraftPost.Event, body: String) throws -> URLRequest {
        try request(Self.addReviewMutation, ["input": ["pullRequestId": prID, "commitOID": commitOID, "event": event.rawValue, "body": body]])
    }

    /// Posts one review pinned to `commitOID`. Called only from the draft window's Post button, never from the CLI or a rule.
    /// GitHub's own refusal (a read-only token, an own pull request) comes back as the error's text.
    public func postReview(prID: String, commitOID: String, event: DraftPost.Event, body: String) async throws -> URL? {
        let request = try reviewRequest(prID: prID, commitOID: commitOID, event: event, body: body)
        let data: Data, http: HTTPURLResponse
        do { (data, http) = try await transport.send(request) } catch { throw Self.status(for: error) }
        let decoded = try? Self.decoder.decode(GraphQLResponse<AddReviewData>.self, from: data)
        if let review = decoded?.data?.addPullRequestReview?.pullRequestReview { return URL(string: review.url ?? "") }
        if http.statusCode == 401 { throw AccountStatus.badToken }
        throw AccountStatus.failed(decoded?.errors?.first.map { PromptTemplate.clean($0.message, max: 300) } ?? "HTTP \(http.statusCode)")
    }

    /// The request `postIssueComment` sends (tests check it with a fake transport).
    func commentRequest(issueID: String, body: String) throws -> URLRequest {
        try request(Self.addCommentMutation, ["input": ["subjectId": issueID, "body": body]])
    }

    /// Posts one comment on an issue. Called only from the triage draft window's Post Comment button, never from the CLI or a
    /// rule. GitHub's own refusal (a token without Issues write) comes back as the error's text.
    public func postIssueComment(issueID: String, body: String) async throws -> URL? {
        try await postComment(commentRequest(issueID: issueID, body: body))
    }

    /// The request `postDiscussionComment` sends (tests check it with a fake transport).
    func discussionCommentRequest(discussionID: String, body: String) throws -> URLRequest {
        try request(Self.addDiscussionCommentMutation, ["input": ["discussionId": discussionID, "body": body]])
    }

    /// Posts one comment in a discussion, at the top level (no `replyToId`: the draft doesn't know which comment it answers).
    /// Called only from the draft window's Post Comment button, never from the CLI or a rule.
    public func postDiscussionComment(discussionID: String, body: String) async throws -> URL? {
        try await postComment(discussionCommentRequest(discussionID: discussionID, body: body), permission: "Discussions")
    }

    /// Posts a triage draft's reply where the draft is from: on its issue, or in its discussion.
    public func postReply(_ draft: BackgroundDraft, body: String) async throws -> URL? {
        draft.isDiscussion ? try await postDiscussionComment(discussionID: draft.prID, body: body) : try await postIssueComment(issueID: draft.prID, body: body)
    }

    /// Sends one comment, once (`run` would retry, which could post twice). `permission`: what a token that may not write lacks.
    private func postComment(_ request: URLRequest, permission: String? = nil) async throws -> URL? {
        let data: Data, http: HTTPURLResponse
        do { (data, http) = try await transport.send(request) } catch { throw Self.status(for: error) }
        let decoded = try? Self.decoder.decode(GraphQLResponse<AddCommentData>.self, from: data)
        if let comment = decoded?.data?.comment { return URL(string: comment.url ?? "") }
        if http.statusCode == 401 { throw AccountStatus.badToken }
        if let permission, decoded?.errors?.contains(where: { $0.message.contains("Resource not accessible") }) == true { throw AccountStatus.missingPermission(permission) }
        throw AccountStatus.failed(decoded?.errors?.first.map { PromptTemplate.clean($0.message, max: 300) } ?? "HTTP \(http.statusCode)")
    }

    /// Is this draft on GitHub already? A post whose answer got lost (a dropped connection) must not go out twice. Matches my own review
    /// (same text, verdict and commit) or comment (same text), written since the draft was made.
    public func isPosted(_ draft: BackgroundDraft, event: DraftPost.Event, body: String) async throws -> Bool {
        let data: PostedData = try await run(Self.postedQuery, ["id": draft.prID])
        func same(_ text: String?, _ at: Date?) -> Bool {
            guard let at, at >= draft.createdAt.addingTimeInterval(-300) else { return false }  // GitHub's clock and this Mac's differ
            return Self.plain(text ?? "") == Self.plain(body)
        }
        if draft.action == .triage {
            return data.node?.comments?.items.contains { $0.viewerDidAuthor == true && same($0.body, $0.createdAt) } ?? false
        }
        guard let review = data.node?.viewerLatestReview else { return false }
        let state = switch event { case .comment: "COMMENTED"; case .requestChanges: "CHANGES_REQUESTED"; case .approve: "APPROVED" }
        // nil: a token without Contents: Read isn't told the commit.
        return review.state == state && (review.commit?.oid ?? draft.head) == draft.head && same(review.body, review.submittedAt)
    }

    private static func plain(_ text: String) -> String {
        text.replacingOccurrences(of: "\r\n", with: "\n").trimmingCharacters(in: .whitespacesAndNewlines)
    }

    /// Posts the draft, once: when it fails, GitHub is asked whether it arrived all the same. Throws GitHub's refusal, or `DraftPost.Unanswered`
    /// when nobody can tell. Ask `isPosted` first.
    public func post(_ draft: BackgroundDraft, event: DraftPost.Event, body: String) async throws {
        do {
            if draft.action == .triage {
                _ = try await postReply(draft, body: body)
            } else {
                _ = try await postReview(prID: draft.prID, commitOID: draft.head, event: event, body: body)
            }
        } catch {
            if (error as? AccountStatus) == .badToken { throw error }  // it had no effect, and asking would fail too
            guard let arrived = try? await isPosted(draft, event: event, body: body) else { throw DraftPost.Unanswered() }
            if !arrived { throw error }
        }
    }

    /// A discussion's `discussion.md`, as `markdown(_ pr:)`; replies one heading level under their comment.
    static func markdown(_ discussion: DiscussionThreadData.Discussion) -> String {
        typealias Comment = DiscussionThreadData.Comment
        func heading(_ mark: String, _ c: Comment, answer: Bool) -> String {
            "\(mark) @\(c.author?.login ?? "ghost") · \(c.createdAt?.ISO8601Format() ?? "")" + (answer ? " · marked answer" : "")
        }
        let comments = discussion.comments?.items ?? []
        var lines = ["# \(discussion.title ?? "") (#\(discussion.number ?? 0))",
                     "Author @\(discussion.author?.login ?? "ghost") · category \(discussion.category?.name ?? "none") · \(discussion.answer == nil ? "no marked answer" : "answered")",
                     "", "## Text", "", (discussion.body ?? "").isEmpty ? "(none)" : discussion.body ?? ""]
        if let answer = discussion.answer, !comments.contains(where: { $0.isAnswer == true || $0.replies?.items.contains { $0.isAnswer == true } == true }) {
            lines += ["", "## Marked answer (an older comment)", "", heading("###", answer, answer: true), "", answer.body ?? ""]
        }
        lines += ["", "## Comments (\(comments.count))"]
        for c in comments {
            lines += ["", heading("###", c, answer: c.isAnswer == true), "", c.body ?? ""]
            for r in c.replies?.items ?? [] { lines += ["", heading("#### Reply by", r, answer: r.isAnswer == true), "", r.body ?? ""] }
        }
        return lines.joined(separator: "\n") + "\n"
    }

    /// An issue's `discussion.md`, as `markdown(_ pr:)`.
    static func markdown(_ issue: IssueDiscussionData.Issue) -> String {
        func who(_ login: Login?) -> String { "@" + (login?.login ?? "ghost") }
        let labels = issue.labels?.items.map(\.name) ?? []
        var lines = ["# \(issue.title ?? "") (#\(issue.number ?? 0))",
                     "Author \(who(issue.author)) · \(issue.state ?? "") · labels: \(labels.isEmpty ? "none" : labels.joined(separator: ", "))",
                     "", "## Description", "", (issue.body ?? "").isEmpty ? "(none)" : issue.body ?? ""]
        let comments = issue.comments?.items ?? []
        lines += ["", "## Comments (\(comments.count))"]
        for c in comments { lines += ["", "### \(who(c.author)) · \(c.createdAt?.ISO8601Format() ?? "")", "", c.body ?? ""] }
        let repoLabels = issue.repository?.labels?.items.map(\.name) ?? []
        lines += ["", "## Labels in this repository", "", repoLabels.isEmpty ? "(none)" : repoLabels.joined(separator: ", ")]
        return lines.joined(separator: "\n") + "\n"
    }

    /// `discussion.md`. GitHub text as written (it is the agent's input), under headings that name who wrote it.
    static func markdown(_ pr: DiscussionData.PR) -> String {
        func who(_ login: Login?) -> String { "@" + (login?.login ?? "ghost") }
        var lines = ["# \(pr.title ?? "") (#\(pr.number ?? 0))",
                     "Author \(who(pr.author)) · \(pr.state ?? "") · branch \(pr.headRefName ?? "") into \(pr.baseRefName ?? "") · head \(pr.headRefOid ?? "")",
                     "", "## Description", "", (pr.body ?? "").isEmpty ? "(none)" : pr.body ?? ""]
        let reviews = pr.reviews?.items ?? []
        lines += ["", "## Reviews (\(reviews.count))"]
        for r in reviews {
            lines += ["", "### \(who(r.author)) · \(r.state ?? "") · \(r.submittedAt.map { $0.ISO8601Format() } ?? "pending")", "", r.body ?? ""]
            for c in r.comments?.items ?? [] { lines += ["", "- `\(c.path ?? ""):\(c.line.map(String.init) ?? "outdated")` \(who(c.author)): \(c.body ?? "")"] }
        }
        let comments = pr.comments?.items ?? []
        lines += ["", "## Comments (\(comments.count))"]
        for c in comments { lines += ["", "### \(who(c.author)) · \(c.createdAt?.ISO8601Format() ?? "")", "", c.body ?? ""] }
        return lines.joined(separator: "\n") + "\n"
    }
}

struct DiscussionData: Decodable {
    struct PR: Decodable {
        struct Review: Decodable {
            struct Comment: Decodable { var path: String?; var line: Int?; var body: String?; var author: Login? }
            var author: Login?; var state: String?; var submittedAt: Date?; var body: String?; var comments: Nodes<Comment>?
        }
        struct Comment: Decodable { var author: Login?; var createdAt: Date?; var body: String? }
        var number: Int?; var title: String?; var url: String?; var state: String?; var isDraft: Bool?; var headRefOid: String?
        var headRefName: String?; var baseRefName: String?; var body: String?; var author: Login?
        var reviews: Nodes<Review>?; var comments: Nodes<Comment>?
    }
    var node: PR?
}

struct IssueDiscussionData: Decodable {
    struct Issue: Decodable {
        struct Label: Decodable { var name: String }
        struct Repo: Decodable { var labels: Nodes<Label>? }
        var number: Int?; var title: String?; var url: String?; var state: String?; var body: String?; var author: Login?
        var labels: Nodes<Label>?; var repository: Repo?; var comments: Nodes<DiscussionData.PR.Comment>?
    }
    var node: Issue?
}

struct DiscussionThreadData: Decodable {
    struct Comment: Decodable { var author: Login?; var createdAt: Date?; var isAnswer: Bool?; var body: String?; var replies: Nodes<Comment>? }
    struct Discussion: Decodable {
        struct Category: Decodable { var name: String }
        var number: Int?; var title: String?; var url: String?; var closed: Bool?; var locked: Bool?; var body: String?; var author: Login?
        var category: Category?; var answer: Comment?; var comments: Nodes<Comment>?
    }
    var node: Discussion?
}

struct HeadData: Decodable {
    struct Node: Decodable { var headRefOid: String?; var state: String? }
    var node: Node?
}

struct PostedData: Decodable {
    struct Commit: Decodable { var oid: String? }
    struct Review: Decodable { var state: String?; var body: String?; var submittedAt: Date?; var commit: Commit? }
    struct Comment: Decodable { var body: String?; var createdAt: Date?; var viewerDidAuthor: Bool? }
    struct Node: Decodable { var viewerLatestReview: Review?; var comments: Nodes<Comment>? }
    var node: Node?
}

struct AddReviewData: Decodable {
    struct Payload: Decodable {
        struct Review: Decodable { var url: String?; var state: String? }
        var pullRequestReview: Review?
    }
    var addPullRequestReview: Payload?
}

struct AddCommentData: Decodable {
    struct Node: Decodable { var url: String? }
    struct Payload: Decodable {
        struct Edge: Decodable { var node: Node? }
        var commentEdge: Edge?
    }
    struct DiscussionPayload: Decodable { var comment: Node? }
    var addComment: Payload?
    var addDiscussionComment: DiscussionPayload?
    var comment: Node? { addComment?.commentEdge?.node ?? addDiscussionComment?.comment }
}
