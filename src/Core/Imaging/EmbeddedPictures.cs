using Squish.Core.Optimizers;

namespace Squish.Core.Imaging;

/// <summary>Encoder choices for pictures inside a PDF or Office file, where one job can hold hundreds of small ones.</summary>
internal static class EmbeddedPictures
{
    /// <summary>
    /// Up to this many pixels only jpegli is searched. An encoder run on a small picture is mostly process start and
    /// antivirus scan (8 ms alone, about 50 ms inside a job), so the second encoder doubled the time: 120 pictures of up to
    /// 640x480 took 25.2 s with mozjpeg and 12.8 s without, for a file 0.06% larger. Large pictures keep both, because there
    /// a mozjpeg win is worth real bytes, and so does aggressive mode, where it wins often enough to matter: at that lower
    /// target jpegli alone made a DOCX of 100 small pictures 1.9% larger.
    /// </summary>
    public const long JpegliOnlyMaxPixels = 1_000_000;

    /// <summary>
    /// A lossy result below this share of the original cannot be beaten by lossless recompression, which saves up to about a
    /// fifth, so jpegtran is not run for it.
    /// </summary>
    private const double LosslessHopelessRatio = 0.6;

    // The margins ImageOptimisationJob applies: a lossy file has to beat the lossless one by this much to be worth it.
    private const double LossyAdvantageNormal = 0.94;
    private const double LossyAdvantageAggressive = 0.985;

    /// <summary>Whether a picture of this size is searched with jpegli alone. Without the guard there is no search, only a fixed mozjpeg encode.</summary>
    public static bool UseJpegliOnly(ImageOptimiserOptions options, long pixels, bool hasJpegli, bool aggressive)
        => hasJpegli && !aggressive && options.PerceptualGuard.Enabled && pixels <= JpegliOnlyMaxPixels;

    /// <summary>
    /// The codecs for one embedded picture. Turning mozjpeg off also turns jpegtran off, so the caller owes a JPEG the
    /// lossless pass itself (see <see cref="NeedsLosslessPass"/>).
    /// </summary>
    public static AdvancedCodecPreferences Codecs(AdvancedCodecPreferences baseline, bool jpegliOnly)
        => baseline with { AllowWebpOutput = false, AllowAvifOutput = false, EnableMozJpeg = baseline.EnableMozJpeg && !jpegliOnly };

    /// <param name="lossySize">Size of the lossy result, or null when there is none.</param>
    public static bool NeedsLosslessPass(long? lossySize, long originalSize)
        => lossySize is not { } size || size >= originalSize * LosslessHopelessRatio;

    public static bool PreferLossless(long losslessSize, long? lossySize, bool aggressive)
        => lossySize is not { } lossy || lossy >= losslessSize * (aggressive ? LossyAdvantageAggressive : LossyAdvantageNormal);
}
