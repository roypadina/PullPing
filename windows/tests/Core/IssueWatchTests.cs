using static PullPing.TestSupport;

namespace PullPing.Tests;

// Issues in my repositories: the Other Repositories field, the search, the patterns and when watching began.
public sealed class IssueWatchTests
{
    [Fact]
    public void TestParse()
    {
        var parsed = IssueWatch.Parse("Octo-Org/widgets, octo-org/*  foo\nocto-org/WIDGETS,,bad/name/x  */x a/* ");
        Assert.Equal(["octo-org/widgets", "octo-org/*", "a/*"], parsed.Patterns);
        Assert.Equal(["foo", "bad/name/x", "*/x"], parsed.Rejected);
        Assert.Equal([], IssueWatch.Parse(" ").Patterns);
        var many = string.Join(" ", Enumerable.Range(1, 21).Select(x => $"octo-org/repo{x}"));
        var capped = IssueWatch.Parse(many);
        Assert.Equal(IssueWatch.MaxRepos, capped.Patterns.Count);
        Assert.Equal(["octo-org/repo21"], capped.Rejected);
    }

    [Fact]
    public void TestQuery()
    {
        Assert.Equal("is:issue is:open archived:false sort:created-desc user:@me", IssueWatch.Query(owned: true, extra: []));
        Assert.Equal("is:issue is:open archived:false sort:created-desc repo:octo-org/widgets user:octo-org", IssueWatch.Query(owned: false, extra: ["octo-org/widgets", "octo-org/*"]));
        Assert.Equal("is:issue is:open archived:false sort:created-desc user:@me repo:octo-org/widgets user:octo-org", IssueWatch.Query(owned: true, extra: ["octo-org/widgets", "octo-org/*"]));
        Assert.Null(IssueWatch.Query(owned: false, extra: []));
    }

    [Fact]
    public void TestPatternsMatchesAndSince()
    {
        Assert.Equal(["dana/*", "octo-org/*"], IssueWatch.Patterns(login: "Dana", owned: true, extra: ["octo-org/*", "dana/*"]));
        Assert.Equal(["octo-org/widgets"], IssueWatch.Patterns(login: "dana", owned: false, extra: ["octo-org/widgets"]));
        ValueList<string> patterns = ["dana/*", "octo-org/widgets", "octo-org/*"];
        Assert.True(IssueWatch.Matches("Dana/App", patterns));
        Assert.True(IssueWatch.Matches("octo-org/gadgets", patterns));
        Assert.False(IssueWatch.Matches("octo-org-evil/widgets", patterns));
        Assert.False(IssueWatch.Matches("alice/app", []));
        var since = ValueMap.Of<string, DateTimeOffset>(("octo-org/*", T0.Plus(-60)), ("octo-org/widgets", T0.Plus(-3600)));
        Assert.Equal(T0.Plus(-3600), IssueWatch.Since("octo-org/widgets", patterns: patterns, since: since, now: T0));  // the earliest
        Assert.Equal(T0.Plus(-60), IssueWatch.Since("octo-org/gadgets", patterns: patterns, since: since, now: T0));
        Assert.Equal(T0, IssueWatch.Since("dana/app", patterns: patterns, since: since, now: T0));  // a pattern not polled yet: now
        Assert.Null(IssueWatch.Since("alice/app", patterns: patterns, since: since, now: T0));
    }

    // Excluded Repositories
    [Fact]
    public void TestParseWithoutWildcards()
    {
        var parsed = IssueWatch.Parse("octo-org/*, Octo-Org/Legacy foo", wildcards: false);
        Assert.Equal(["octo-org/legacy"], parsed.Patterns);
        Assert.Equal(["octo-org/*", "foo"], parsed.Rejected);
        var capped = IssueWatch.Parse(string.Join(" ", Enumerable.Range(1, 21).Select(x => $"octo-org/repo{x}")), wildcards: false);
        Assert.Equal(IssueWatch.MaxRepos, capped.Patterns.Count);
        Assert.Equal(["octo-org/repo21"], capped.Rejected);
    }

    [Fact]
    public void TestQueryWithExcluded()
    {
        var queryBase = "is:issue is:open archived:false sort:created-desc";
        Assert.Equal($"{queryBase} user:@me user:octo-org -repo:octo-org/legacy -repo:alice/dotfiles", IssueWatch.Query(owned: true, extra: ["octo-org/*"], excluded: ["octo-org/legacy", "alice/dotfiles"]));
        Assert.Equal($"{queryBase} repo:octo-org/widgets -repo:octo-org/legacy", IssueWatch.Query(owned: false, extra: ["octo-org/widgets", "Octo-Org/Legacy"], excluded: ["octo-org/legacy"]));  // an entry in both lists: no repo: for it
        // repo:X -repo:X cancels the scope and searches all of GitHub: never sent.
        Assert.Null(IssueWatch.Query(owned: false, extra: ["octo-org/legacy"], excluded: ["octo-org/legacy"]));
        Assert.True(IssueWatch.Query(owned: false, extra: [], excluded: ["octo-org/legacy"]) is null, "negatives alone: no search");
        Assert.Equal(IssueWatch.Query(owned: true, extra: []), IssueWatch.Query(owned: true, extra: [], excluded: []));
        Assert.Equal($"{queryBase} user:@me repo:octo-org/widgets", IssueWatch.Query(owned: true, extra: ["octo-org/widgets"], excluded: []));
    }

    [Fact]
    public void TestMatchesAndSinceSkipExcluded()
    {
        ValueList<string> patterns = ["dana/*", "octo-org/*"];
        var since = ValueMap.Of<string, DateTimeOffset>(("octo-org/*", T0.Plus(-60)));
        Assert.False(IssueWatch.Matches("Octo-Org/Legacy", patterns, excluded: ["octo-org/legacy"]));
        Assert.True(IssueWatch.Matches("octo-org/widgets", patterns, excluded: ["octo-org/legacy"]));
        Assert.Null(IssueWatch.Since("OCTO-ORG/legacy", patterns: patterns, since: since, excluded: ["octo-org/legacy"], now: T0));
        Assert.Equal(T0.Plus(-60), IssueWatch.Since("octo-org/widgets", patterns: patterns, since: since, excluded: ["octo-org/legacy"], now: T0));
    }
}
