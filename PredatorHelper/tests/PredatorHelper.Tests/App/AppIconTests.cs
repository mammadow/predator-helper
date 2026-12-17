using System.Globalization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Tests.App;

/// <summary>
/// The app icon (Assets/PredatorHelper.ico, built from art/app-icon.jpg by art/make-icons.py) and the
/// tray icon drawn by <see cref="TrayIconRenderer"/>.
/// </summary>
public sealed class AppIconTests
{
    // The sizes Windows asks an app icon for, from 100% to 300% scaling and Explorer's large views.
    private static readonly int[] IcoSizes = [16, 20, 24, 32, 40, 48, 64, 256];

    public static TheoryData<int> Sizes
    {
        get
        {
            var sizes = new TheoryData<int>();
            foreach (int size in IcoSizes)
            {
                sizes.Add(size);
            }

            return sizes;
        }
    }

    [Fact]
    public void AppIcon_HasEveryWindowsSize()
    {
        Assert.Equal(IcoSizes, LoadIcoFrames().Keys.Order());
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void AppIcon_EveryFrameIsACyanFanOnADarkRoundedTile(int size)
    {
        uint[] pixels = LoadIcoFrames()[size];

        // Rounded tile: the corners are (almost) transparent and the middle, the fan's hub, is opaque cyan.
        foreach (int corner in new[] { 0, size - 1, (size - 1) * size, (size * size) - 1 })
        {
            Assert.True(pixels[corner] >> 24 < 0x40, $"corner pixel {corner} at {size} px is 0x{pixels[corner]:X8}");
        }

        uint middle = pixels[((size / 2) * size) + (size / 2)];
        Assert.Equal(0xFFu, middle >> 24);
        Assert.True(IsCyan(middle), $"middle pixel at {size} px is 0x{middle:X8}");

        // The fan (and from 24 px its ring) is cyan; the rest of the tile is dark.
        int cyan = pixels.Count(IsCyan);
        int dark = pixels.Count(p => p >> 24 == 0xFF && ((p >> 16) & 0xFF) < 0x30 && ((p >> 8) & 0xFF) < 0x30 && (p & 0xFF) < 0x40);
        Assert.InRange(cyan, size * size / 10, size * size / 2);
        Assert.True(dark >= size * size / 4, $"{dark} dark pixels at {size} px");
    }

    [Fact]
    public void TrayIconRenderer_RejectsAnEmptySize()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TrayIconRenderer.Render(0, 0xFFFFFFFF));
    }

    [Fact]
    public void ModeToTrayIconConverter_GivesOneCachedImagePerMode()
    {
        var converter = new ModeToTrayIconConverter();
        object Convert(object? mode) => converter.Convert(mode, typeof(ImageSource), null, CultureInfo.InvariantCulture);

        BitmapSource balanced = Assert.IsAssignableFrom<BitmapSource>(Convert(ThermalMode.Balanced));
        Assert.True(balanced.IsFrozen);
        Assert.Equal(ModeToTrayIconConverter.RenderSize, balanced.PixelWidth);
        Assert.Same(balanced, Convert(ThermalMode.Balanced));
        Assert.NotSame(balanced, Convert(ThermalMode.Turbo));

        // Anything that isn't a mode shows Balanced, like the tray icon at startup.
        Assert.Same(balanced, Convert(null));

        // The image is the tray icon itself.
        var pixels = new uint[balanced.PixelWidth * balanced.PixelHeight];
        balanced.CopyPixels(pixels, balanced.PixelWidth * 4, 0);
        Assert.Equal(TrayIconRenderer.Render(ModeToTrayIconConverter.RenderSize, ModeVisuals.GetArgb(ThermalMode.Balanced)), pixels);
    }

    private static bool IsCyan(uint p) =>
        p >> 24 == 0xFF && (p & 0xFF) > ((p >> 16) & 0xFF) + 0x50 && ((p >> 8) & 0xFF) > ((p >> 16) & 0xFF) + 0x40;

    // The test project copies Assets/PredatorHelper.ico next to the tests.
    private static Dictionary<int, uint[]> LoadIcoFrames()
    {
        using FileStream stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "PredatorHelper.ico"));
        BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);

        var frames = new Dictionary<int, uint[]>();
        foreach (BitmapFrame frame in decoder.Frames)
        {
            int size = frame.PixelWidth;
            Assert.Equal(size, frame.PixelHeight);
            var pixels = new uint[size * size];
            new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, size * 4, 0);
            frames.Add(size, pixels);
        }

        return frames;
    }
}
