using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Squish.Core.Imaging;
using Squish.Core.Optimizers;
using Squish.Core.Shared;
using Xunit;

namespace Core.Tests;

public sealed class AvifEncoderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "squish-avif-" + Guid.NewGuid().ToString("N"));

    public AvifEncoderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    /// <summary>A fake avifenc that logs one line per call and writes its last argument; optionally rejects --sharpyuv.</summary>
    private (string Tool, string Log) StubAvifenc(bool rejectSharpYuv)
    {
        var log = Path.Combine(_dir, "calls.log");
        string tool;
        if (OperatingSystem.IsWindows())
        {
            tool = Path.Combine(_dir, "avifenc.cmd");
            var script = "@echo off\r\n"
                + $"echo %*>>\"{log}\"\r\n"
                + ":next\r\n"
                + (rejectSharpYuv ? "if \"%~1\"==\"--sharpyuv\" exit /b 1\r\n" : string.Empty)
                + "set \"last=%~1\"\r\nshift\r\nif not \"%~1\"==\"\" goto next\r\n"
                + "echo avif>\"%last%\"\r\n";
            File.WriteAllText(tool, script);
        }
        else
        {
            tool = Path.Combine(_dir, "avifenc");
            var script = "#!/bin/sh\n"
                + $"echo \"$@\" >> '{log}'\n"
                + (rejectSharpYuv ? "case \" $* \" in *\" --sharpyuv \"*) exit 1;; esac\n" : string.Empty)
                + "for last; do :; done\necho avif > \"$last\"\n";
            File.WriteAllText(tool, script);
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return (tool, log);
    }

    private static async Task<FilePath?> EncodeAsync(string tool, ChromaSubsampling chroma)
    {
        using var temp = new TempFileScope();
        var encoders = new ImageEncoders(new ImageToolset { Avifenc = tool }, temp);
        var staging = FilePath.TempFile("avif-stage", "png", addUniqueSuffix: true);
        File.WriteAllBytes(staging.Value, new byte[] { 1 });
        try
        {
            return await encoders.EncodeAvifAsync(staging, 60, chroma, 6, CancellationToken.None);
        }
        finally
        {
            TestImages.TryDelete(staging);
        }
    }

    private static string[] Calls(string log) => File.Exists(log) ? File.ReadAllLines(log).Where(l => l.Length > 0).ToArray() : Array.Empty<string>();

    [Fact]
    public async Task SubsampledEncodeUsesTenBitAndSharpYuv()
    {
        var (tool, log) = StubAvifenc(rejectSharpYuv: false);

        Assert.NotNull(await EncodeAsync(tool, ChromaSubsampling.Subsampled420));

        var call = Assert.Single(Calls(log));
        Assert.Contains("--depth 10", call);
        Assert.Contains("--sharpyuv", call);
        Assert.Contains("--yuv 420", call);
    }

    [Fact]
    public async Task FullChromaEncodeKeepsTenBitButSkipsSharpYuv()
    {
        var (tool, log) = StubAvifenc(rejectSharpYuv: false);

        Assert.NotNull(await EncodeAsync(tool, ChromaSubsampling.Full444));

        var call = Assert.Single(Calls(log));
        Assert.Contains("--depth 10", call);
        Assert.DoesNotContain("--sharpyuv", call);
        Assert.Contains("--yuv 444", call);
    }

    [Fact]
    public async Task OlderAvifencWithoutSharpYuvIsRetriedWithoutTheFlag()
    {
        var (tool, log) = StubAvifenc(rejectSharpYuv: true);

        Assert.NotNull(await EncodeAsync(tool, ChromaSubsampling.Subsampled420));

        var calls = Calls(log);
        Assert.Equal(2, calls.Length);
        Assert.Contains("--sharpyuv", calls[0]);
        Assert.DoesNotContain("--sharpyuv", calls[1]);
        Assert.Contains("--depth 10", calls[1]);
    }

    [ToolFact("cwebp", "avifenc")]
    public async Task ConcurrentWebpAndAvifSearchesProduceAValidSmallerImage()
    {
        var pixels = TestImages.PhotoLikeRgba(640, 480, seed: 21);
        var source = TestImages.SavePng(pixels, 640, 480);
        var output = default(FilePath?);
        try
        {
            var options = new ImageOptimiserOptions
            {
                AdvancedCodecs = AdvancedCodecPreferences.Disabled with
                {
                    EnableWebp = true,
                    EnableAvif = true,
                    AllowWebpOutput = true,
                    AllowAvifOutput = true
                }
            };
            var request = new OptimisationRequest(ItemType.Image, source);
            var result = await new ImageOptimiser(options)
                .OptimiseAsync(request, new OptimiserExecutionContext(request.RequestId, _ => { }), CancellationToken.None)
                .WaitAsync(TimeSpan.FromMinutes(3));

            Assert.Equal(OptimisationStatus.Succeeded, result.Status);
            output = result.OutputPath;
            Assert.NotNull(output);
            Assert.True(new FileInfo(output!.Value.Value).Length < new FileInfo(source.Value).Length);
            var decoded = ImageIO.DecodeToRaster(output.Value.Value);
            Assert.Equal(640, decoded.Width);
            Assert.Equal(480, decoded.Height);
        }
        finally
        {
            TestImages.TryDelete(source, output);
        }
    }
}
