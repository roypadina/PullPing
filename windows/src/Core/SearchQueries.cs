namespace PullPing;

/// <summary>
/// `involves` = author OR assignee OR mentions OR commenter; `review-requested` includes team requests;
/// `reviewed-by` covers reviews without comments.
/// </summary>
internal static class SearchQueries
{
    internal const string Involved = "is:pr is:open archived:false involves:@me";
    internal const string Requested = "is:pr is:open archived:false review-requested:@me";
    internal const string Reviewed = "is:pr is:open archived:false reviewed-by:@me";
    internal const string Issues = "is:issue is:open archived:false involves:@me";
}
