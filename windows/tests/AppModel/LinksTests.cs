namespace PullPing.Tests;

public sealed class LinksTests
{
    [Fact]
    public void TheFourForms()
    {
        Assert.Equal(new Link(LinkKind.Open), Links.Parse("pullping://open"));
        Assert.Equal(new Link(LinkKind.Open, "PR_kwDOA-b_c12"), Links.Parse("pullping://open?pr=PR_kwDOA-b_c12"));
        Assert.Equal(new Link(LinkKind.Refresh), Links.Parse("pullping://refresh"));
        Assert.Equal(new Link(LinkKind.Settings), Links.Parse("pullping://settings"));
    }

    [Fact]
    public void AsBrowsersWriteThem()
    {
        Assert.Equal(new Link(LinkKind.Open), Links.Parse("pullping://open/"));
        Assert.Equal(new Link(LinkKind.Open, "PR_1"), Links.Parse("pullping://open/?pr=PR_1"));
        Assert.Equal(new Link(LinkKind.Open, "MDExOlB1bGw="), Links.Parse("pullping://open?pr=MDExOlB1bGw%3D"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("open")]
    [InlineData("pullping:")]
    [InlineData("pullping://")]
    [InlineData("pullping:open")]
    [InlineData("PULLPING://open")]
    [InlineData("https://open")]
    [InlineData("pullping://run")]
    [InlineData("pullping://open//")]
    [InlineData("pullping://open/x")]
    [InlineData("pullping://open?")]
    [InlineData("pullping://open?pr=")]
    [InlineData("pullping://open?pr=a&pr=b")]
    [InlineData("pullping://open?pr=a&run=1")]
    [InlineData("pullping://open?x=1&pr=a")]
    [InlineData("pullping://open?pr=a b")]
    [InlineData("pullping://open?pr=a%20b")]
    [InlineData("pullping://open?pr=a%22")]
    [InlineData("pullping://open?pr=..\\x")]
    [InlineData("pullping://open?pr=a\n")]
    [InlineData("pullping://open?pr=é")]
    [InlineData("pullping://open#x")]
    [InlineData("pullping://user@open")]
    [InlineData("pullping://refresh?pr=a")]
    [InlineData("pullping://settings?")]
    [InlineData(" pullping://open")]
    [InlineData("pullping://open ")]
    [InlineData("--settings")]
    public void NothingElse(string text) => Assert.Null(Links.Parse(text));

    [Fact]
    public void ALongOneIsNoLink()
    {
        Assert.NotNull(Links.Parse("pullping://open?pr=" + new string('a', 200)));
        Assert.Null(Links.Parse("pullping://open?pr=" + new string('a', 201)));
        Assert.Null(Links.Parse("pullping://open?pr=" + new string('a', 1_000_000)));
    }

    [Fact]
    public void OneArgumentOnly()
    {
        Assert.Equal(new Link(LinkKind.Refresh), Links.Of(["pullping://refresh"]));
        Assert.Null(Links.Of([]));
        Assert.Null(Links.Of(["pullping://refresh", "--quit"]));
        Assert.Null(Links.Of(["--quit", "pullping://refresh"]));
    }
}
