using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ImageMagick;
using Squish.Core.Documents;
using Squish.Core.Imaging;
using Squish.Core.Optimizers;
using Squish.Core.Pdf;
using Squish.Core.Shared;
using Xunit;

namespace Core.Tests;

/// <summary>Small pictures inside PDF and Office files: searched with one encoder, but never without their lossless pass.</summary>
public sealed class EmbeddedPicturesTests
{
    private static readonly IReadOnlyDictionary<string, object?> ReplaceInPlace = new Dictionary<string, object?>
    {
        [OptimisationMetadata.OutputReplaceOriginal] = true
    };

    [Fact]
    public void OnlySmallPicturesUnderTheGuardDropTheSecondEncoder()
    {
        var options = ImageOptimiserOptions.Default;
        Assert.True(EmbeddedPictures.UseJpegliOnly(options, 640 * 480, hasJpegli: true, aggressive: false));
        Assert.False(EmbeddedPictures.UseJpegliOnly(options, 640 * 480, hasJpegli: false, aggressive: false));
        Assert.False(EmbeddedPictures.UseJpegliOnly(options, 640 * 480, hasJpegli: true, aggressive: true));
        Assert.False(EmbeddedPictures.UseJpegliOnly(options, EmbeddedPictures.JpegliOnlyMaxPixels + 1, hasJpegli: true, aggressive: false));

        // Without the guard nothing is searched: the one fixed-quality encode is mozjpeg's.
        var unguarded = options with { PerceptualGuard = options.PerceptualGuard with { Enabled = false } };
        Assert.False(EmbeddedPictures.UseJpegliOnly(unguarded, 640 * 480, hasJpegli: true, aggressive: false));
    }

    [Fact]
    public void CodecsNeverAllowAFormatTheContainerCannotHoldAndNeverSwitchAnEncoderOn()
    {
        var generous = new AdvancedCodecPreferences { AllowWebpOutput = true, AllowAvifOutput = true };
        var codecs = EmbeddedPictures.Codecs(generous, jpegliOnly: true);
        Assert.False(codecs.AllowWebpOutput || codecs.AllowAvifOutput || codecs.EnableMozJpeg);
        Assert.True(codecs.EnableJpegli);
        Assert.True(EmbeddedPictures.Codecs(generous, jpegliOnly: false).EnableMozJpeg);
        Assert.False(EmbeddedPictures.Codecs(AdvancedCodecPreferences.Disabled, jpegliOnly: false).EnableMozJpeg);
    }

    [Fact]
    public void LosslessRunsOnlyWhileItCanWinAndLossyHasToBeatItClearly()
    {
        Assert.True(EmbeddedPictures.NeedsLosslessPass(null, 1000));
        Assert.True(EmbeddedPictures.NeedsLosslessPass(700, 1000));
        Assert.False(EmbeddedPictures.NeedsLosslessPass(500, 1000));

        Assert.True(EmbeddedPictures.PreferLossless(900, null, aggressive: false));
        Assert.True(EmbeddedPictures.PreferLossless(900, 870, aggressive: false));
        Assert.False(EmbeddedPictures.PreferLossless(900, 870, aggressive: true));
        Assert.False(EmbeddedPictures.PreferLossless(900, 800, aggressive: false));
    }

    [ToolFact("jpegtran")]
    public async Task SmallJpegThatCannotBeReencodedInADocumentStillGetsItsLosslessPass()
    {
        var jpeg = HeavilyCompressedJpeg();
        var original = File.ReadAllBytes(jpeg.Value);
        var source = DocumentFixtures.Docx(original, "image1.jpg", "image/jpeg", DocumentFixtures.DocumentWithPictureXml(string.Empty));
        try
        {
            var request = new OptimisationRequest(ItemType.Document, source, metadata: ReplaceInPlace);
            var result = await new DocumentOptimiser().OptimiseAsync(request, new OptimiserExecutionContext(request.RequestId, static _ => { }), CancellationToken.None);

            Assert.Equal(OptimisationStatus.Succeeded, result.Status);
            AssertLosslesslySmaller(original, DocumentFixtures.ReadEntry(source.Value, "word/media/image1.jpg"));
        }
        finally
        {
            TestImages.TryDelete(source, jpeg);
        }
    }

    [ToolFact("jpegtran")]
    public async Task LossyResultSurvivesALosslessPassThatLosesToIt()
    {
        if (ToolAvailability.Cjpegli is null)
        {
            return;
        }

        // Shrinks, but not to under 60%, so both passes run and the lossy file is the one that has to ship.
        var jpeg = TestImages.SaveJpeg(TestImages.PhotoLikeRgba(640, 480, seed: 5), 640, 480, quality: 62);
        var original = File.ReadAllBytes(jpeg.Value);
        var source = DocumentFixtures.Docx(original, "image1.jpg", "image/jpeg", DocumentFixtures.DocumentWithPictureXml(string.Empty));
        try
        {
            using var temp = new TempFileScope();
            var encoders = new ImageEncoders(ImageToolset.Resolve(new AdvancedCodecPreferences()), temp);
            var lossless = await encoders.RecompressJpegLosslessAsync(jpeg, CancellationToken.None);
            Assert.NotNull(lossless);

            var request = new OptimisationRequest(ItemType.Document, source, metadata: ReplaceInPlace);
            await new DocumentOptimiser().OptimiseAsync(request, new OptimiserExecutionContext(request.RequestId, static _ => { }), CancellationToken.None);

            var shipped = DocumentFixtures.ReadEntry(source.Value, "word/media/image1.jpg");
            Assert.True(EmbeddedPictures.NeedsLosslessPass(shipped.Length, original.Length), $"{original.Length} -> {shipped.Length}: the lossless pass did not run");
            Assert.True(shipped.Length < new FileInfo(lossless.Value.Value).Length * 0.94, $"{original.Length} -> {shipped.Length}");
        }
        finally
        {
            TestImages.TryDelete(source, jpeg);
        }
    }

    [ToolFact("qpdf")]
    public async Task SmallJpegThatCannotBeReencodedInAPdfStillGetsItsLosslessPass()
    {
        if (ToolAvailability.Jpegtran is null)
        {
            return;
        }

        var jpeg = HeavilyCompressedJpeg();
        var original = File.ReadAllBytes(jpeg.Value);
        var source = new PdfBuilder().Build(
            "q 400 0 0 300 72 400 cm /Im1 Do Q",
            "/Im1 5 0 R",
            [("/Type /XObject /Subtype /Image /Width 640 /Height 480 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode", original)]);
        try
        {
            var request = new OptimisationRequest(ItemType.Pdf, source, metadata: ReplaceInPlace);
            var result = await new PdfOptimiser().OptimiseAsync(request, new OptimiserExecutionContext(request.RequestId, static _ => { }), CancellationToken.None);

            Assert.Equal(OptimisationStatus.Succeeded, result.Status);
            // qpdf copies a DCT stream as it is, so the JPEG is found between its own markers.
            var pdf = File.ReadAllBytes(source.Value);
            var start = pdf.AsSpan().IndexOf(new byte[] { 0xFF, 0xD8, 0xFF });
            var end = pdf.AsSpan().LastIndexOf(new byte[] { 0xFF, 0xD9 }) + 2;
            AssertLosslesslySmaller(original, pdf[start..end]);
        }
        finally
        {
            TestImages.TryDelete(source, jpeg);
        }
    }

    /// <summary>At the quality floor already, so only the lossless pass may touch it - and written without optimised Huffman tables, so that pass has something to save.</summary>
    private static FilePath HeavilyCompressedJpeg()
        => TestImages.SaveJpeg(TestImages.PhotoLikeRgba(640, 480, seed: 5), 640, 480, quality: 40,
            image => image.Settings.SetDefine(MagickFormat.Jpeg, "optimize-coding", "false"));

    private static void AssertLosslesslySmaller(byte[] original, byte[] actual)
    {
        Assert.True(actual.Length < original.Length, $"{original.Length} -> {actual.Length}");
        using var before = new MagickImage(original);
        using var after = new MagickImage(actual);
        Assert.Equal(0, before.Compare(after, ErrorMetric.Absolute));
    }
}
