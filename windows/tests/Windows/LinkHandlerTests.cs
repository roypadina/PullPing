using Microsoft.Win32;
using PullPing.App;

namespace PullPing.Tests;

/// <summary>In a key of its own: the user's links are never touched.</summary>
public sealed class LinkHandlerTests : IDisposable
{
    private const string Exe = @"C:\Users\me\App Data\PullPing\PullPingApp.exe", Command = @"Software\Classes\pullping\shell\open\command";
    private readonly string name = $@"Software\PullPing-test-{Guid.NewGuid():N}";
    private readonly RegistryKey root;

    public LinkHandlerTests() => root = Registry.CurrentUser.CreateSubKey(name);

    public void Dispose()
    {
        root.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
    }

    private string? Value(string key, string value = "") { using var k = root.OpenSubKey(key); return k?.GetValue(value) as string; }

    [Fact]
    public void RegisteredWithTheLinkAsOneArgument()
    {
        LinkHandler.Register(Exe, root);
        LinkHandler.Register(Exe, root);
        Assert.Equal($"\"{Exe}\" \"%1\"", Value(Command));
        Assert.Equal("", Value(@"Software\Classes\pullping", "URL Protocol"));
        Assert.Equal("URL:PullPing", Value(@"Software\Classes\pullping"));
        // What Windows starts when a web page puts a quote into the link: more arguments, so no link.
        Assert.Null(Links.Of([.. CommandLine.Split(Value(Command)!.Replace("%1", "pullping://open\" --quit \"")).Skip(1)]));
        Assert.Equal(new Link(LinkKind.Refresh), Links.Of([.. CommandLine.Split(Value(Command)!.Replace("%1", "pullping://refresh")).Skip(1)]));
    }

    [Fact]
    public void OnlyOursIsRemoved()
    {
        LinkHandler.Unregister(Exe, root);  // nothing there
        LinkHandler.Register(@"D:\other\PullPingApp.exe", root);
        LinkHandler.Unregister(Exe, root);
        Assert.NotNull(Value(Command));
        LinkHandler.Register(Exe, root);
        LinkHandler.Unregister(Exe.ToUpperInvariant(), root);
        Assert.Null(Value(@"Software\Classes\pullping"));
        using var classes = root.OpenSubKey(@"Software\Classes");
        Assert.NotNull(classes);
    }
}
