using Squish.Core.Imaging;
using Squish.Core.Optimizers;
using Squish.Core.Shared;
using Xunit;

namespace Core.Tests;

/// <summary>The shortcuts that keep the quality searches to one or two rounds, and the guard on replacing a changed source.</summary>
public class SearchShortcutTests
{
    private static Func<int, CancellationToken, Task<CrfProbe?>> Line(double scoreAt50, double slope, List<int> probes)
        => (crf, _) =>
        {
            lock (probes)
            {
                probes.Add(crf);
            }

            return Task.FromResult<CrfProbe?>(new CrfProbe(crf, scoreAt50 + slope * (crf - 50), 1000 * Math.Pow(0.94, crf - 50)));
        };

    [Fact]
    public async Task TwoProbesThatStraddleTheTargetSettleTheCrfSearch()
    {
        var probes = new List<int>();
        var outcome = await CrfSearch.FindAsync(50, 22, 60, 64, -0.8, Line(68, -0.8, probes), 4, CancellationToken.None, companionCrf: 60);

        Assert.Equal(new[] { 50, 60 }, probes.Order());
        Assert.True(outcome!.TargetMet);
        Assert.InRange(outcome.Chosen.Crf, 51, 55);
        Assert.True(outcome.Chosen.Score >= 64, "the interpolated choice must be predicted to meet the target");
        Assert.InRange(outcome.Chosen.BitrateKbps, 700, 950);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(50)]
    public async Task ACrfSearchWhoseFirstPairMissesTheTargetKeepsLooking(double scoreAt50)
    {
        var probes = new List<int>();
        var curve = Line(scoreAt50, -0.8, probes);
        var outcome = await CrfSearch.FindAsync(40, 22, 60, 64, -0.8, curve, 4, CancellationToken.None, companionCrf: 50);

        Assert.True(outcome!.TargetMet);
        Assert.True(outcome.Chosen.Score >= 64);
        Assert.InRange(outcome.Chosen.Crf, scoreAt50 > 64 ? 60 : 28, scoreAt50 > 64 ? 60 : 33);
    }

    [Fact]
    public async Task AFailingProbeDoesNotLeaveItsCompanionRunning()
    {
        var finished = false;
        await Assert.ThrowsAsync<OperationCanceledException>(() => CrfSearch.FindAsync(50, 22, 60, 64, -0.8, async (crf, _) =>
        {
            if (crf == 50)
            {
                throw new OperationCanceledException();
            }

            await Task.Delay(100, CancellationToken.None);
            finished = true;
            return new CrfProbe(crf, 60, 500);
        }, 4, CancellationToken.None, companionCrf: 60));

        Assert.True(finished, "the caller deletes the sample directory next, so nothing may still be writing to it");
    }

    [Theory]
    [InlineData(1920 * 1080, 3, 4)]
    [InlineData(2560 * 1440, 2, 4)]
    [InlineData(3840 * 2160, 1, 2)]
    public void FewerSamplesRunSideBySideAsFramesGrow(long pixels, int software, int hardware)
    {
        Assert.Equal(software, FfmpegVideoQualitySearch.ParallelSamples(pixels, hardware: false));
        Assert.Equal(hardware, FfmpegVideoQualitySearch.ParallelSamples(pixels, hardware: true));
    }

    [Theory]
    [InlineData(45)]
    [InlineData(60)]
    [InlineData(80)]
    public async Task AHintedQualitySearchAgreesWithTheUnhintedOne(int hint)
    {
        static Task<double?> Curve(int quality, CancellationToken token) => Task.FromResult<double?>(100 - Math.Exp(Math.Log(8) + 0.03 * (95 - quality)));

        var exact = await LossySearch.FindLowestPassingAsync(40, 95, 74, Curve, 7, CancellationToken.None);
        var hinted = await LossySearch.FindLowestPassingAsync(40, 95, 74, Curve, 7, CancellationToken.None, hint);

        Assert.Equal(exact, hinted);
    }

    [Fact]
    public async Task AHintNearTheAnswerNeverPaysForTheCeiling()
    {
        var probes = new List<int>();
        var found = await LossySearch.FindLowestPassingAsync(40, 95, 74, (quality, _) =>
        {
            probes.Add(quality);
            return Task.FromResult<double?>(100 - Math.Exp(Math.Log(8) + 0.03 * (95 - quality)));
        }, 7, CancellationToken.None, startHint: 60, tolerance: 0.6);

        Assert.NotNull(found);
        Assert.DoesNotContain(95, probes);
        Assert.InRange(probes.Count, 1, 3);
    }

    [Fact]
    public async Task NothingIsReturnedWhenEvenTheCeilingMissesTheTarget()
        => Assert.Null(await LossySearch.FindLowestPassingAsync(40, 95, 74, (_, _) => Task.FromResult<double?>(60), 7, CancellationToken.None, startHint: 60));

    [Fact]
    public async Task ASourceThatChangesDuringTheJobIsNotOverwritten()
    {
        var pixels = TestImages.GraphicRgba(320, 240);
        var source = TestImages.SavePng(pixels, 320, 240);
        try
        {
            byte[]? newer = null;
            var context = new OptimiserExecutionContext("t", _ =>
            {
                // The first report comes once the job has looked at the file: another program saves over it.
                if (newer is null)
                {
                    newer = [.. File.ReadAllBytes(source.Value), 0];
                    File.WriteAllBytes(source.Value, newer);
                }
            });
            var optimiser = new ImageOptimiser(new ImageOptimiserOptions { AdvancedCodecs = AdvancedCodecPreferences.Disabled });
            var request = new OptimisationRequest(ItemType.Image, source, metadata: new Dictionary<string, object?> { [OptimisationMetadata.OutputReplaceOriginal] = true });

            var result = await optimiser.OptimiseAsync(request, context, CancellationToken.None);

            Assert.NotNull(newer);
            Assert.Equal(SourceStamp.ChangedMessage, result.Message);
            Assert.Equal(newer, File.ReadAllBytes(source.Value));
        }
        finally
        {
            TestImages.TryDelete(source);
        }
    }
}
