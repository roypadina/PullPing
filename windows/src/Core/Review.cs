using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace PullPing;

/// <summary>What a background run gets of an item: its state and its discussion as text.</summary>
/// <param name="Head">"" on an issue or a discussion.</param>
internal sealed record BackgroundContext(string Head, bool Open, bool IsDraft, string Discussion, BackgroundDraft.Cut? DiscussionCut = null);

internal static partial class GraphQL
{
    internal const string Discussion = """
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
        """;

    internal const string IssueDiscussion = """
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
        """;

    internal const string DiscussionThread = """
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
        """;

    internal const string Head = "query Head($id: ID!) { node(id: $id) { ... on PullRequest { headRefOid state } } rateLimit { cost remaining resetAt } }";

    /// <summary>My latest review of a pull request, or the newest comments of an issue or a discussion (`IsPosted`).</summary>
    internal const string Posted = """
        query Posted($id: ID!) {
          node(id: $id) {
            ... on PullRequest { viewerLatestReview { state body submittedAt commit { oid } } }
            ... on Issue { comments(last: 50) { nodes { body createdAt viewerDidAuthor } } }
            ... on Discussion { comments(last: 50) { nodes { body createdAt viewerDidAuthor } } }
          }
          rateLimit { cost remaining resetAt }
        }
        """;

    internal const string AddReview = """
        mutation AddReview($input: AddPullRequestReviewInput!) {
          addPullRequestReview(input: $input) { pullRequestReview { url state } }
        }
        """;

    internal const string AddComment = """
        mutation AddComment($input: AddCommentInput!) {
          addComment(input: $input) { commentEdge { node { url } } }
        }
        """;

    internal const string AddDiscussionComment = """
        mutation AddDiscussionComment($input: AddDiscussionCommentInput!) {
          addDiscussionComment(input: $input) { comment { url } }
        }
        """;
}

internal sealed partial class GitHubClient
{
    /// <summary>Swift's `backgroundContext(prID:)`.</summary>
    internal async Task<BackgroundContext> PullContext(string prID)
    {
        var data = await Run(GraphQL.Discussion, x => ReadNode(x, DiscussionData.PR.FromJson), Json.Object(("id", prID)));
        if (data.Value is not { HeadRefOid: { } head } pr) throw new AccountStatusException(AccountStatus.Failed("Not a pull request, or no access"));
        var (text, cut) = CapDiscussion(Markdown(pr));
        return new(head, pr.State == "OPEN", pr.IsDraft ?? false, text, cut);
    }

    internal async Task<BackgroundContext> IssueContext(string issueID)
    {
        var data = await Run(GraphQL.IssueDiscussion, x => ReadNode(x, IssueDiscussionData.Issue.FromJson), Json.Object(("id", issueID)));
        if (data.Value is not { Number: not null } issue) throw new AccountStatusException(AccountStatus.Failed("Not an issue, or no access"));
        var (text, cut) = CapDiscussion(Markdown(issue));
        return new("", issue.State == "OPEN", false, text, cut);
    }

    internal async Task<BackgroundContext> DiscussionContext(string discussionID)
    {
        var data = await Run(GraphQL.DiscussionThread, x => ReadNode(x, DiscussionThreadData.Discussion.FromJson), Json.Object(("id", discussionID)));
        if (data.Value is not { Number: not null } thread) throw new AccountStatusException(AccountStatus.Failed("Not a discussion, or no access"));
        var (text, cut) = CapDiscussion(Markdown(thread));
        return new("", thread.Closed != true && thread.Locked != true, false, text, cut);
    }

    private static (string Text, BackgroundDraft.Cut? Cut) CapDiscussion(string markdown) =>
        BackgroundPlanner.Capped(Encoding.UTF8.GetBytes(markdown), BackgroundPlanner.DiscussionCap, "discussion");

    internal async Task<(string Text, BackgroundDraft.Cut? Cut)> Diff(string repo, int number)
    {
        if (!LaunchPlanner.IsValidRepo(repo)) throw new AccountStatusException(AccountStatus.Failed($"Unexpected repository name: {repo}"));
        var reply = await SendOnce(RestRequest(FormattableString.Invariant($"/repos/{repo}/pulls/{number}"), "application/vnd.github.diff"));
        if (reply.Status is 406 or 422) throw new AccountStatusException(AccountStatus.Failed("GitHub can't produce this diff (too large)"));
        // On a private repository GitHub gives a diff only to a token that may read the code. Its list of files needs just Pull requests: Read.
        if (reply.Status == 403 && Encoding.UTF8.GetString(reply.Body).Contains("Resource not accessible", StringComparison.Ordinal)) return await DiffFromFiles(repo, number);
        if (StatusOf(reply, [], hasData: true) is { } status) throw new AccountStatusException(status);
        return BackgroundPlanner.Capped(reply.Body, BackgroundPlanner.DiffCap, "diff");
    }

    private sealed record RestFile(string Filename, string? PreviousFilename, string Status, int Changes, string? Patch)
    {
        internal static RestFile FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Need("filename", Json.Text), o.Read("previous_filename", Json.Text), o.Need("status", Json.Text), o.Need("changes", Json.Int), o.Read("patch", Json.Text));
        }
    }

    /// <summary>A file name may hold a line break, which would fake a line of the diff.</summary>
    private static string OneLine(string name) => string.Concat(name.Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c));

    /// <summary>
    /// The same diff, put together from the list of files. GitHub leaves out the patch of a very large file and stops at 3000 files: the text
    /// says so and `Cut` is set, its `Total` at least that much.
    /// </summary>
    private async Task<(string Text, BackgroundDraft.Cut? Cut)> DiffFromFiles(string repo, int number)
    {
        var text = new StringBuilder();
        var missing = 0;
        for (var page = 1; page <= 30; page++)
        {
            var reply = await Send(RestRequest(FormattableString.Invariant($"/repos/{repo}/pulls/{number}/files?per_page=100&page={page}")));
            if (reply.Status != 200 || Json.TryRead(reply.Body, x => Json.List(x, RestFile.FromJson)) is not { } files)
                throw new AccountStatusException(StatusOf(reply, [], hasData: false) ?? AccountStatus.Failed($"HTTP {reply.Status}"));
            foreach (var file in files)
            {
                var name = OneLine(file.Filename);
                var old = file.PreviousFilename is { } previous ? OneLine(previous) : name;
                text.Append($"diff --git a/{old} b/{name}\n");
                var move = file.Status == "copied" ? "copy" : "rename";
                if (old != name) text.Append($"{move} from {old}\n{move} to {name}\n");
                if (file.Patch is { } patch)
                    text.Append($"--- {(file.Status == "added" ? "/dev/null" : "a/" + old)}\n+++ {(file.Status == "removed" ? "/dev/null" : "b/" + name)}\n{patch}\n");
                else if (file.Changes > 0)
                {
                    text.Append(CultureInfo.InvariantCulture, $"[PullPing: GitHub left out {file.Changes} changed lines of this file (too large)]\n");
                    missing += file.Changes;
                }
                else if (old == name) text.Append($"[PullPing: {file.Status}, no changed lines: a binary or empty file, or its mode]\n");
            }
            if (files.Count < 100) break;
            if (page == 30)
            {
                text.Append("[PullPing: GitHub lists at most 3000 files; the rest is missing]\n");
                missing++;
            }
        }
        var bytes = Encoding.UTF8.GetBytes(text.ToString());
        var (diff, cut) = BackgroundPlanner.Capped(bytes, BackgroundPlanner.DiffCap, "diff");
        return (diff, missing > 0 ? new(cut?.Kept ?? bytes.Length, bytes.Length + missing) : cut);
    }

    internal async Task<(string Head, bool Open)> PullRequestHead(string prID)
    {
        var data = await Run(GraphQL.Head, x => ReadNode(x, HeadData.FromJson), Json.Object(("id", prID)));
        if (data.Value is not { HeadRefOid: { } head } node) throw new AccountStatusException(AccountStatus.Failed("Not a pull request, or no access"));
        return (head, node.State == "OPEN");
    }

    internal HttpCall ReviewRequest(string prID, string commitOID, DraftPost.Event e, string body) =>
        Request(GraphQL.AddReview, Json.Object(("input", Json.Object(("pullRequestId", prID), ("commitOID", commitOID), ("event", e.Raw()), ("body", body)))));

    internal async Task<Url?> PostReview(string prID, string commitOID, DraftPost.Event e, string body)
    {
        var reply = await SendOnce(ReviewRequest(prID, commitOID, e, body));
        var decoded = Json.TryRead(reply.Body, x => GraphQLResponse<AddReviewData>.FromJson(x, AddReviewData.FromJson));
        if (decoded?.Data?.Review is { } review) return Url.Parse(review.Url);
        throw PostFailure(reply, decoded?.Errors);
    }

    internal HttpCall CommentRequest(string issueID, string body) =>
        Request(GraphQL.AddComment, Json.Object(("input", Json.Object(("subjectId", issueID), ("body", body)))));

    internal Task<Url?> PostIssueComment(string issueID, string body) => PostComment(CommentRequest(issueID, body));

    internal HttpCall DiscussionCommentRequest(string discussionID, string body) =>
        Request(GraphQL.AddDiscussionComment, Json.Object(("input", Json.Object(("discussionId", discussionID), ("body", body)))));

    internal Task<Url?> PostDiscussionComment(string discussionID, string body) => PostComment(DiscussionCommentRequest(discussionID, body), "Discussions");

    internal Task<Url?> PostReply(BackgroundDraft draft, string body) => draft.IsDiscussion
        ? PostDiscussionComment(draft.PrID, body) : PostIssueComment(draft.PrID, body);

    // A retry could post twice.
    private async Task<Url?> PostComment(HttpCall request, string? permission = null)
    {
        var reply = await SendOnce(request);
        var decoded = Json.TryRead(reply.Body, x => GraphQLResponse<AddCommentData>.FromJson(x, AddCommentData.FromJson));
        if (decoded?.Data?.Comment is { } comment) return Url.Parse(comment.Url);
        throw PostFailure(reply, decoded?.Errors, permission);
    }

    private static AccountStatusException PostFailure(HttpReply reply, ValueList<GraphQLError>? errors, string? permission = null)
    {
        if (reply.Status == 401) return new(AccountStatus.BadToken);
        if (permission is not null && errors?.Any(PermissionRefused) == true) return new(AccountStatus.MissingPermission(permission));
        return new(AccountStatus.Failed(errors?.FirstOrDefault() is { } first ? PromptTemplate.Clean(first.Message, 300) : $"HTTP {reply.Status}"));
    }

    /// <summary>
    /// Is this draft on GitHub already? A post whose answer got lost (a dropped connection) must not go out twice. Matches my own review
    /// (same text, verdict and commit) or comment (same text), written since the draft was made.
    /// </summary>
    internal async Task<bool> IsPosted(BackgroundDraft draft, DraftPost.Event e, string body)
    {
        var data = await Run(GraphQL.Posted, x => ReadNode(x, PostedData.FromJson), Json.Object(("id", draft.PrID)));
        static string Plain(string text) => Text.Trim(text.Replace("\r\n", "\n", StringComparison.Ordinal));
        bool Same(string? text, DateTimeOffset? at) =>
            at >= Dates.Plus(draft.CreatedAt, -300) && Plain(text ?? "") == Plain(body);  // GitHub's clock and this PC's differ
        if (draft.Action == BackgroundAction.Triage)
            return data.Value?.Comments?.Items.Any(x => x.ViewerDidAuthor == true && Same(x.Body, x.CreatedAt)) ?? false;
        var state = e switch { DraftPost.Event.Comment => "COMMENTED", DraftPost.Event.RequestChanges => "CHANGES_REQUESTED", _ => "APPROVED" };
        return data.Value?.ViewerLatestReview is { } review && review.State == state
            && (review.CommitOID ?? draft.Head) == draft.Head && Same(review.Body, review.SubmittedAt);
    }

    /// <summary>
    /// Posts the draft, once: when it fails, GitHub is asked whether it arrived all the same. Throws GitHub's refusal, or `DraftPost.UnansweredException`
    /// when nobody can tell. Ask `IsPosted` first.
    /// </summary>
    internal async Task Post(BackgroundDraft draft, DraftPost.Event e, string body)
    {
        try
        {
            if (draft.Action == BackgroundAction.Triage) await PostReply(draft, body);
            else await PostReview(draft.PrID, draft.Head, e, body);
        }
        catch (Exception problem) when (problem is not AccountStatusException { Status.Case: StatusCase.BadToken })  // that had no effect, and asking would fail too
        {
            bool arrived;
            try { arrived = await IsPosted(draft, e, body); }
            catch (Exception) { throw new DraftPost.UnansweredException(); }
            if (!arrived) throw;
        }
    }

    private sealed record NodeData<T>(T? Value) where T : class;
    private static NodeData<T> ReadNode<T>(JsonNode? node, Func<JsonNode?, T> read) where T : class => new(Json.Object(node).Read("node", read));

    /// <summary>A discussion's replies sit one heading level under their comment.</summary>
    internal static string Markdown(DiscussionThreadData.Discussion discussion)
    {
        static string Heading(string mark, DiscussionThreadData.Comment c, bool answer) =>
            $"{mark} {Who(c.Author)} · {c.CreatedAt?.Iso() ?? ""}" + (answer ? " · marked answer" : "");

        var comments = discussion.Comments?.Items ?? [];
        var lines = new List<string>
        {
            FormattableString.Invariant($"# {discussion.Title ?? ""} (#{discussion.Number ?? 0})"),
            $"Author {Who(discussion.Author)} · category {discussion.Category ?? "none"} · {(discussion.Answer is null ? "no marked answer" : "answered")}",
            "", "## Text", "", Description(discussion.Body),
        };
        if (discussion.Answer is { } answer && !comments.Any(x => x.IsAnswer == true || x.Replies?.Items.Any(r => r.IsAnswer == true) == true))
            lines.AddRange(["", "## Marked answer (an older comment)", "", Heading("###", answer, answer: true), "", answer.Body ?? ""]);

        lines.AddRange(["", FormattableString.Invariant($"## Comments ({comments.Count})")]);
        foreach (var comment in comments)
        {
            lines.AddRange(["", Heading("###", comment, comment.IsAnswer == true), "", comment.Body ?? ""]);
            foreach (var reply in comment.Replies?.Items ?? [])
                lines.AddRange(["", Heading("#### Reply by", reply, reply.IsAnswer == true), "", reply.Body ?? ""]);
        }
        return string.Join('\n', lines) + "\n";
    }

    internal static string Markdown(IssueDiscussionData.Issue issue)
    {
        var labels = issue.Labels?.Items ?? [];
        var lines = new List<string>
        {
            FormattableString.Invariant($"# {issue.Title ?? ""} (#{issue.Number ?? 0})"),
            $"Author {Who(issue.Author)} · {issue.State ?? ""} · labels: {(labels.Count == 0 ? "none" : string.Join(", ", labels))}",
            "", "## Description", "", Description(issue.Body),
        };
        AppendComments(lines, issue.Comments?.Items ?? []);
        var repoLabels = issue.RepositoryLabels?.Items ?? [];
        lines.AddRange(["", "## Labels in this repository", "", repoLabels.Count == 0 ? "(none)" : string.Join(", ", repoLabels)]);
        return string.Join('\n', lines) + "\n";
    }

    /// <summary>GitHub text as written (it is the agent's input), under headings that name who wrote it.</summary>
    internal static string Markdown(DiscussionData.PR pr)
    {
        var lines = new List<string>
        {
            FormattableString.Invariant($"# {pr.Title ?? ""} (#{pr.Number ?? 0})"),
            $"Author {Who(pr.Author)} · {pr.State ?? ""} · branch {pr.HeadRefName ?? ""} into {pr.BaseRefName ?? ""} · head {pr.HeadRefOid ?? ""}",
            "", "## Description", "", Description(pr.Body),
        };
        var reviews = pr.Reviews?.Items ?? [];
        lines.AddRange(["", FormattableString.Invariant($"## Reviews ({reviews.Count})")]);
        foreach (var review in reviews)
        {
            lines.AddRange(["", $"### {Who(review.Author)} · {review.State ?? ""} · {review.SubmittedAt?.Iso() ?? "pending"}", "", review.Body ?? ""]);
            foreach (var comment in review.Comments?.Items ?? [])
                lines.AddRange(["", $"- `{comment.Path ?? ""}:{comment.Line?.ToString(CultureInfo.InvariantCulture) ?? "outdated"}` {Who(comment.Author)}: {comment.Body ?? ""}"]);
        }
        AppendComments(lines, pr.Comments?.Items ?? []);
        return string.Join('\n', lines) + "\n";
    }

    private static string Who(Login? author) => "@" + (author?.Name ?? "ghost");
    private static string Description(string? body) => string.IsNullOrEmpty(body) ? "(none)" : body;

    private static void AppendComments(List<string> lines, ValueList<DiscussionData.Comment> comments)
    {
        lines.AddRange(["", FormattableString.Invariant($"## Comments ({comments.Count})")]);
        foreach (var comment in comments)
            lines.AddRange(["", $"### {Who(comment.Author)} · {comment.CreatedAt?.Iso() ?? ""}", "", comment.Body ?? ""]);
    }
}

internal static class DiscussionData
{
    internal sealed record PR(int? Number, string? Title, string? Url, string? State, bool? IsDraft, string? HeadRefOid,
        string? HeadRefName, string? BaseRefName, string? Body, Login? Author, Nodes<Review>? Reviews, Nodes<Comment>? Comments)
    {
        internal static PR FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Read("number", Json.Int), o.Read("title", Json.Text), o.Read("url", Json.Text), o.Read("state", Json.Text), o.Read("isDraft", Json.Flag),
                o.Read("headRefOid", Json.Text), o.Read("headRefName", Json.Text), o.Read("baseRefName", Json.Text), o.Read("body", Json.Text), o.Read("author", Login.FromJson),
                o.Read("reviews", x => Nodes<Review>.FromJson(x, Review.FromJson)), o.Read("comments", x => Nodes<Comment>.FromJson(x, Comment.FromJson)));
        }
    }

    internal sealed record Review(Login? Author, string? State, DateTimeOffset? SubmittedAt, string? Body, Nodes<LineComment>? Comments)
    {
        internal static Review FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Read("author", Login.FromJson), o.Read("state", Json.Text), o.Read("submittedAt", Json.IsoDate), o.Read("body", Json.Text),
                o.Read("comments", x => Nodes<LineComment>.FromJson(x, LineComment.FromJson)));
        }
    }

    internal sealed record LineComment(string? Path, int? Line, string? Body, Login? Author)
    {
        internal static LineComment FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Read("path", Json.Text), o.Read("line", Json.Int), o.Read("body", Json.Text), o.Read("author", Login.FromJson));
        }
    }

    internal sealed record Comment(Login? Author, DateTimeOffset? CreatedAt, string? Body)
    {
        internal static Comment FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Read("author", Login.FromJson), o.Read("createdAt", Json.IsoDate), o.Read("body", Json.Text));
        }
    }
}

internal static class IssueDiscussionData
{
    internal sealed record Issue(int? Number, string? Title, string? Url, string? State, string? Body, Login? Author,
        Nodes<string>? Labels, Nodes<string>? RepositoryLabels, Nodes<DiscussionData.Comment>? Comments)
    {
        internal static Issue FromJson(JsonNode? node)
        {
            static Nodes<string> LabelsOf(JsonNode? node) => Nodes<string>.FromJson(node, x => Json.Object(x).Need("name", Json.Text));
            var o = Json.Object(node);
            return new(o.Read("number", Json.Int), o.Read("title", Json.Text), o.Read("url", Json.Text), o.Read("state", Json.Text), o.Read("body", Json.Text),
                o.Read("author", Login.FromJson), o.Read("labels", LabelsOf), o.Read("repository", Json.Object)?.Read("labels", LabelsOf),
                o.Read("comments", x => Nodes<DiscussionData.Comment>.FromJson(x, DiscussionData.Comment.FromJson)));
        }
    }
}

internal static class DiscussionThreadData
{
    internal sealed record Comment(Login? Author, DateTimeOffset? CreatedAt, bool? IsAnswer, string? Body, Nodes<Comment>? Replies)
    {
        internal static Comment FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Read("author", Login.FromJson), o.Read("createdAt", Json.IsoDate), o.Read("isAnswer", Json.Flag), o.Read("body", Json.Text),
                o.Read("replies", x => Nodes<Comment>.FromJson(x, FromJson)));
        }
    }

    internal sealed record Discussion(int? Number, string? Title, string? Url, bool? Closed, bool? Locked, string? Body,
        Login? Author, string? Category, Comment? Answer, Nodes<Comment>? Comments)
    {
        internal static Discussion FromJson(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Read("number", Json.Int), o.Read("title", Json.Text), o.Read("url", Json.Text), o.Read("closed", Json.Flag), o.Read("locked", Json.Flag),
                o.Read("body", Json.Text), o.Read("author", Login.FromJson), o.Read("category", x => Json.Object(x).Need("name", Json.Text)),
                o.Read("answer", Comment.FromJson), o.Read("comments", x => Nodes<Comment>.FromJson(x, Comment.FromJson)));
        }
    }
}

internal sealed record HeadData(string? HeadRefOid, string? State)
{
    internal static HeadData FromJson(JsonNode? node)
    {
        var o = Json.Object(node);
        return new(o.Read("headRefOid", Json.Text), o.Read("state", Json.Text));
    }
}

internal sealed record PostedData(PostedData.Review? ViewerLatestReview, Nodes<PostedData.Comment>? Comments)
{
    /// <param name="CommitOID">null: a token without Contents: Read isn't told.</param>
    internal sealed record Review(string? State, string? Body, DateTimeOffset? SubmittedAt, string? CommitOID);
    internal sealed record Comment(string? Body, DateTimeOffset? CreatedAt, bool? ViewerDidAuthor);

    internal static PostedData FromJson(JsonNode? node)
    {
        static Review ReviewOf(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Read("state", Json.Text), o.Read("body", Json.Text), o.Read("submittedAt", Json.IsoDate),
                o.Read("commit", Json.Object)?.Read("oid", Json.Text));
        }
        static Comment CommentOf(JsonNode? node)
        {
            var o = Json.Object(node);
            return new(o.Read("body", Json.Text), o.Read("createdAt", Json.IsoDate), o.Read("viewerDidAuthor", Json.Flag));
        }
        var o = Json.Object(node);
        return new(o.Read("viewerLatestReview", ReviewOf), o.Read("comments", x => Nodes<Comment>.FromJson(x, CommentOf)));
    }
}

internal sealed record AddReviewData(AddReviewData.ReviewData? Review)
{
    internal sealed record ReviewData(string? Url, string? State);

    internal static AddReviewData FromJson(JsonNode? node) => new(Json.Object(node).Read("addPullRequestReview", Json.Object)?
        .Read("pullRequestReview", x => new ReviewData(Json.Object(x).Read("url", Json.Text), Json.Object(x).Read("state", Json.Text))));
}

internal sealed record AddCommentData(AddCommentData.CommentData? Comment)
{
    internal sealed record CommentData(string? Url);

    internal static AddCommentData FromJson(JsonNode? node)
    {
        static CommentData CommentOf(JsonNode? x) => new(Json.Object(x).Read("url", Json.Text));
        var o = Json.Object(node);
        var issue = o.Read("addComment", Json.Object)?.Read("commentEdge", Json.Object)?.Read("node", CommentOf);
        var discussion = o.Read("addDiscussionComment", Json.Object)?.Read("comment", CommentOf);
        return new(issue ?? discussion);
    }
}
