using System.Security.Cryptography;
using System.Text;

namespace PullPing.Tests;

/// <summary>The stored secrets with Windows' own protection; the tests that need it do nothing elsewhere. The files alone: `ContractTests.TestSecretFiles`.</summary>
public sealed class SecretsTests : IDisposable
{
    private readonly TestFolder dir = new();
    public void Dispose() => dir.Dispose();

    /// <summary>Not a wrap: for what does not depend on one.</summary>
    private sealed class Plain : ISecretWrap
    {
        public string Protect(string plain) => plain;
        public string Unprotect(string stored) => stored;
    }

    [Theory]
    [InlineData("ghu_abcDEF0123456789")]
    [InlineData("סוד 🎉 é")]
    [InlineData(" with spaces\r\nand lines ")]
    public void TestASecretComesBackAsItWas(string value)
    {
        if (!OperatingSystem.IsWindows()) return;
        var secrets = new SecretFiles(dir["secrets"], new WindowsSecrets());
        foreach (var text in new[] { value, string.Concat(Enumerable.Repeat(value, 500)) })
        {
            Assert.True(secrets.Set("com.padina.pullping.test", text));
            Assert.Equal(text, new SecretFiles(dir["secrets"], new WindowsSecrets()).Get("com.padina.pullping.test"));
            var stored = File.ReadAllBytes(dir["secrets", "com.padina.pullping.test.bin"]);
            var plain = Encoding.UTF8.GetBytes(text);
            Assert.True(stored.AsSpan().IndexOf(plain) < 0 && Convert.FromBase64String(Encoding.ASCII.GetString(stored)).AsSpan().IndexOf(plain) < 0);
        }
    }

    /// <summary>Damaged, or wrapped by another user or PC (Windows answers the same): an error that says nothing of it, and the file stays.</summary>
    [Fact]
    public void TestASecretThatCannotBeUnwrapped()
    {
        if (!OperatingSystem.IsWindows()) return;
        var secrets = new SecretFiles(dir["secrets"], new WindowsSecrets());
        Assert.True(secrets.Set("good", "ghu_secret"));
        var good = Convert.FromBase64String(dir.Text("secrets", "good.bin"));
        var turned = (byte[])good.Clone();
        turned[^1] ^= 1;
        foreach (var stored in new[] { "", "ghu_secret", "no base 64!", Convert.ToBase64String(turned), Convert.ToBase64String(good[..^20]), Convert.ToBase64String("ghu_secret"u8) })
        {
            dir.Write(stored, "secrets", "bad.bin");
            var error = Assert.ThrowsAny<CryptographicException>(() => secrets.Get("bad"));
            Assert.DoesNotContain("ghu_secret", error.ToString(), StringComparison.Ordinal);
            Assert.Equal(stored, dir.Text("secrets", "bad.bin"));
        }
        Assert.True(secrets.Set("bad", "ghu_new"));  // signed in again
        Assert.Equal("ghu_new", secrets.Get("bad"));
    }

    /// <summary>The app and the command line share the files.</summary>
    [Fact]
    public async Task TestReadingWhileAnotherWrites()
    {
        ISecretWrap wrap = OperatingSystem.IsWindows() ? new WindowsSecrets() : new Plain();
        var secrets = new SecretFiles(dir["secrets"], wrap);
        var values = Enumerable.Range(0, 60).Select(i => $"ghu_{i}_{new string('x', 50 + i)}").ToHashSet();
        Assert.True(secrets.Set("t", values.First()));
        using var stop = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            var other = new SecretFiles(dir["secrets"], wrap);
            while (!stop.IsCancellationRequested) Assert.Contains(other.Get("t"), values);
        })).ToArray();
        foreach (var value in values) Assert.True(secrets.Set("t", value));
        stop.Cancel();
        await Task.WhenAll(readers);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../x")]
    [InlineData("..\\x")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:x")]
    [InlineData(".x")]
    [InlineData("a b")]
    [InlineData("a\n")]
    [InlineData("a\0")]
    [InlineData("א")]
    public void TestANameThatIsNone(string name)
    {
        var secrets = new SecretFiles(dir["secrets"], new Plain());
        Assert.Throws<ArgumentException>(() => secrets.Get(name));
        Assert.Throws<ArgumentException>(() => secrets.Set(name, "ghu_secret"));
        Assert.Throws<ArgumentException>(() => secrets.Set(name, ""));
        Assert.Empty(Directory.GetFileSystemEntries(dir.Path));
    }
}
