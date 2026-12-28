namespace PullPing.Tests;

public sealed class SearchQueriesTests
{
    [Fact]
    public void TestQueryStrings()
    {
        Assert.Equal("is:pr is:open archived:false involves:@me", SearchQueries.Involved);
        Assert.Equal("is:pr is:open archived:false review-requested:@me", SearchQueries.Requested);
        Assert.Equal("is:pr is:open archived:false reviewed-by:@me", SearchQueries.Reviewed);
        Assert.Equal("is:issue is:open archived:false involves:@me", SearchQueries.Issues);
    }
}
