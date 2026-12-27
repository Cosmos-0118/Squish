using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Squish.Core.Processes;
using Squish.Core.Shared;
using ImageMagick;

namespace Squish.Core.Imaging;

internal enum ChromaSubsampling
{
    /// <summary>4:2:0 - smallest, right for photographs.</summary>
    Subsampled420,

    /// <summary>4:4:4 - keeps colour edges crisp for UI, text and line art.</summary>
    Full444
}

/// <summary>
/// Thin wrappers around the external encoders (mozjpeg, oxipng, pngquant, cwebp, avifenc, gifsicle) with
/// Magick.NET based fallbacks so the pipeline still works - just less aggressively - when a tool is missing.
/// Every method writes a new temp file and returns its path, or null when the encoder failed or produced
/// nothing. Callers own the returned files (see <see cref="TempFileScope"/>).
/// </summary>
internal sealed class ImageEncoders
{
    private static readonly ProcessRunnerOptions Quiet = ProcessRunnerOptions.Create(throwOnError: false);

    // Every encoder is its own process, mostly single-threaded, and the lossy searches of all running jobs spawn them side by
    // side: enough of them to keep the machine busy, minus one core for the user. Process-wide, across jobs; full-frame
    // encodes, which hold large coefficient buffers, are additionally limited to one per job.
    private static readonly SemaphoreSlim EncoderGate = new(Math.Clamp(Environment.ProcessorCount - 1, 2, 8));

    private static async Task<ProcessResult> RunToolAsync(string command, IEnumerable<string> arguments, ProcessRunnerOptions options, CancellationToken token)
    {
        await EncoderGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await ProcessRunner.RunAsync(command, arguments, options, token).ConfigureAwait(false);
        }
        finally
        {
            EncoderGate.Release();
        }
    }
    private readonly ImageToolset _tools;
    private readonly TempFileScope _temp;

    public ImageEncoders(ImageToolset tools, TempFileScope temp)
    {
        _tools = tools;
        _temp = temp;
    }

    public ImageToolset Tools => _tools;

    // ---- JPEG --------------------------------------------------------------------------------------------

    public bool HasMozJpeg => _tools.Cjpeg is not null;

    public bool HasJpegli => _tools.Cjpegli is not null;

    public bool HasLosslessJpeg => _tools.Jpegtran is not null;

    /// <param name="stagingCache">
    /// When several encodes of the same raster run (the quality probes of every search track), a shared cache writes the
    /// RGB staging file once instead of once per probe. Without it each call stages and removes its own copy.
    /// </param>
    public async Task<FilePath?> EncodeJpegAsync(RasterImage raster, int quality, ChromaSubsampling chroma, CancellationToken token, PpmStagingCache? stagingCache = null)
    {
        quality = Math.Clamp(quality, 1, 100);
        var output = _temp.New("squish-jpg", "jpg");

        if (_tools.Cjpeg is { } cjpeg)
        {
            var staging = StagePpm(raster, stagingCache);

            var args = new List<string>
            {
                "-quality", quality.ToString(CultureInfo.InvariantCulture),
                "-progressive",
                // Table 2 (tuned for MS-SSIM) instead of mozjpeg's default 3, and letting it choose how the DC scans are split (which
                // does not touch a pixel): together 7% smaller on average at an SSIMULACRA2 score of 68 and 5% at 74, over 11 photos
                // and game frames (from 13% smaller to, once, 1.5% larger), in the same time.
                "-quant-table", "2",
                "-dc-scan-opt", "2",
                "-sample", chroma == ChromaSubsampling.Full444 ? "1x1" : "2x2",
                "-outfile", output.Value,
                staging.Value
            };

            var result = await RunToolAsync(cjpeg, args, Quiet, token).ConfigureAwait(false);
            ReleasePpm(staging, stagingCache);
            return Succeeded(result, output) ? output : null;
        }

        return await Task.Run(() =>
        {
            ImageIO.EnsureConfigured();
            var settings = new PixelReadSettings((uint)raster.Width, (uint)raster.Height, StorageType.Char, PixelMapping.RGBA);
            using var image = new MagickImage();
            image.ReadPixels(raster.Pixels, settings);
            image.Alpha(AlphaAction.Off);
            image.Quality = (uint)quality;
            image.Settings.Interlace = Interlace.Plane;
            image.Settings.SetDefine(MagickFormat.Jpeg, "optimize-coding", "true");
            image.Settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", chroma == ChromaSubsampling.Full444 ? "1x1" : "2x2");
            image.Format = MagickFormat.Jpeg;
            image.Write(output.Value);
            return (FilePath?)output;
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    /// jpegli at a given quality, with its adaptive quantisation: 1-2% smaller on average at the same score than without (up to
    /// 5% on single pictures, 3% larger at worst; 11 photos and game frames at targets 68 and 74), and a third faster.
    /// </summary>
    public async Task<FilePath?> EncodeJpegliAsync(RasterImage raster, int quality, ChromaSubsampling chroma, CancellationToken token, PpmStagingCache? stagingCache = null)
    {
        if (_tools.Cjpegli is not { } cjpegli)
        {
            return null;
        }

        var output = _temp.New("squish-jpegli", "jpg");
        var staging = StagePpm(raster, stagingCache);

        var args = new List<string>
        {
            "-q", Math.Clamp(quality, 1, 100).ToString(CultureInfo.InvariantCulture),
            "-p", "2",
            chroma == ChromaSubsampling.Full444 ? "--chroma_subsampling=444" : "--chroma_subsampling=420",
            staging.Value,
            output.Value
        };

        var result = await RunToolAsync(cjpegli, args, Quiet, token).ConfigureAwait(false);
        ReleasePpm(staging, stagingCache);
        return Succeeded(result, output) ? output : null;
    }

    /// <summary>Lossless Huffman re-optimisation + progressive scan script. Coefficients are untouched, so pixels stay identical.</summary>
    public async Task<FilePath?> RecompressJpegLosslessAsync(FilePath source, CancellationToken token)
    {
        if (_tools.Jpegtran is not { } jpegtran)
        {
            return null;
        }

        var output = _temp.New("squish-jpgl", "jpg");
        var args = new[] { "-optimize", "-progressive", "-copy", "none", "-outfile", output.Value, source.Value };
        var result = await RunToolAsync(jpegtran, args, Quiet, token).ConfigureAwait(false);
        return Succeeded(result, output) ? output : null;
    }

    // ---- PNG ---------------------------------------------------------------------------------------------

    public bool HasOxipng => _tools.Oxipng is not null;

    public bool HasPngquant => _tools.Pngquant is not null;

    /// <param name="level">oxipng preset 0-6 (or max).</param>
    /// <param name="zopfli">Use the much slower Zopfli deflater for the last few percent.</param>
    /// <param name="strip">oxipng --strip mode: none, safe or all.</param>
    /// <param name="palette">
    /// The input is an indexed picture: skip the filter trials, as no filter won on every quantised screenshot tried. The deflate
    /// level stays the preset's; the strongest one is 1.4% smaller for twice the time.
    /// </param>
    public async Task<FilePath?> OptimisePngLosslessAsync(FilePath source, int level, bool zopfli, string strip, CancellationToken token, bool palette = false)
    {
        var output = _temp.New("squish-png", "png");

        if (_tools.Oxipng is { } oxipng)
        {
            List<string> BuildArgs(bool tuned)
            {
                var args = new List<string>
                {
                    "--opt", Math.Clamp(level, 0, 6).ToString(CultureInfo.InvariantCulture),
                    "--interlace", "0",
                    "--quiet"
                };

                if (!string.Equals(strip, "none", StringComparison.OrdinalIgnoreCase))
                {
                    args.Add("--strip");
                    args.Add(strip);
                }

                if (zopfli)
                {
                    args.Add("--zopfli");
                    if (tuned)
                    {
                        // Pick the winning filter with the fast deflater, then run Zopfli on that one only (oxipng's own
                        // recommendation); without it Zopfli is repeated for every filter at the same final size.
                        args.Add("--fast");
                    }
                }

                if (tuned)
                {
                    // Rewrites the colour of fully transparent pixels (invisible; every visible pixel is unchanged) so
                    // erased areas stop costing bytes.
                    args.Add("--alpha");

                    if (palette)
                    {
                        args.AddRange(new[] { "--filters", "0" });
                    }
                }

                args.Add("--out");
                args.Add(output.Value);
                args.Add(source.Value);
                return args;
            }

            var result = await RunToolAsync(oxipng, BuildArgs(tuned: true), Quiet, token).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                // An oxipng build that does not know one of the tuning flags must not cost the whole lossless pass.
                result = await RunToolAsync(oxipng, BuildArgs(tuned: false), Quiet, token).ConfigureAwait(false);
            }

            return Succeeded(result, output) ? output : null;
        }

        return await Task.Run(() =>
        {
            ImageIO.EnsureConfigured();
            using var image = new MagickImage(source.Value, new MagickReadSettings { Format = MagickFormat.Png });
            if (string.Equals(strip, "all", StringComparison.OrdinalIgnoreCase))
            {
                image.Strip();
            }

            image.Settings.SetDefine(MagickFormat.Png, "compression-level", "9");
            image.Settings.SetDefine(MagickFormat.Png, "compression-filter", "5");
            image.Settings.SetDefine(MagickFormat.Png, "compression-strategy", "1");
            image.Settings.SetDefine(MagickFormat.Png, "exclude-chunks", strip == "none" ? "date" : "all,iCCP");
            image.Settings.Interlace = Interlace.NoInterlace;
            image.Format = MagickFormat.Png;
            image.Write(output.Value);
            return (FilePath?)output;
        }, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Lossy palette quantisation (pngquant). Returns null when pngquant cannot reach <paramref name="minQuality"/>
    /// (exit code 99), which is exactly the signal we want: "this image does not survive quantisation".
    /// </summary>
    /// <param name="dither">Floyd-Steinberg dithering: hides banding in gradients, but its noise deflates badly.</param>
    /// <param name="posterize">Low bits to drop from every palette colour (0 = keep all), which merges near-identical entries.</param>
    public async Task<FilePath?> QuantisePngAsync(FilePath source, int minQuality, int maxQuality, int speed, CancellationToken token, bool dither = true, int posterize = 0)
    {
        if (_tools.Pngquant is not { } pngquant)
        {
            return null;
        }

        var output = _temp.New("squish-pq", "png");
        var args = new List<string>
        {
            "--quality", $"{Math.Clamp(minQuality, 0, 100)}-{Math.Clamp(maxQuality, 0, 100)}",
            "--speed", Math.Clamp(speed, 1, 11).ToString(CultureInfo.InvariantCulture),
            // No --skip-if-larger: it judges the file before oxipng has compressed it, so it can throw away a palette that ends up
            // smallest. The caller compares finished sizes anyway.
            "--strip", "--force"
        };

        if (!dither)
        {
            args.Add("--nofs");
        }

        if (posterize > 0)
        {
            args.AddRange(new[] { "--posterize", Math.Clamp(posterize, 1, 4).ToString(CultureInfo.InvariantCulture) });
        }

        args.AddRange(new[] { "--output", output.Value, source.Value });

        var result = await RunToolAsync(pngquant, args, Quiet, token).ConfigureAwait(false);
        return Succeeded(result, output) ? output : null;
    }

    public FilePath WritePngStaging(RasterImage raster, bool fast = true)
    {
        var path = _temp.New("squish-stage", "png");
        ImageIO.WriteRasterAsPng(raster, path.Value, fast);
        return path;
    }

    // ---- WebP / AVIF -------------------------------------------------------------------------------------

    public bool HasWebp => _tools.Cwebp is not null;

    public bool HasAvif => _tools.Avifenc is not null;

    public async Task<FilePath?> EncodeWebpAsync(FilePath stagingPng, int quality, bool lossless, CancellationToken token)
    {
        if (_tools.Cwebp is not { } cwebp)
        {
            return null;
        }

        var output = _temp.New("squish-webp", "webp");
        var args = new List<string> { "-quiet", "-mt", "-metadata", "none" };
        if (lossless)
        {
            // -z 9 already means method 6 at quality 100. An explicit -m before it overrides part of the preset and
            // measured 0.4-4% larger on graphics, so the method is left to -z.
            // No -exact: it keeps the colour hidden under fully transparent pixels, which costs bytes for nothing visible.
            args.AddRange(new[] { "-lossless", "-z", "9" });
        }
        else
        {
            args.AddRange(new[]
            {
                "-m", "6",
                "-q", Math.Clamp(quality, 0, 100).ToString(CultureInfo.InvariantCulture),
                "-sharp_yuv", "-af", "-alpha_q", "100"
            });
        }

        args.AddRange(new[] { stagingPng.Value, "-o", output.Value });
        var result = await RunToolAsync(cwebp, args, Quiet, token).ConfigureAwait(false);
        return Succeeded(result, output) ? output : null;
    }

    public async Task<FilePath?> EncodeAvifAsync(FilePath stagingPng, int quality, ChromaSubsampling chroma, int speed, CancellationToken token)
    {
        if (_tools.Avifenc is not { } avifenc)
        {
            return null;
        }

        var output = _temp.New("squish-avif", "avif");

        // 10-bit is part of AVIF Main, which every modern decoder handles, and costs fewer bytes at the same score. SharpYUV
        // keeps chroma detail through 4:2:0 conversion, but older avifenc builds do not know the flag.
        List<string> BuildArgs(bool sharpYuv)
        {
            var args = new List<string>
            {
                "--qcolor", Math.Clamp(quality, 0, 100).ToString(CultureInfo.InvariantCulture),
                "--qalpha", "90",
                "--speed", Math.Clamp(speed, 0, 10).ToString(CultureInfo.InvariantCulture),
                "--jobs", "all",
                "--depth", "10",
                "--yuv", chroma == ChromaSubsampling.Full444 ? "444" : "420"
            };

            if (sharpYuv)
            {
                args.Add("--sharpyuv");
            }

            args.Add("--ignore-exif");
            args.Add("--ignore-xmp");
            args.Add(stagingPng.Value);
            args.Add(output.Value);
            return args;
        }

        var useSharpYuv = chroma == ChromaSubsampling.Subsampled420;
        var result = await RunToolAsync(avifenc, BuildArgs(useSharpYuv), Quiet, token).ConfigureAwait(false);
        if (useSharpYuv && !Succeeded(result, output))
        {
            result = await RunToolAsync(avifenc, BuildArgs(sharpYuv: false), Quiet, token).ConfigureAwait(false);
        }

        return Succeeded(result, output) ? output : null;
    }

    // ---- GIF ---------------------------------------------------------------------------------------------

    public bool HasGifsicle => _tools.Gifsicle is not null;

    public async Task<FilePath?> OptimiseGifAsync(FilePath source, int lossy, CancellationToken token)
    {
        var output = _temp.New("squish-gif", "gif");

        if (_tools.Gifsicle is { } gifsicle)
        {
            var args = new List<string> { "-O3", "--no-comments", "--no-names", "--no-extensions" };
            if (lossy > 0)
            {
                args.Add($"--lossy={Math.Clamp(lossy, 1, 200)}");
            }

            args.AddRange(new[] { source.Value, "-o", output.Value });
            var result = await RunToolAsync(gifsicle, args, Quiet, token).ConfigureAwait(false);
            return Succeeded(result, output) ? output : null;
        }

        return await Task.Run(() =>
        {
            ImageIO.EnsureConfigured();
            using var stream = new FileStream(source.Value, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var frames = new MagickImageCollection();
            frames.Read(stream, new MagickReadSettings { Format = MagickFormat.Gif });
            if (frames.Count > 1)
            {
                frames.Coalesce();
                frames.OptimizePlus();
                frames.OptimizeTransparency();
            }

            frames.Write(output.Value, MagickFormat.Gif);
            return (FilePath?)output;
        }, token).ConfigureAwait(false);
    }

    // ---- helpers -----------------------------------------------------------------------------------------

    private FilePath StagePpm(RasterImage raster, PpmStagingCache? cache)
    {
        if (cache is not null)
        {
            return cache.Get(raster);
        }

        var staging = _temp.New("squish-stage", "ppm");
        WritePpm(raster, staging.Value);
        return staging;
    }

    // A cached staging file belongs to its cache and is shared with the other encodes; only a private one is removed here.
    private void ReleasePpm(FilePath staging, PpmStagingCache? cache)
    {
        if (cache is null)
        {
            _temp.Release(staging);
        }
    }

    /// <summary>Creates a staging cache whose files live in this encoder set's temp scope.</summary>
    public PpmStagingCache CreatePpmStagingCache() => new(_temp);

    private static bool Succeeded(ProcessResult result, FilePath output)
    {
        if (result.ExitCode != 0)
        {
            return false;
        }

        try
        {
            return File.Exists(output.Value) && new FileInfo(output.Value).Length > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Binary PPM (P6) staging file - the cheapest format every JPEG encoder understands.</summary>
    public static void WritePpm(RasterImage raster, string destination)
    {
        using var stream = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        var header = System.Text.Encoding.ASCII.GetBytes($"P6\n{raster.Width} {raster.Height}\n255\n");
        stream.Write(header);

        var rowBuffer = new byte[raster.Width * 3];
        var pixels = raster.Pixels;
        for (var y = 0; y < raster.Height; y++)
        {
            var source = y * raster.Width * 4;
            for (int x = 0, d = 0; x < raster.Width; x++, d += 3)
            {
                var i = source + x * 4;
                var alpha = pixels[i + 3];
                if (alpha == byte.MaxValue)
                {
                    rowBuffer[d] = pixels[i];
                    rowBuffer[d + 1] = pixels[i + 1];
                    rowBuffer[d + 2] = pixels[i + 2];
                }
                else
                {
                    // Flatten onto white: JPEG has no alpha, and white is what viewers show behind transparent PNGs.
                    rowBuffer[d] = (byte)((pixels[i] * alpha + 255 * (255 - alpha) + 127) / 255);
                    rowBuffer[d + 1] = (byte)((pixels[i + 1] * alpha + 255 * (255 - alpha) + 127) / 255);
                    rowBuffer[d + 2] = (byte)((pixels[i + 2] * alpha + 255 * (255 - alpha) + 127) / 255);
                }
            }

            stream.Write(rowBuffer);
        }
    }
}

/// <summary>
/// Writes each distinct raster to a binary PPM staging file once, however many encoders and qualities consume it.
/// The JPEG searches probe the same sampled mosaic (and finally the same full frame) with several encoder and chroma
/// tracks side by side; staging per probe converted RGBA to RGB and rewrote the file for every one of them. Thread-safe;
/// the staging files are removed on <see cref="Dispose"/>.
/// </summary>
internal sealed class PpmStagingCache : IDisposable
{
    private readonly TempFileScope _temp;
    private readonly object _gate = new();
    private readonly List<(RasterImage Image, FilePath File)> _entries = new();
    private int _writes;
    private bool _disposed;

    public PpmStagingCache(TempFileScope temp) => _temp = temp;

    /// <summary>How many staging files were actually written (for diagnostics and tests).</summary>
    public int WriteCount => Volatile.Read(ref _writes);

    /// <summary>The staging file for <paramref name="image"/>; the raster must not change while the cache is alive.</summary>
    public FilePath Get(RasterImage image)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            foreach (var (cached, file) in _entries)
            {
                if (ReferenceEquals(cached, image))
                {
                    return file;
                }
            }

            // Held across the write on purpose: a second track asking for the same raster waits for this file instead of
            // writing its own copy.
            var staging = _temp.New("squish-stage", "ppm");
            ImageEncoders.WritePpm(image, staging.Value);
            _writes++;
            _entries.Add((image, staging));
            return staging;
        }
    }

    public void Dispose()
    {
        List<(RasterImage Image, FilePath File)> entries;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            entries = new List<(RasterImage Image, FilePath File)>(_entries);
            _entries.Clear();
        }

        foreach (var (_, file) in entries)
        {
            _temp.Release(file);
        }
    }
}
