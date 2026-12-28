using System.Windows.Media.Imaging;

namespace PullPing.App;

internal static class AppIcon
{
    /// <summary>The app's picture, 256 pixels.</summary>
    internal static BitmapSource Picture()
    {
        using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("icon.png")!;
        var picture = BitmapFrame.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        picture.Freeze();
        return picture;
    }
}
