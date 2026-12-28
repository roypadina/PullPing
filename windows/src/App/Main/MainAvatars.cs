using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PadinaDesign;

namespace PullPing.App;

internal sealed class MainAvatars(IHttp http, Action changed)
{
    private readonly Dictionary<string, ImageSource?> pictures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ImageSource> initials = new(StringComparer.Ordinal);

    internal void ThemeChanged() => initials.Clear();

    /// <summary>Pictures that did not come are asked for once more.</summary>
    internal void Retry()
    {
        foreach (var missing in pictures.Where(one => one.Value is null).Select(one => one.Key).ToArray()) pictures.Remove(missing);
    }

    internal ImageSource Get(string name, string? login, Url? address, bool load)
    {
        if (address is not null && login is { Length: > 0 } && Allowed(address))
        {
            if (!pictures.TryGetValue(address.Text, out var picture) && load)
            {
                pictures.Add(address.Text, null);
                _ = Load(address, login);
            }
            if (picture is not null) return picture;
        }

        if (initials.TryGetValue(name, out var fallback)) return fallback;
        var words = name.TrimStart('@').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var letters = string.Concat(words.Take(2).Select(word => Text.Prefix(word, 1)));
        if (letters.Length == 0) letters = "?";
        var sign = new PDSign(PDRole.Quiet, new PDIcon(letters.ToUpperInvariant(), Letters: true), 16);
        sign.Measure(new Size(16, 16));
        sign.Arrange(new Rect(0, 0, 16, 16));
        var pixels = new RenderTargetBitmap(32, 32, 192, 192, PixelFormats.Pbgra32);
        pixels.Render(sign);
        pixels.Freeze();
        return initials[name] = pixels;
    }

    private static bool Allowed(Url address) => Uri.TryCreate(address.Text, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.Host == "avatars.githubusercontent.com" &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0;

    private async Task Load(Url address, string login)
    {
        try
        {
            // GitHub serves the profile picture here. The account's URL identifies the cached image.
            var route = GitHubServer.Web($"/{Uri.EscapeDataString(login)}.png?size=32");
            var reply = await http.Send(new("GET", route, [], TimeLimit: 15));
            if (!reply.IsOk) return;
            var picture = await Task.Run(() => Decode(reply.Body));
            pictures[address.Text] = Circle(picture);
        }
        catch (Exception error) when (error is OfflineException or HttpRequestException or IOException or NotSupportedException or
            ArgumentException or FormatException or System.Runtime.InteropServices.COMException)
        {
            return;
        }

        changed();
    }

    private static BitmapImage Decode(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var picture = new BitmapImage();
        picture.BeginInit();
        picture.StreamSource = stream;
        picture.CacheOption = BitmapCacheOption.OnLoad;
        picture.DecodePixelWidth = 32;
        picture.EndInit();
        picture.Freeze();
        return picture;
    }

    private static BitmapSource Circle(BitmapSource picture)
    {
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen())
        {
            var circle = new EllipseGeometry(new Point(16, 16), 16, 16);
            var brush = new ImageBrush(picture) { Stretch = Stretch.UniformToFill };
            drawing.DrawGeometry(brush, null, circle);
        }
        var bitmap = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
