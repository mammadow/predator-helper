using System.Globalization;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PredatorHelper.App.Infrastructure;
using PredatorHelper.Core.Hardware;

namespace PredatorHelper.Tests.App;

/// <summary>The app icon drawn by <see cref="AppIconRenderer"/> and the PredatorHelper.ico generated from it.</summary>
public sealed class AppIconTests
{
    public static TheoryData<int> Sizes
    {
        get
        {
            var sizes = new TheoryData<int>();
            foreach (int size in AppIconRenderer.IcoSizes)
            {
                sizes.Add(size);
            }

            return sizes;
        }
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void AppIcon_DrawsCyanFanOnDarkRoundedTile(int size)
    {
        uint[] pixels = AppIconRenderer.RenderAppIcon(size);
        Assert.Equal(size * size, pixels.Length);

        // Rounded tile: the corners are (almost) transparent and the middle is opaque.
        foreach (int corner in new[] { 0, size - 1, (size - 1) * size, (size * size) - 1 })
        {
            Assert.True(pixels[corner] >> 24 < 0x40, $"corner pixel {corner} at {size} px is 0x{pixels[corner]:X8}");
        }

        Assert.Equal(0xFFu, pixels[((size / 2) * size) + (size / 2)] >> 24);

        // The fan and its ring are in the app's cyan accent; the rest of the tile is dark. Small sizes have
        // strokes under two pixels wide, so mostly-cyan anti-aliased pixels count as cyan too.
        Assert.Contains(AppIconRenderer.AccentArgb, pixels);
        int cyan = pixels.Count(p => p >> 24 == 0xFF && (p & 0xFF) > ((p >> 16) & 0xFF) + 0x50 && ((p >> 8) & 0xFF) > ((p >> 16) & 0xFF) + 0x40);
        int dark = pixels.Count(p => p >> 24 == 0xFF && ((p >> 16) & 0xFF) < 0x30 && ((p >> 8) & 0xFF) < 0x30 && (p & 0xFF) < 0x40);
        Assert.InRange(cyan, size * size / 10, size * size / 2);
        Assert.True(dark >= size * size / 4, $"{dark} dark pixels at {size} px");
    }

    [Fact]
    public void AppIcon_IcoMatchesRenderer()
    {
        // The test project copies Assets/PredatorHelper.ico next to the tests. When this fails after a change
        // to AppIconRenderer, run Assets/make-icon.ps1 to regenerate the icon.
        using FileStream stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "PredatorHelper.ico"));
        BitmapDecoder decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);

        Assert.Equal(AppIconRenderer.IcoSizes.Order(), decoder.Frames.Select(frame => frame.PixelWidth).Order());
        foreach (BitmapFrame frame in decoder.Frames)
        {
            int size = frame.PixelWidth;
            Assert.Equal(size, frame.PixelHeight);

            var actual = new uint[size * size];
            new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0).CopyPixels(actual, size * 4, 0);
            uint[] expected = AppIconRenderer.RenderAppIcon(size);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.True(
                    IsSamePixel(expected[i], actual[i]),
                    $"{size} px frame, pixel {i}: expected 0x{expected[i]:X8}, ico has 0x{actual[i]:X8}. Run Assets/make-icon.ps1.");
            }
        }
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
        Assert.Equal(AppIconRenderer.RenderTrayIcon(ModeToTrayIconConverter.RenderSize, ModeVisuals.GetArgb(ThermalMode.Balanced)), pixels);
    }

    // Allows a step or two of rounding difference; the colour of a fully transparent pixel doesn't matter.
    private static bool IsSamePixel(uint expected, uint actual)
    {
        if (expected >> 24 == 0 && actual >> 24 == 0)
        {
            return true;
        }

        for (int shift = 0; shift < 32; shift += 8)
        {
            if (Math.Abs((int)((expected >> shift) & 0xFF) - (int)((actual >> shift) & 0xFF)) > 2)
            {
                return false;
            }
        }

        return true;
    }
}
