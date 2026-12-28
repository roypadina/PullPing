using System.Globalization;

namespace PullPing.Tests;

public sealed class TrayLookTests
{
    [Fact]
    public void ErrorThenCountThenDotThenGlyph()
    {
        Assert.Equal(new TrayLook(TrayShape.Error), TrayLook.Of(3, true, error: true, offline: false));
        Assert.Equal(new TrayLook(TrayShape.Count, 3), TrayLook.Of(3, true, false, false));
        Assert.Equal(new TrayLook(TrayShape.GlyphWithDot), TrayLook.Of(0, true, false, false));
        Assert.Equal(new TrayLook(TrayShape.GlyphWithDot), TrayLook.Of(null, true, false, false));
        Assert.Equal(new TrayLook(TrayShape.Glyph), TrayLook.Of(0, false, false, false));
    }

    [Fact]
    public void OfflineDimsEveryShape()
    {
        Assert.Equal(new TrayLook(TrayShape.Error, 0, true), TrayLook.Of(3, true, true, true));
        Assert.Equal(new TrayLook(TrayShape.Count, 3, true), TrayLook.Of(3, false, false, true));
        Assert.Equal(new TrayLook(TrayShape.Glyph, 0, true), TrayLook.Of(null, false, false, true));
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(99, 99)]
    [InlineData(100, 99)]
    [InlineData(5000, 99)]
    public void TheIconStopsAt99(int needs, int shown) => Assert.Equal(shown, TrayLook.Of(needs, false, false, false).Number);

    [Fact]
    public void TheWords()
    {
        Assert.Equal("PullPing", Tip());
        Assert.Equal("PullPing, account error", Tip(needs: 3, error: true, offline: true));
        Assert.Equal("PullPing, offline", Tip(needs: 3, newCount: 2, offline: true));
        Assert.Equal("PullPing, 3 need attention", Tip(needs: 3));
        Assert.Equal("PullPing, 99 need attention", Tip(needs: 99));
        Assert.Equal("PullPing, 99+ need attention", Tip(needs: 100));
        Assert.Equal("PullPing, 2 to review · 1 to merge, 4 new", Tip(needs: 3, breakdown: "2 to review · 1 to merge", newCount: 4));
        Assert.Equal("PullPing, 4 new", Tip(needs: 0, breakdown: "", newCount: 4));
    }

    [Fact]
    public void PausedSaysUntilWhen()
    {
        var until = new DateTimeOffset(2026, 3, 4, 15, 30, 0, TimeSpan.Zero);
        Assert.Equal($"PullPing, 1 new, notifications paused until {until.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)}", Tip(newCount: 1, paused: until));
    }

    [Fact]
    public void NeverLongerThanWindowsShows()
    {
        Assert.Equal(127, Tip(breakdown: new string('a', 117)).Length);
        Assert.DoesNotContain("…", Tip(breakdown: new string('a', 117)));
        var cut = Tip(breakdown: new string('a', 118));
        Assert.Equal(127, cut.Length);
        Assert.EndsWith("a…", cut);
        // Never half a character.
        var half = Tip(breakdown: new string('a', 115) + "🎉🎉");
        Assert.Equal("PullPing, " + new string('a', 115) + "…", half);
    }

    private static string Tip(int? needs = null, string? breakdown = null, int newCount = 0, bool error = false, bool offline = false, DateTimeOffset? paused = null) =>
        TrayLook.Tip(needs, breakdown, newCount, error, offline, paused);
}
