using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using Squish.BackgroundService.Automation;
using Squish.BackgroundService.Clipboard;
using Xunit;

namespace BackgroundService.Tests;

public sealed class ClipboardHistoryTests
{
    private static readonly DateTimeOffset WrittenAt = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly ImagePixels Original = new(100, 50, "original");
    private static readonly ImagePixels Written = new(100, 50, "written");

    private static ClipboardHistoryImage Entry(string id, double seconds, ImagePixels pixels) => new(id, WrittenAt.AddSeconds(seconds), pixels);

    [Fact]
    public void TheCopiedImageIsReplacedByTheOptimisedOne()
    {
        var entries = new[] { Entry("ours", 0.1, Written), Entry("copy", -2, Original), Entry("overlay", -2.4, Original) };

        Assert.Equal(["copy", "overlay"], ClipboardHistory.SelectReplaced(entries, Original, Written, WrittenAt));
    }

    [Fact]
    public void NothingIsRemovedUntilTheOptimisedImageIsInTheHistory()
    {
        Assert.Null(ClipboardHistory.SelectReplaced([Entry("copy", -2, Original)], Original, Written, WrittenAt));
        // A lossless result has the same pixels as the copy, which must not be mistaken for our own entry.
        Assert.Null(ClipboardHistory.SelectReplaced([Entry("copy", -2, Original)], Original, Original, WrittenAt));
    }

    [Fact]
    public void ALosslessResultStillLeavesOneEntry()
    {
        var entries = new[] { Entry("ours", 0.1, Original), Entry("copy", -2, Original) };

        Assert.Equal(["copy"], ClipboardHistory.SelectReplaced(entries, Original, Original, WrittenAt));
    }

    [Fact]
    public void OtherPicturesAndLaterCopiesAreKept()
    {
        var entries = new[]
        {
            Entry("copied again", 0.5, Original),
            Entry("ours", 0.1, Written),
            Entry("other", -1, new ImagePixels(100, 50, "other")),
            Entry("copy", -2, Original)
        };

        Assert.Equal(["copy"], ClipboardHistory.SelectReplaced(entries, Original, Written, WrittenAt));
    }

    [Fact]
    public void ATransparentOriginalIsTheEntryRightBeforeOurs()
    {
        var transparent = Original with { HasTransparency = true };
        var flattened = new ImagePixels(100, 50, "flattened on grey");
        var older = new ImagePixels(100, 50, "a different icon");

        Assert.Equal(["copy"], ClipboardHistory.SelectReplaced(
            [Entry("ours", 0.1, Written), Entry("copy", -2, flattened), Entry("older", -3, older)], transparent, Written, WrittenAt));
        Assert.Equal([], ClipboardHistory.SelectReplaced(
            [Entry("ours", 0.1, Written), Entry("other size", -2, flattened with { Width = 99 })], transparent, Written, WrittenAt)!);
        Assert.Equal([], ClipboardHistory.SelectReplaced(
            [Entry("ours", 0.1, Written), Entry("opaque", -2, flattened)], Original, Written, WrittenAt)!);
    }

    [Fact]
    public void TransparencyIsReportedButIsNotPartOfTheIdentity()
    {
        static byte[] Encode(int alpha)
        {
            using var bitmap = new Bitmap(4, 4, PixelFormat.Format32bppArgb);
            using var ms = new MemoryStream();
            for (var i = 0; i < 16; i++)
            {
                bitmap.SetPixel(i % 4, i / 4, Color.FromArgb(alpha, 200, 100, 40));
            }

            bitmap.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }

        var opaque = ClipboardImageSignature.Create(Encode(255));
        var translucent = ClipboardImageSignature.Create(Encode(128));

        Assert.False(opaque.HasTransparency);
        Assert.True(translucent.HasTransparency);
        Assert.Equal(opaque.Pixels!.Value.Key, translucent.Pixels!.Value.Key);
    }

    [Fact]
    public void OptimisedPixelsAreRememberedLongerThanTheCopiedOnes()
    {
        var registry = new OptimisedFileRegistry(imageWindow: TimeSpan.Zero);
        Assert.False(registry.HasOutputPixels);

        registry.RegisterOutputPixels(Written.Key);

        Assert.True(registry.HasOutputPixels);
        Assert.True(registry.IsOutputPixels(Written.Key));
        Assert.False(registry.IsOutputPixels(Original.Key));
        Assert.False(registry.WasImagePixelsRecentlyHandled(Written.Key));
    }
}
