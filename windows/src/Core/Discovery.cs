namespace PullPing;

internal sealed record PRStamp(string Id, DateTimeOffset UpdatedAt, PRState State)
{
    internal bool InRequested { get; init; }
    internal bool InReviewed { get; init; }
    internal bool InIssues { get; init; }
    internal bool InPulls { get; init; }
    /// <summary>Its place in the watched search; null when that did not find it.</summary>
    internal int? WatchedRank { get; init; }
    internal bool OnlyWatched => WatchedRank is not null && !InIssues && !InPulls;
}

internal sealed record Discovered(string Login)
{
    internal ValueMap<string, PRStamp> Stamps { get; init; } = [];
    internal int Involved { get; init; }
    internal int Requested { get; init; }
    internal int Reviewed { get; init; }
    internal int Issues { get; init; }
    internal int Watched { get; init; }
    internal int WatchedPulls { get; init; }
    internal int Pages { get; init; }
}

internal sealed partial class GitHubClient
{
    internal const int MaxPages = 5;

    /// <param name="watched">The search for watched issues, `pulls` for watched pull requests; null = none.</param>
    internal async Task<Discovered> Discover(bool issues = true, string? watched = null, string? pulls = null)
    {
        if (!issues) watched = null;
        var searches = new List<string> { SearchQueries.Involved, SearchQueries.Requested, SearchQueries.Reviewed };
        if (issues) searches.Add(SearchQueries.Issues);
        if (watched is not null) searches.Add(watched);
        if (pulls is not null) searches.Add(pulls);

        var result = new Discovered("");
        var stamps = new Dictionary<string, PRStamp>(StringComparer.Ordinal);
        var pages = 0;
        foreach (var query in searches)
        {
            var first = await Run(GraphQL.Discover, DiscoverData.FromJson, Json.Object(("q", query)));
            result = result with { Login = first.Viewer.Name };
            var total = first.Search.IssueCount ?? 0;
            result = query switch
            {
                SearchQueries.Involved => result with { Involved = total },
                SearchQueries.Requested => result with { Requested = total },
                SearchQueries.Reviewed => result with { Reviewed = total },
                SearchQueries.Issues => result with { Issues = total },
                _ when query == pulls => result with { WatchedPulls = total },
                _ => result with { Watched = total },
            };

            var rank = 0;
            var page = first.Search;
            for (var count = 1; ; count++)
            {
                foreach (var node in page.Items)
                {
                    var stamp = stamps.GetValueOrDefault(node.Id) ?? new PRStamp(node.Id, node.UpdatedAt, PRState.Open);
                    var watchedRank = stamp.WatchedRank;
                    if (watchedRank is null && (query == watched || query == pulls)) watchedRank = rank++;
                    stamps[node.Id] = stamp with
                    {
                        InRequested = stamp.InRequested || query == SearchQueries.Requested,
                        InReviewed = stamp.InReviewed || query == SearchQueries.Reviewed,
                        InIssues = stamp.InIssues || query == SearchQueries.Issues,
                        InPulls = stamp.InPulls || query is SearchQueries.Involved or SearchQueries.Requested or SearchQueries.Reviewed,
                        WatchedRank = watchedRank,
                    };
                }
                pages++;
                if (!page.PageInfo.HasNextPage || count >= MaxPages || page.PageInfo.EndCursor is not { } cursor) break;
                var next = await Run(GraphQL.Page, PageData.FromJson, Json.Object(("q", query), ("after", cursor)));
                page = next.Search;
            }
        }
        return result with { Stamps = stamps.ToValueMap(x => x.Key, x => x.Value), Pages = pages };
    }

    /// <summary>Swift's `stamps(_:)`.</summary>
    internal async Task<(ValueList<PRStamp> Stamps, ValueList<string> Dropped)> StampsOf(IReadOnlyList<string> ids)
    {
        var stamps = new List<PRStamp>();
        var dropped = new List<string>();
        foreach (var batch in ids.Chunk(100))
        {
            var data = await Run(GraphQL.Stamps, x => NodesData<StampNode>.FromJson(x, StampNode.FromJson), Json.Object(("ids", Json.Array(batch))));
            foreach (var (id, node) in batch.Zip(data.Nodes))
            {
                if (node is null) dropped.Add(id);
                else stamps.Add(new(node.Id, node.UpdatedAt, RawValue.Parse<PRState>((node.State ?? node.IssueState)?.ToLowerInvariant()) ?? PRState.Open));
            }
        }
        return (stamps.ToValueList(), dropped.ToValueList());
    }
}
