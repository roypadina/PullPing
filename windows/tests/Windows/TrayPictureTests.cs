using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PullPing.App;

namespace PullPing.Tests;

public sealed class TrayPictureTests
{
    private static readonly int[] Sizes = [16, 20, 24, 32];  // 100, 125, 150, 200%
    private static readonly (string Name, TrayLook Look)[] States =
    [
        ("glyph", TrayLook.Of(null, false, false, false)), ("dot", TrayLook.Of(0, true, false, false)),
        ("1", TrayLook.Of(1, false, false, false)), ("8", TrayLook.Of(8, false, false, false)),
        ("12", TrayLook.Of(12, false, false, false)), ("99", TrayLook.Of(250, false, false, false)),
        ("error", TrayLook.Of(3, false, true, false)),
        ("offline", TrayLook.Of(null, false, false, true)), ("offline-12", TrayLook.Of(12, false, false, true)),
    ];

    [Fact]
    public void EveryStateFillsItsIconAndStaysInside() => PlatformTests.OnAppThread(_ =>
    {
        foreach (var size in Sizes)
            foreach (var (name, look) in States)
            {
                var alpha = Alpha(TrayPicture.Picture(look, size, Colors.White));
                var rows = Enumerable.Range(0, size).Where(y => Enumerable.Range(0, size).Any(x => alpha[y * size + x] > 40)).ToList();
                var columns = Enumerable.Range(0, size).Where(x => Enumerable.Range(0, size).Any(y => alpha[y * size + x] > 40)).ToList();
                Assert.True(rows.Count >= size * 0.55, $"{name} at {size}: {rows.Count} rows");
                Assert.True(columns.Count >= size * (name == "1" ? 0.25 : 0.4), $"{name} at {size}: {columns.Count} columns");
                Assert.InRange(alpha.Max(), look.Dimmed ? 100 : 230, look.Dimmed ? 140 : 255);
                // Nothing is cut off: a full pixel in a corner would be.
                Assert.All(new[] { 0, size - 1, size * (size - 1), size * size - 1 }, i => Assert.True(alpha[i] < 128));
            }
    });

    [Fact]
    public void TheStatesDiffer() => PlatformTests.OnAppThread(_ =>
    {
        foreach (var size in Sizes)
            Assert.Equal(States.Length, States.Select(s => Convert.ToHexString(Alpha(TrayPicture.Picture(s.Look, size, Colors.White)))).Distinct().Count());
    });

    [Fact]
    public void TheIconHasTheSizeAndTheColour() => PlatformTests.OnAppThread(_ =>
    {
        foreach (var size in Sizes)
        {
            using var icon = TrayPicture.Make(States[5].Look, size, TrayPicture.InkOn(lightTaskbar: true));
            Assert.Equal((size, size), (icon.Width, icon.Height));
            using var picture = icon.ToBitmap();
            var inks = Enumerable.Range(0, size * size).Select(i => picture.GetPixel(i % size, i / size)).Where(p => p.A > 250).ToList();
            Assert.NotEmpty(inks);
            Assert.All(inks, p => Assert.InRange(p.R, 0x18, 0x1C));
        }
    });

    [Fact]
    public void ItRedrawsOnlyWhatChangedAndLeavesNoHandles() => PlatformTests.OnAppThread(run =>
    {
        using var picture = new TrayPicture(States[0].Look);
        var changes = 0;
        picture.Changed += () => { changes++; Assert.NotEqual(0, picture.Icon.Handle); };
        picture.Show(States[0].Look);
        Assert.Equal(0, changes);
        for (var i = 1; i <= 20; i++) picture.Show(TrayLook.Of(i, false, false, false));
        run();
        var (pictures, icons) = Handles();
        for (var i = 0; i < 400; i++) picture.Show(TrayLook.Of(i % 90 + 1, false, false, false));
        Assert.Equal(420, changes);
        // Icons go at once. WPF's own drawing surfaces go with the garbage collector.
        Assert.InRange(Handles().Icons - icons, -20, 20);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        run();
        Assert.InRange(Handles().Pictures - pictures, -500, 50);
    });

    /// <summary>One sheet per taskbar: a row per size, a column per state, each icon as it is and four times as large.</summary>
    [Fact]
    public void Pictures()
    {
        var folder = Environment.GetEnvironmentVariable("PULLPING_PICTURES");
        if (string.IsNullOrEmpty(folder)) return;
        PlatformTests.OnAppThread(_ =>
        {
            Directory.CreateDirectory(folder);
            foreach (var light in new[] { false, true })
            {
                using var file = File.Create(Path.Combine(folder, $"tray-{(light ? "light" : "dark")}.png"));
                Sheet(light).Save(file);
            }
        });
    }

    private static PngBitmapEncoder Sheet(bool light)
    {
        const int cell = 180;
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
        using (var draw = visual.RenderOpen())
        {
            draw.DrawRectangle(new SolidColorBrush(light ? Color.FromRgb(0xEE, 0xF3, 0xFA) : Color.FromRgb(0x1C, 0x1C, 0x1C)), null, new Rect(0, 0, cell * States.Length, cell * Sizes.Length));
            for (var row = 0; row < Sizes.Length; row++)
                for (var column = 0; column < States.Length; column++)
                {
                    var size = Sizes[row];
                    var icon = TrayPicture.Picture(States[column].Look, size, TrayPicture.InkOn(light));
                    draw.DrawImage(icon, new Rect(column * cell + 4, row * cell + 4, size, size));
                    draw.DrawImage(icon, new Rect(column * cell + 44, row * cell + 24, size * 4, size * 4));
                }
        }
        var sheet = new RenderTargetBitmap(cell * States.Length, cell * Sizes.Length, 96, 96, PixelFormats.Pbgra32);
        sheet.Render(visual);
        var png = new PngBitmapEncoder();
        png.Frames.Add(BitmapFrame.Create(sheet));
        return png;
    }

    private static byte[] Alpha(BitmapSource picture)
    {
        var pixels = new byte[picture.PixelWidth * picture.PixelHeight * 4];
        picture.CopyPixels(pixels, picture.PixelWidth * 4, 0);
        return [.. pixels.Where((_, i) => i % 4 == 3)];
    }

    /// <summary>What this program holds: GDI objects, and USER objects, which icons are.</summary>
    private static (int Pictures, int Icons) Handles()
    {
        using var me = Process.GetCurrentProcess();
        return (GetGuiResources(me.Handle, 0), GetGuiResources(me.Handle, 1));
    }

    [DllImport("user32.dll")]
    private static extern int GetGuiResources(nint process, int kind);
}
