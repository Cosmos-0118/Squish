using System;
using Squish.Core.Imaging;
using Xunit;

namespace Core.Tests;

public class LocalColourTests
{
    private const int Width = 100;
    private const int Height = 60;

    // A dark window with one 12x12 icon in it: 2% of the picture, like a real screenshot.
    private static RasterImage Screenshot(byte iconRed, byte iconGreen, byte iconBlue, byte alpha = 255, int noise = 0)
    {
        var pixels = new byte[Width * Height * 4];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var icon = x is >= 40 and < 52 && y is >= 20 and < 32;
                var wobble = noise == 0 ? 0 : ((x * 7 + y * 13) % (2 * noise + 1)) - noise;
                var i = (y * Width + x) * 4;
                pixels[i] = (byte)Math.Clamp((icon ? iconRed : 40) + wobble, 0, 255);
                pixels[i + 1] = (byte)Math.Clamp((icon ? iconGreen : 40) + wobble, 0, 255);
                pixels[i + 2] = (byte)Math.Clamp((icon ? iconBlue : 44) + wobble, 0, 255);
                pixels[i + 3] = icon ? alpha : (byte)255;
            }
        }

        return new RasterImage(Width, Height, pixels);
    }

    [Fact]
    public void AnIdenticalPictureHasNoShift()
        => Assert.Equal(0, LocalColour.MaxShift(Screenshot(250, 200, 60), Screenshot(250, 200, 60)));

    [Fact]
    public void ASmallIconTurningGreyIsFound()
        => Assert.True(LocalColour.MaxShift(Screenshot(250, 200, 60), Screenshot(200, 200, 200)) > 40);

    [Fact]
    public void RoundingEveryColourALittleIsNot()
        => Assert.True(LocalColour.MaxShift(Screenshot(250, 200, 60), Screenshot(246, 204, 66, noise: 6)) < 8);

    [Fact]
    public void ColourUnderTransparentPixelsDoesNotCount()
        => Assert.Equal(0, LocalColour.MaxShift(Screenshot(250, 200, 60, alpha: 0), Screenshot(0, 0, 0, alpha: 0)));

    [Fact]
    public void ADifferentSizeIsNeverAMatch()
        => Assert.Equal(double.PositiveInfinity, LocalColour.MaxShift(Screenshot(1, 2, 3), new RasterImage(8, 8, new byte[8 * 8 * 4])));
}
