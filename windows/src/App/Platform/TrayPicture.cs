using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using Icon = System.Drawing.Icon;

namespace PullPing.App;

/// <summary>
/// Draws a <see cref="TrayLook"/> as the tray's icon: one colour that reads on the taskbar, at the size the tray's screen asks
/// for, and again when either changes. Give <see cref="Icon"/> to the tray now and on every <see cref="Changed"/>; dispose the
/// tray first. Only on the app's thread.
/// </summary>
internal sealed class TrayPicture : IDisposable
{
    private readonly Dispatcher app = Dispatcher.CurrentDispatcher;
    private (TrayLook Look, int Size, Color Ink) drawn;

    internal TrayPicture(TrayLook look)
    {
        drawn = (look, Screens.TrayIconSize(), Ink());
        Icon = Make(drawn.Look, drawn.Size, drawn.Ink);
        SystemEvents.UserPreferenceChanged += PreferenceChanged;
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
    }

    internal Icon Icon { get; private set; }

    /// <summary>The icon before is destroyed when this returns.</summary>
    internal event Action? Changed;

    /// <summary>Also looks at the taskbar again. Costs nothing when all is as before.</summary>
    internal void Show(TrayLook look)
    {
        var now = (look, Screens.TrayIconSize(), Ink());
        if (now == drawn) return;
        var old = Icon;
        (drawn, Icon) = (now, Make(now.look, now.Item2, now.Item3));
        Changed?.Invoke();
        old.Dispose();
    }

    public void Dispose()
    {
        SystemEvents.UserPreferenceChanged -= PreferenceChanged;
        SystemEvents.DisplaySettingsChanged -= DisplayChanged;
        Icon.Dispose();
    }

    private void PreferenceChanged(object sender, UserPreferenceChangedEventArgs e) => Again();
    private void DisplayChanged(object? sender, EventArgs e) => Again();
    private void Again() => app.BeginInvoke(() => Show(drawn.Look));

    /// <summary>The taskbar has a light and dark of its own, apart from the apps'.</summary>
    private static Color Ink()
    {
        if (SystemParameters.HighContrast) return SystemColors.WindowTextColor;
        var light = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", null);
        // Never set: Windows 11 came with a light taskbar, Windows 10 with a dark one.
        return InkOn(lightTaskbar: light is int value ? value != 0 : Environment.OSVersion.Version.Build >= 22000);
    }

    internal static Color InkOn(bool lightTaskbar) => lightTaskbar ? Color.FromRgb(0x1A, 0x1A, 0x1A) : Colors.White;

    /// <summary>Destroyed by its Dispose.</summary>
    internal static Icon Make(TrayLook look, int size, Color ink)
    {
        using var png = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Picture(look, size, ink)));
        encoder.Save(png);
        // An .ico file with one picture. The way over Bitmap.GetHicon would leave a handle to destroy by hand.
        using var ico = new MemoryStream();
        using var to = new BinaryWriter(ico);
        foreach (var part in new ushort[] { 0, 1, 1 }) to.Write(part);  // reserved, "icon", how many
        to.Write((byte)size);
        to.Write((byte)size);
        to.Write((ushort)0);
        foreach (var part in new ushort[] { 1, 32 }) to.Write(part);    // planes, bits per pixel
        to.Write((int)png.Length);
        to.Write(22);                                                   // where the picture starts
        to.Write(png.ToArray());
        ico.Position = 0;
        return new Icon(ico, size, size);
    }

    internal static BitmapSource Picture(TrayLook look, int size, Color ink)
    {
        var brush = new SolidColorBrush(ink);
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            if (look.Dimmed) draw.PushOpacity(0.5);
            if (look.Shape == TrayShape.Count) Number(draw, look.Number, size, brush);
            else
            {
                draw.PushTransform(new ScaleTransform(size / 18.0, size / 18.0));
                var pen = new Pen(brush, 1.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
                if (look.Shape == TrayShape.Error)
                {
                    draw.DrawGeometry(null, pen, Geometry.Parse("M9,2 L16.6,15.4 H1.4 Z M9,7 V10.4"));
                    draw.DrawEllipse(brush, null, new Point(9, 12.9), 1, 1);
                }
                else
                {
                    // Assets/icons/menubar.svg, 18 by 18.
                    foreach (var at in new[] { new Point(4, 4), new Point(4, 14), new Point(11.5, 14) }) draw.DrawEllipse(null, pen, at, 1.9, 1.9);
                    draw.DrawGeometry(null, pen, Geometry.Parse("M4,5.9 V12.1 M11.5,12.1 V8.5 Q11.5,4 7.9,4 M9.4,2.4 L7.9,4 L9.4,5.6"));
                    if (look.Shape == TrayShape.GlyphWithDot) draw.DrawEllipse(brush, null, new Point(14.8, 3.4), 2.7, 2.7);
                }
            }
        }
        var picture = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        picture.Render(visual);
        picture.Freeze();
        return picture;
    }

    /// <summary>As large as fits, on whole pixels, or the digits blur at 16 by 16.</summary>
    private static void Number(DrawingContext draw, int number, int size, Brush brush)
    {
        var face = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        Geometry Shape(string digits) => new FormattedText(digits, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, face, 100, brush, 1).BuildGeometry(new Point());
        var text = number.ToString(CultureInfo.InvariantCulture);
        // Every number of as many digits has the same height, whatever its own width.
        var widest = Shape(new string('0', text.Length)).Bounds;
        var height = Math.Floor(Math.Min(size * 0.8, widest.Height * size / widest.Width));
        var scale = height / widest.Height;
        var shape = Shape(text);
        var bounds = shape.Bounds;
        var top = Math.Floor((size - height) / 2);
        shape = shape.Clone();
        shape.Transform = new MatrixTransform(scale, 0, 0, scale, size / 2.0 - (bounds.Left + bounds.Width / 2) * scale, top - widest.Top * scale);
        draw.DrawGeometry(brush, null, shape);
    }
}
