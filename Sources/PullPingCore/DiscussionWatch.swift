import Foundation

/// Discussions in the repositories I watch (the same list as `IssueWatch`), found by a search of their own. Pure.
public enum DiscussionWatch {
    /// The watched-discussions search; nil when there is nothing to watch. The scope is `IssueWatch.query`'s, so both follow one
    /// list and its rule that a search without a positive scope never runs. Last updated first: when more is open than the
    /// search returns, what moves is still found.
    public static func query(owned: Bool, extra: [String], excluded: [String] = []) -> String? {
        IssueWatch.query(owned: owned, extra: extra, excluded: excluded).map { issues in
            let scope = issues.split(separator: " ").filter { term in ["user:", "repo:", "-repo:"].contains { term.hasPrefix($0) } }
            return "is:open sort:updated-desc " + scope.joined(separator: " ")
        }
    }
}

/// The discussion part of a poll: discover, stamps, changed, refresh, diff, clean-up and first sync, apart from the pull
/// requests and issues, which are stored before it starts.
struct DiscussionPoll {
    struct Result {
        var events: [PREvent] = []
        /// What stopped it: nothing is lost, the next poll reads the rest.
        var error: AccountStatus?
        var found = 0, refreshed = 0
    }

    var account: Account
    var login: String
    /// Every account's login, lowercased, `login` too.
    var logins: Set<String>
    var client: GitHubClient
    var store: StateStore
    var settings: AppSettings
    var now: Date

    /// Track Discussions is off: they go, and turning it on again starts with a silent first sync.
    static func forget(_ id: UUID, _ store: StateStore) {
        let state = store.state
        guard state.baselinedDiscussionAccounts?.contains(id) == true || state.prs.values.contains(where: { $0.isDiscussion && $0.accountID == id }) else { return }
        store.update { state in
            state.prs = state.prs.filter { !($0.value.isDiscussion && $0.value.accountID == id) }
            state.baselinedDiscussionAccounts?.remove(id)
            state.discussionsSince?[id] = nil
            state.discussionsPolledAt?[id] = nil
        }
    }

    func run() async -> Result {
        var result = Result()
        do { try await poll(&result) } catch { result.error = GitHubClient.status(for: error) }
        return result
    }

    private func poll(_ result: inout Result) async throws {
        let excluded = settings.excludedIssueRepos, before = store.state
        let patterns = IssueWatch.patterns(login: login, owned: settings.watchOwnedIssues, extra: settings.watchedIssueRepos)
        let since = before.discussionsSince?[account.id] ?? [:]
        // As for issues: every account's patterns decide what is watched, and only what was opened since the last poll is new.
        let others = (before.discussionsSince ?? [:]).filter { $0.key != account.id }.map(\.value)
        let watchPatterns = patterns + others.flatMap(\.keys).filter { !patterns.contains($0) }
        let watchSince = others.reduce(since) { $0.merging($1) { min($0, $1) } }
        let lastPoll = before.discussionsPolledAt?[account.id].map { $0.addingTimeInterval(-300) } ?? .distantPast

        // 1. Discover, then stamps for the tracked ones the search missed (closed, or past its 500).
        var stamps: [DiscussionStamp] = []
        if let query = DiscussionWatch.query(owned: settings.watchOwnedIssues, extra: settings.watchedIssueRepos, excluded: excluded) {
            (stamps, result.found) = try await client.discoverDiscussions(query)
            // A token that may not read discussions finds none: not a first sync, or all of them would look read once it may.
            if stamps.isEmpty, let warning = client.warning { throw warning }
        }
        let found = Set(stamps.map(\.id))
        let tracked = before.prs.values.filter { $0.isDiscussion && $0.accountID == account.id && !found.contains($0.id) }.map(\.id).sorted()
        let (extra, missing) = try await client.discussionStamps(tracked)
        // Null after a refusal ("Resource not accessible") does not mean deleted.
        let gone = client.warning == nil ? missing : []

        // 2. Changed: new ones in the search's order, at most 100 a poll (the rest follow, silent: they were open before).
        let all = (stamps + extra).filter { !before.ignoredIDs.contains($0.id) }
        let known = all.filter { stamp in before.prs[stamp.id].map(stamp.differs) ?? false }
        let fresh = all.filter { before.prs[$0.id] == nil }.prefix(Poller.maxFreshWatched)
        if let limit = client.rateLimit, limit.remaining < Poller.minRemaining { return }

        // 3. Refresh. What was read is kept when a batch fails, so a slow one is not paid for again with all the others; two
        // failures end it.
        var snapshots: [PRSnapshot] = [], failures: [Error] = []
        for batch in (known + fresh).map(\.id).chunked(GitHubClient.refreshBatch) where failures.count < 2 {
            do { snapshots += try await client.refreshDiscussions(batch) } catch { failures.append(error) }
        }
        result.refreshed = snapshots.count

        // 4. Diff, clean up, store. The first sync is silent and marks what it brings read.
        result.events = store.update { state in
            var events: [PREvent] = []
            for id in gone where state.prs[id]?.isDiscussion == true { state.prs[id] = nil }
            var baselined = state.baselinedDiscussionAccounts ?? []
            let first = baselined.insert(account.id).inserted
            state.baselinedDiscussionAccounts = baselined
            for snapshot in snapshots where !state.ignoredIDs.contains(snapshot.id) {
                let old = state.prs[snapshot.id]
                let watchedSince = IssueWatch.since(snapshot.repo, patterns: watchPatterns, since: watchSince, excluded: excluded, now: now).map { max($0, lastPoll) }
                var (pr, new) = EventEngine.diff(old: old, snapshot: snapshot, me: login, accountID: account.id, inRequestedSearch: false,
                                                 inReviewedSearch: false, watchedSince: watchedSince, ownLogins: logins,
                                                 ignoreBots: settings.ignoreBots, now: now)
                if old == nil {
                    RepoMute.apply(&pr, muted: state.mutedRepos)
                    if first { pr.lastReadAt = now }
                }
                pr.lastWord = LastWord.of(snapshot, logins: logins)
                state.prs[snapshot.id] = pr
                if old != nil || !first { events += new }
            }
            for (id, pr) in state.prs where pr.isDiscussion {
                let watched = IssueWatch.matches(pr.repo, watchPatterns, excluded: excluded)
                // Left the watch list and I have no part in it: it goes (not ignored, so watching again brings it back).
                if watched || !pr.roles.isEmpty { state.prs[id]?.watched = watched } else { state.prs[id] = nil }
            }
            var dates = state.discussionsSince ?? [:]
            dates[account.id] = Dictionary(patterns.map { ($0, since[$0] ?? now) }, uniquingKeysWith: { a, _ in a })
            state.discussionsSince = dates
            // Not after a failed batch: what was opened since then is still new when the next poll reads it.
            if first || failures.isEmpty { state.discussionsPolledAt = (state.discussionsPolledAt ?? [:]).merging([account.id: now]) { $1 } }
            return events.filter { state.prs[$0.prID] != nil }
        }
        if let error = failures.first { throw error }
    }
}
