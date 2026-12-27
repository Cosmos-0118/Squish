using System;

namespace Squish.Core.Imaging;

/// <summary>
/// Finds small areas whose colour was replaced by another one. A palette with too few entries gives up the rare colours
/// first, so a yellow and cyan icon turns grey while the rest of a screenshot stays perfect; SSIMULACRA2 averages that
/// away (such files scored up to 82), so palettes are checked for it separately.
/// </summary>
internal static class LocalColour
{
    private const int BlockSize = 8;

    /// <summary>
    /// The largest chroma shift of any 8x8 block's mean colour, in 8-bit CbCr units. Transparent pixels count as white, as
    /// the JPEG path flattens them. On quantised screenshots intact files stay at or below 16 and ones with a lost
    /// colour start at 25.
    /// </summary>
    public static double MaxShift(RasterImage reference, RasterImage candidate)
    {
        if (reference.Width != candidate.Width || reference.Height != candidate.Height)
        {
            return double.PositiveInfinity;
        }

        var worst = 0d;
        for (var top = 0; top < reference.Height; top += BlockSize)
        {
            var bottom = Math.Min(reference.Height, top + BlockSize);
            for (var left = 0; left < reference.Width; left += BlockSize)
            {
                var right = Math.Min(reference.Width, left + BlockSize);
                int red = 0, green = 0, blue = 0;
                for (var y = top; y < bottom; y++)
                {
                    var start = (y * reference.Width + left) * 4;
                    var length = (right - left) * 4;
                    var a = reference.Pixels.AsSpan(start, length);
                    var b = candidate.Pixels.AsSpan(start, length);
                    if (a.SequenceEqual(b))
                    {
                        continue;
                    }

                    for (var i = 0; i < length; i += 4)
                    {
                        red += OnWhite(b[i], b[i + 3]) - OnWhite(a[i], a[i + 3]);
                        green += OnWhite(b[i + 1], b[i + 3]) - OnWhite(a[i + 1], a[i + 3]);
                        blue += OnWhite(b[i + 2], b[i + 3]) - OnWhite(a[i + 2], a[i + 3]);
                    }
                }

                // Shifts are linear, so the BT.601 chroma of the summed difference is the chroma difference of the means.
                double pixels = (bottom - top) * (right - left);
                var luma = 0.299 * red + 0.587 * green + 0.114 * blue;
                var cb = (blue - luma) * 0.564 / pixels;
                var cr = (red - luma) * 0.713 / pixels;
                worst = Math.Max(worst, cb * cb + cr * cr);
            }
        }

        return Math.Sqrt(worst);
    }

    private static int OnWhite(byte value, byte alpha)
        => alpha == byte.MaxValue ? value : (value * alpha + 255 * (255 - alpha) + 127) / 255;
}
