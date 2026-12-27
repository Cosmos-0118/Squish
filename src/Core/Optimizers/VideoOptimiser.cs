using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Squish.Core.Settings;
using Squish.Core.Shared;

namespace Squish.Core.Optimizers;

/// <summary>
/// Windows port of <c>Video.swift</c>: orchestrates ffmpeg re-encodes, fps caps, optional GIF export,
/// and progress reporting so higher layers can mirror the macOS UX.
/// </summary>
public sealed class VideoOptimiser : IOptimiser
{
    private readonly VideoOptimiserOptions _options;
    private readonly IVideoToolchain _toolchain;
    private readonly IVideoMetadataProbe _metadataProbe;
    private readonly IVideoQualitySearch _qualitySearch;

    public VideoOptimiser(VideoOptimiserOptions? options = null, IVideoToolchain? toolchain = null, IVideoMetadataProbe? metadataProbe = null)
        : this(options, toolchain, metadataProbe, null)
    {
    }

    internal VideoOptimiser(VideoOptimiserOptions? options, IVideoToolchain? toolchain, IVideoMetadataProbe? metadataProbe, IVideoQualitySearch? qualitySearch)
    {
        _options = options ?? VideoOptimiserOptions.Default;
        _toolchain = toolchain ?? new ExternalVideoToolchain(_options);
        _metadataProbe = metadataProbe ?? new FfprobeMetadataProbe(_options);
        _qualitySearch = qualitySearch ?? (toolchain is null ? new FfmpegVideoQualitySearch(_options) : NullVideoQualitySearch.Instance);
    }

    public ItemType ItemType => ItemType.Video;

    public async Task<OptimisationResult> OptimiseAsync(OptimisationRequest request, OptimiserExecutionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var source = request.SourcePath;
        if (!File.Exists(source.Value))
        {
            return OptimisationResult.Failure(request.RequestId, $"Source file not found: {source.Value}");
        }

        if (!MediaFormats.IsVideo(source))
        {
            return OptimisationResult.Unsupported(request.RequestId);
        }

        var probe = await _metadataProbe.ProbeAsync(source, cancellationToken).ConfigureAwait(false);

        // One job's searches share frame counts and decoded reference frames (see VideoSearchCache).
        using var searchCache = new VideoSearchCache();
        var plan = BuildPlan(request, _options, probe);

        // Auto weighs the job by the frames the encoder will actually receive. A static screen recording loses most of its
        // frames to decimation and is cheap in software whatever its resolution, so when Auto leans towards the GPU on raw
        // size, look at the footage before committing.
        if (probe is not null
            && plan.Mode == VideoOptimiserMode.Video
            && plan.UseHardwareAcceleration
            && plan.FrameDecimation.Enabled
            && _options.EnableAdaptiveAutoEncoder
            && ParseEncoderPreset(request.Metadata, _options.EncoderPreset) == VideoEncoderPreset.Auto
            && await _qualitySearch.MeasureDuplicateFrameRatioAsync(source, probe, searchCache, cancellationToken).ConfigureAwait(false) is double duplicates
            && duplicates > 0)
        {
            plan = BuildPlan(request, _options, probe, duplicates);
        }

        return plan.Mode switch
        {
            VideoOptimiserMode.Gif when !_options.EnableGifExport
                => OptimisationResult.Failure(request.RequestId, "GIF export disabled in configuration."),
            VideoOptimiserMode.Gif => await RunAnimatedOptimisationAsync(request, plan, context, cancellationToken).ConfigureAwait(false),
            _ => await RunVideoOptimisationAsync(request, plan, context, searchCache, cancellationToken).ConfigureAwait(false)
        };
    }

    private async Task<OptimisationResult> RunVideoOptimisationAsync(OptimisationRequest request, VideoOptimiserPlan plan, OptimiserExecutionContext context, VideoSearchCache searchCache, CancellationToken cancellationToken)
    {
        if (plan.ShouldRemux)
        {
            return await RunRemuxOptimisationAsync(request, plan, context, cancellationToken).ConfigureAwait(false);
        }

        var sourceStamp = SourceStamp.Take(plan.SourcePath);
        context.ReportProgress(5, "Preparing encoder");

        // A capture tool's empty audio track costs as much as a real one; the check overlaps the search, so it adds no time.
        using var silenceStop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var silenceTask = plan.Audio.CopyStream && plan.SourceProbe?.Audio is { } track && (track.Bitrate ?? long.MaxValue) > SilentAudioBitrateKbps * 1000L && ReadString(request.Metadata, "video.audioCodec") is null
            ? _qualitySearch.IsAudioSilentAsync(plan.SourcePath, silenceStop.Token)
            : Task.FromResult(false);
        try
        {
            return await RunVideoOptimisationAsync(request, plan, context, searchCache, sourceStamp, silenceTask, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Observe the check on every path that returned without needing its answer.
            await silenceStop.CancelAsync().ConfigureAwait(false);
            await silenceTask.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).ConfigureAwait(false);
        }
    }

    private async Task<OptimisationResult> RunVideoOptimisationAsync(OptimisationRequest request, VideoOptimiserPlan plan, OptimiserExecutionContext context, VideoSearchCache searchCache, SourceStamp sourceStamp, Task<bool> silentAudio, CancellationToken cancellationToken)
    {
        var search = await _qualitySearch.SearchAsync(plan, context, searchCache, cancellationToken).ConfigureAwait(false);
        if (search is not null && IsAutoHardwareCompressionPoor(_options, plan, search))
        {
            Log.Info($"Auto chose the GPU, but its searched encode would still cost {search.PredictedBitrateKbps / _options.QualitySearchSampleBitrateInflation:0} kbps against the source's {EstimateSourceBitrateKbps(plan.SourceProbe)} kbps; using software instead.");
            plan = SwitchToSoftware(plan);
            search = await _qualitySearch.SearchAsync(plan, context, searchCache, cancellationToken).ConfigureAwait(false);
        }

        if (search is not null)
        {
            plan = ApplyQualitySearch(plan, search);
            if (ShouldSkipEfficientSource(plan, search))
            {
                context.ReportProgress(100, "Already efficiently encoded");
                return new OptimisationResult(request.RequestId, OptimisationStatus.Succeeded, plan.SourcePath, "Original already optimal (efficient encode)");
            }

            plan = ApplyZeroCopyGate(plan, search);
        }

        if (await silentAudio.ConfigureAwait(false))
        {
            plan = WithSilentAudio(plan);
        }

        var tempOutput = FilePath.TempFile("squish-video", plan.OutputExtension, addUniqueSuffix: true);
        tempOutput.EnsureParentDirectoryExists();

        var currentPlan = plan;
        var originalSize = SafeFileSize(plan.SourcePath);
        long optimisedSize = 0;
        var hardwareRetryCount = 0;

        try
        {
            while (true)
            {
                var toolchainResult = await _toolchain.TranscodeAsync(currentPlan, tempOutput, context, cancellationToken).ConfigureAwait(false);
                if (!toolchainResult.Success)
                {
                    return OptimisationResult.Failure(request.RequestId, toolchainResult.ErrorMessage ?? "Video optimisation failed");
                }

                if (!File.Exists(tempOutput.Value))
                {
                    return OptimisationResult.Failure(request.RequestId, "Video optimiser produced no output file");
                }

                optimisedSize = SafeFileSize(tempOutput);

                if (ShouldRetryHardwareSavings(_options, currentPlan, originalSize, optimisedSize, hardwareRetryCount))
                {
                    if (TryCreateTightenedHardwarePlan(currentPlan, _options) is { } tightenedPlan)
                    {
                        hardwareRetryCount++;
                        context.ReportProgress(8, "Reducing hardware bitrate");
                        TryDelete(tempOutput);
                        currentPlan = tightenedPlan;
                        continue;
                    }
                }

                plan = currentPlan;
                break;
            }

            var savingsPercent = CalculateSavingsPercent(originalSize, optimisedSize);

            // A quality-searched GPU encode already holds the perceptual target; re-encoding it with the software
            // encoder's fixed CRF because it saved "too little" would trade that guarantee for a blind setting.
            var requiresFallback = plan.UseHardwareAcceleration
                && !plan.Encoder.ConstantQuality
                && plan.SoftwareFallback is not null
                && plan.RequireSizeReduction
                && (optimisedSize >= originalSize
                    || (savingsPercent.HasValue && savingsPercent.Value < _options.HardwareMinimumSavingsPercent));

            if (requiresFallback)
            {
                context.ReportProgress(10, "Retrying with software encoder");
                TryDelete(tempOutput);

                var softwareFallback = plan.SoftwareFallback!;
                var fallbackArgs = BuildVideoCodecArguments(_options, softwareFallback, plan.AggressiveQuality, plan.LookaheadFrames, plan.SourceProbe);
                var fallbackPlan = plan with
                {
                    Encoder = softwareFallback,
                    SoftwareFallback = null,
                    UseHardwareAcceleration = softwareFallback.UseHardwareEncoder,
                    VideoCodecArguments = fallbackArgs
                };

                var fallbackResult = await _toolchain.TranscodeAsync(fallbackPlan, tempOutput, context, cancellationToken).ConfigureAwait(false);
                if (!fallbackResult.Success)
                {
                    return OptimisationResult.Failure(request.RequestId, fallbackResult.ErrorMessage ?? "Software fallback failed");
                }

                plan = fallbackPlan;
                optimisedSize = SafeFileSize(tempOutput);
                savingsPercent = CalculateSavingsPercent(originalSize, optimisedSize);
            }

            var outputPlan = OptimisedOutputPlanner.Plan(plan.SourcePath, plan.OutputExtension, request.Metadata, BuildCopyOutputPath);
            var finalOutput = outputPlan.Destination;
            finalOutput.EnsureParentDirectoryExists();

            // A container change (e.g. MKV -> MP4) is a legitimate reason to ship a file that is not smaller, unless the
            // codec stays the same (nothing was gained by re-encoding); a re-encode inside the same container must beat
            // the original or the original stays.
            var sourceExtension = plan.SourcePath.Extension?.TrimStart('.');
            var containerChanged = !string.Equals(sourceExtension, plan.OutputExtension, StringComparison.OrdinalIgnoreCase);
            var codecChanged = plan.SourceProbe?.NormalizedVideoCodec != CodecVocabulary.NormalizeVideo(plan.Encoder.Codec);
            var requireSizeCheck = plan.RequireSizeReduction && !(containerChanged && codecChanged);
            if (requireSizeCheck && optimisedSize >= originalSize)
            {
                context.ReportProgress(100, "Original already optimal");
                return new OptimisationResult(request.RequestId, OptimisationStatus.Succeeded, plan.SourcePath, "Original already optimal");
            }

            if (!sourceStamp.Matches(plan.SourcePath))
            {
                context.ReportProgress(100, SourceStamp.ChangedMessage);
                return new OptimisationResult(request.RequestId, OptimisationStatus.Succeeded, plan.SourcePath, SourceStamp.ChangedMessage);
            }

            // Read the source times first: when the output replaces the source in place, the copy below overwrites them.
            var sourceTimes = CaptureTimestamps(plan.SourcePath, plan.PreserveTimestamps);
            SafeFileWriter.CopyOver(tempOutput.Value, finalOutput.Value);
            ApplyTimestamps(sourceTimes, finalOutput);

            if (outputPlan.RequiresSourceDeletion(plan.SourcePath))
            {
                TryDelete(plan.SourcePath);
            }

            var message = DescribeImprovement(originalSize, optimisedSize, plan);
            context.ReportProgress(100, message);
            return new OptimisationResult(request.RequestId, OptimisationStatus.Succeeded, finalOutput, message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(OptimiserLog.BuildErrorMessage("Video optimisation", ex), OptimiserLog.BuildContext(request));
            return OptimisationResult.Failure(request.RequestId, ex.Message);
        }
        finally
        {
            TryDelete(tempOutput);
        }
    }

    // Any AAC or Opus encoder spends next to nothing on silence, whatever its target; this is only a ceiling.
    private const int SilentAudioBitrateKbps = 32;

    /// <summary>
    /// Re-encodes an audio track that holds nothing but silence instead of copying it: a constant-bitrate 192 kbps track was
    /// 47% of a finished screen recording. The track stays, so players and editors see the same streams as before.
    /// </summary>
    private VideoOptimiserPlan WithSilentAudio(VideoOptimiserPlan plan)
        => plan with
        {
            Audio = plan.Audio with
            {
                CopyStream = false,
                Encoder = DetermineAudioEncoder(plan.OutputExtension, null, _options),
                BitrateKbps = SilentAudioBitrateKbps
            }
        };

    private VideoOptimiserPlan ApplyQualitySearch(VideoOptimiserPlan plan, VideoQualitySearchResult search)
    {
        var encoder = WithSearchedQuality(plan.Encoder, search.Crf);
        var arguments = BuildVideoCodecArguments(_options, encoder, plan.AggressiveQuality, plan.LookaheadFrames, plan.SourceProbe);
        return plan with { Encoder = encoder, VideoCodecArguments = arguments };
    }

    /// <summary>
    /// True when the adaptive Auto policy sent a job to the GPU and the perceptual search shows the GPU compressing it
    /// poorly. The sample bitrate overstates the full encode (see <see cref="VideoOptimiserOptions.QualitySearchSampleBitrateInflation"/>),
    /// so it is scaled back before comparing with the source.
    /// </summary>
    internal static bool IsAutoHardwareCompressionPoor(VideoOptimiserOptions options, VideoOptimiserPlan plan, VideoQualitySearchResult search)
    {
        if (!plan.AutoSelectedHardware || plan.SoftwareFallback is null || options.AutoHardwareMaxSourceBitrateRatio <= 0)
        {
            return false;
        }

        if (EstimateSourceBitrateKbps(plan.SourceProbe) is not int source || source <= 0)
        {
            return false;
        }

        var predicted = search.PredictedBitrateKbps / Math.Max(1.0, options.QualitySearchSampleBitrateInflation);
        return predicted > source * options.AutoHardwareMaxSourceBitrateRatio;
    }

    private VideoOptimiserPlan SwitchToSoftware(VideoOptimiserPlan plan)
    {
        var software = plan.SoftwareFallback!;
        return plan with
        {
            Encoder = software,
            SoftwareFallback = null,
            UseHardwareAcceleration = false,
            AutoSelectedHardware = false,
            FiltersBeforeZeroCopy = null,
            VideoCodecArguments = BuildVideoCodecArguments(_options, software, plan.AggressiveQuality, plan.LookaheadFrames, plan.SourceProbe)
        };
    }

    /// <summary>
    /// Frame decimation (<c>mpdecimate</c>) is a CPU filter, so with it in the chain every frame a GPU decoder produces is
    /// copied back to system memory, filtered, converted and uploaded again, which costs a GPU encode 2-4x of its speed.
    /// The sampled windows measured how many frames it would actually drop; when that is almost none (camera, phone and
    /// game footage), the filter is dropped and the frames stay on the GPU. Only for encoders that decode into GPU memory.
    /// </summary>
    internal VideoOptimiserPlan ApplyZeroCopyGate(VideoOptimiserPlan plan, VideoQualitySearchResult search)
    {
        if (!plan.UseHardwareAcceleration
            || string.IsNullOrEmpty(plan.Encoder.HardwareOutputFormat)
            || search.DuplicateFrameRatio is not double duplicates
            || duplicates >= _options.ZeroCopyMaxDuplicateFrameRatio
            || plan.RequiresFiltersBeyondDecimation
            || !plan.Filters.Any(filter => filter.StartsWith("mpdecimate", StringComparison.Ordinal)))
        {
            return plan;
        }

        Log.Info($"Frame decimation would drop {duplicates:P1} of frames; skipping it to keep the GPU pipeline zero-copy.");
        return plan with
        {
            Filters = Array.Empty<string>(),
            FrameDecimation = FrameDecimationPlan.Disabled,
            FiltersBeforeZeroCopy = plan.Filters
        };
    }

    /// <summary>
    /// The same GPU encode with the plainest profile and the original filter chain: what runs when the tuned or zero-copy
    /// attempt is refused, before giving up on the GPU altogether. Null when it would be identical to what already failed.
    /// </summary>
    internal static VideoOptimiserPlan? BuildConservativeHardwarePlan(VideoOptimiserOptions options, VideoOptimiserPlan plan)
    {
        if (!plan.UseHardwareAcceleration || !plan.Encoder.UseHardwareEncoder)
        {
            return null;
        }

        var safeArguments = ConservativeHardwareArguments(plan.Encoder);
        var argumentsChanged = !safeArguments.SequenceEqual(plan.Encoder.AdditionalArguments);
        if (!argumentsChanged && plan.FiltersBeforeZeroCopy is null)
        {
            return null;
        }

        var encoder = plan.Encoder with { AdditionalArguments = safeArguments };
        return plan with
        {
            Encoder = encoder,
            Filters = plan.FiltersBeforeZeroCopy ?? plan.Filters,
            FiltersBeforeZeroCopy = null,
            VideoCodecArguments = BuildVideoCodecArguments(options, encoder, plan.AggressiveQuality, plan.LookaheadFrames, plan.SourceProbe)
        };
    }

    internal static IReadOnlyList<string> ConservativeHardwareArguments(VideoEncoderSelection encoder)
    {
        var isNvenc = encoder.VideoEncoder.EndsWith("_nvenc", StringComparison.Ordinal);
        var isQsv = encoder.VideoEncoder.EndsWith("_qsv", StringComparison.Ordinal);
        if (!isNvenc && !isQsv)
        {
            return encoder.AdditionalArguments;
        }

        // Keep only what the output needs (the hvc1 tag); everything else is performance tuning that a driver may refuse.
        var result = new List<string>();
        if (isNvenc)
        {
            result.AddRange(new[] { "-preset", "p5", "-tune", "hq" });
        }

        for (var i = 0; i + 1 < encoder.AdditionalArguments.Count; i++)
        {
            if (encoder.AdditionalArguments[i].Equals("-tag:v", StringComparison.Ordinal))
            {
                result.Add(encoder.AdditionalArguments[i]);
                result.Add(encoder.AdditionalArguments[i + 1]);
            }
        }

        return result;
    }

    /// <summary>
    /// The encoder at a quantiser picked by the perceptual search. GPU encoders switch from their bitrate target to
    /// constant quality, otherwise the searched value would be ignored.
    /// </summary>
    internal static VideoEncoderSelection WithSearchedQuality(VideoEncoderSelection encoder, int quality)
        => encoder.UseHardwareEncoder
            ? encoder with { Quality = quality, TargetBitrateKbps = null, ConstantQuality = true }
            : encoder with { Quality = quality };

    /// <summary>True when the sampled encode would not be meaningfully smaller than the source's own video stream.</summary>
    private bool ShouldSkipEfficientSource(VideoOptimiserPlan plan, VideoQualitySearchResult search)
    {
        // Frame decimation is on by default and is already in the sampled encodes, so only other filters (scaling,
        // fps caps) make the sample-vs-source bitrate comparison meaningless. Counting decimation here disabled this
        // early-out for nearly every video, which then spent a full encode on a result it threw away.
        if (!plan.RequireSizeReduction || plan.RequiresFiltersBeyondDecimation || plan.PlaybackSpeedFactor.HasValue)
        {
            return false;
        }

        // Same container, or at least the same codec (re-wrapping a stream that is already efficient must not
        // re-encode it into something bigger).
        var sourceExtension = plan.SourcePath.Extension?.TrimStart('.');
        var sameContainer = string.Equals(sourceExtension, plan.OutputExtension, StringComparison.OrdinalIgnoreCase);
        var sameCodec = plan.SourceProbe?.NormalizedVideoCodec == CodecVocabulary.NormalizeVideo(plan.Encoder.Codec);
        if (!sameContainer && !sameCodec)
        {
            return false;
        }

        var sourceKbps = EstimateSourceBitrateKbps(plan.SourceProbe);
        if (sourceKbps is not int source || source <= 0)
        {
            return false;
        }

        var skip = IsSampledBitrateTooHigh(search.PredictedBitrateKbps, source, _options.QualitySearchSkipRatio);
        Log.Info($"Efficient-source check for {plan.SourcePath.Name}: sampled {search.PredictedBitrateKbps:0} kbps vs source {source} kbps = {search.PredictedBitrateKbps / source:0.00}x (skip at {_options.QualitySearchSkipRatio:0.00}x): {(skip ? "skipping" : "encoding")}");
        return skip;
    }

    /// <summary>True when the sampled encode costs at least <paramref name="ratio"/> times the source's bitrate.</summary>
    internal static bool IsSampledBitrateTooHigh(double sampledKbps, double sourceKbps, double ratio)
        => sourceKbps > 0 && sampledKbps >= sourceKbps * ratio;

    private async Task<OptimisationResult> RunRemuxOptimisationAsync(OptimisationRequest request, VideoOptimiserPlan plan, OptimiserExecutionContext context, CancellationToken cancellationToken)
    {
        context.ReportProgress(5, "Preparing remux");
        var tempOutput = FilePath.TempFile("squish-remux", plan.OutputExtension, addUniqueSuffix: true);
        tempOutput.EnsureParentDirectoryExists();

        try
        {
            var toolchainResult = await _toolchain.RemuxAsync(plan, tempOutput, context, cancellationToken).ConfigureAwait(false);
            if (!toolchainResult.Success)
            {
                return OptimisationResult.Failure(request.RequestId, toolchainResult.ErrorMessage ?? "Remux failed");
            }

            var outputPlan = OptimisedOutputPlanner.Plan(plan.SourcePath, plan.OutputExtension, request.Metadata, BuildCopyOutputPath);
            var finalOutput = outputPlan.Destination;
            finalOutput.EnsureParentDirectoryExists();
            var sourceTimes = CaptureTimestamps(plan.SourcePath, plan.PreserveTimestamps);
            SafeFileWriter.CopyOver(tempOutput.Value, finalOutput.Value);
            ApplyTimestamps(sourceTimes, finalOutput);

            if (outputPlan.RequiresSourceDeletion(plan.SourcePath))
            {
                TryDelete(plan.SourcePath);
            }

            var message = plan.Remux.Reason == RemuxReason.ContainerNormalisation
                ? $"Remuxed to .{plan.OutputExtension}"
                : "Skipped transcode (already optimal)";
            context.ReportProgress(100, message);
            return new OptimisationResult(request.RequestId, OptimisationStatus.Succeeded, finalOutput, message);
        }
        finally
        {
            TryDelete(tempOutput);
        }
    }

    private async Task<OptimisationResult> RunAnimatedOptimisationAsync(OptimisationRequest request, VideoOptimiserPlan plan, OptimiserExecutionContext context, CancellationToken cancellationToken)
    {
        context.ReportProgress(5, plan.AnimatedFormat switch
        {
            AnimatedExportFormat.Apng => "Preparing APNG export",
            AnimatedExportFormat.AnimatedWebp => "Preparing WebP export",
            _ => "Preparing GIF export"
        });

        var tempOutput = FilePath.TempFile("squish-anim", $".{plan.OutputExtension}", addUniqueSuffix: true);
        tempOutput.EnsureParentDirectoryExists();

        try
        {
            var toolchainResult = await _toolchain.ConvertToAnimatedAsync(plan, tempOutput, context, cancellationToken).ConfigureAwait(false);

            if (!toolchainResult.Success)
            {
                return OptimisationResult.Failure(request.RequestId, toolchainResult.ErrorMessage ?? "Animated export failed");
            }

            if (!File.Exists(tempOutput.Value))
            {
                return OptimisationResult.Failure(request.RequestId, "Animated export produced no output file");
            }

            var outputPlan = OptimisedOutputPlanner.Plan(plan.SourcePath, plan.OutputExtension, request.Metadata, BuildCopyOutputPath);
            var finalOutput = outputPlan.Destination;
            finalOutput.EnsureParentDirectoryExists();
            var originalSize = SafeFileSize(plan.SourcePath);
            var optimisedSize = SafeFileSize(tempOutput);

            var sourceTimes = CaptureTimestamps(plan.SourcePath, plan.PreserveTimestamps);
            SafeFileWriter.CopyOver(tempOutput.Value, finalOutput.Value);
            ApplyTimestamps(sourceTimes, finalOutput);

            if (outputPlan.RequiresSourceDeletion(plan.SourcePath))
            {
                TryDelete(plan.SourcePath);
            }

            var message = DescribeImprovement(originalSize, optimisedSize, plan, isGif: plan.AnimatedFormat == AnimatedExportFormat.Gif);
            context.ReportProgress(100, message);
            return new OptimisationResult(request.RequestId, OptimisationStatus.Succeeded, finalOutput, message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Error($"Animated export failed: {ex.Message}");
            return OptimisationResult.Failure(request.RequestId, ex.Message);
        }
        finally
        {
            TryDelete(tempOutput);
        }
    }

    private static FilePath BuildOutputPath(VideoOptimiserPlan plan) => BuildCopyOutputPath(plan.SourcePath, plan.OutputExtension);

    private static FilePath BuildCopyOutputPath(FilePath source, string extension)
    {
        var stem = source.Stem;
        if (!stem.EndsWith(".squish", StringComparison.OrdinalIgnoreCase))
        {
            stem += ".squish";
        }

        var fileName = $"{stem}.{extension}";
        return source.Parent.Append(fileName);
    }

    private static string DescribeImprovement(long originalSize, long optimisedSize, VideoOptimiserPlan plan, bool isGif = false)
    {
        if (optimisedSize <= 0)
        {
            return isGif ? "Created GIF" : "Optimised";
        }

        if (originalSize <= 0)
        {
            return isGif ? "Created GIF" : "Optimised";
        }

        var diff = originalSize - optimisedSize;
        var summary = $"{originalSize.HumanSize()} → {optimisedSize.HumanSize()}";

        string DescribeDelta()
        {
            if (diff > 0)
            {
                return $"Saved {diff.HumanSize()} ({summary})";
            }

            if (diff < 0)
            {
                return $"Larger by {Math.Abs(diff).HumanSize()} ({summary})";
            }

            return $"No size change ({summary})";
        }

        if (diff <= 0 && plan.RequireSizeReduction)
        {
            var descriptor = DescribeDelta();
            return isGif ? $"GIF ready – {descriptor}" : descriptor;
        }

        var successDescriptor = DescribeDelta();
        return isGif ? $"GIF ready – {successDescriptor}" : successDescriptor;
    }

    private readonly record struct FileTimes(DateTime CreationUtc, DateTime LastWriteUtc);

    /// <summary>
    /// Reads the source's timestamps. Must run before the optimised file is copied to its destination, because with
    /// "replace originals" the destination is the source and the copy overwrites its times.
    /// </summary>
    private static FileTimes? CaptureTimestamps(FilePath source, bool preserve)
    {
        if (!preserve)
        {
            return null;
        }

        try
        {
            var sourceInfo = new FileInfo(source.Value);
            return sourceInfo.Exists ? new FileTimes(sourceInfo.CreationTimeUtc, sourceInfo.LastWriteTimeUtc) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void ApplyTimestamps(FileTimes? times, FilePath destination)
    {
        if (times is not { } captured)
        {
            return;
        }

        try
        {
            File.SetCreationTimeUtc(destination.Value, captured.CreationUtc);
            File.SetLastWriteTimeUtc(destination.Value, captured.LastWriteUtc);
        }
        catch
        {
            // timestamp preservation is best-effort only.
        }
    }

    private static long SafeFileSize(FilePath path)
    {
        try
        {
            return File.Exists(path.Value) ? new FileInfo(path.Value).Length : 0L;
        }
        catch
        {
            return 0L;
        }
    }

    private static void TryDelete(FilePath path)
    {
        try
        {
            if (File.Exists(path.Value))
            {
                File.Delete(path.Value);
            }
        }
        catch
        {
            // ignore cleanup failures
        }
    }

    private static VideoOptimiserPlan BuildPlan(OptimisationRequest request, VideoOptimiserOptions options, VideoProbeInfo? probeInfo, double? duplicateFrameRatio = null)
    {
        var metadata = request.Metadata;
        var mode = ParseMode(metadata, options);
        var forceMp4 = ReadBool(metadata, "video.forceMp4") ?? options.ForceMp4;
        var removeAudio = ReadBool(metadata, "video.removeAudio") ?? options.RemoveAudio;
        var capFps = ReadBool(metadata, "video.capFps") ?? options.CapFps;
        var targetFps = Math.Max(options.MinFps, ReadInt(metadata, "video.targetFps") ?? options.TargetFps);
        var playbackSpeed = ReadDouble(metadata, "video.playbackSpeed");
        var maxWidth = ReadInt(metadata, "video.maxWidth");
        var maxHeight = ReadInt(metadata, "video.maxHeight");
        var aggressive = ReadBool(metadata, OptimisationMetadata.VideoAggressive) ?? options.AggressiveQuality;
        var gifWidth = ReadInt(metadata, "video.gifMaxWidth") ?? options.GifMaxWidth;
        var gifFps = ReadInt(metadata, "video.gifFps") ?? options.GifFps;
        var gifQuality = ReadInt(metadata, "video.gifQuality") ?? options.GifQuality;
        var requestedExtension = ReadString(metadata, "video.extension") ?? request.SourcePath.Extension ?? options.DefaultVideoExtension;
        requestedExtension = string.IsNullOrWhiteSpace(requestedExtension)
            ? options.DefaultVideoExtension
            : requestedExtension.Trim().TrimStart('.');

        var encoderPreset = ParseEncoderPreset(metadata, options.EncoderPreset);

        var codecOverride = ParseCodec(ReadString(metadata, "video.codec"));

        if (options.EnableFormatSpecificTuning && probeInfo?.Video is not null)
        {
            ApplyFormatSpecificHeuristics(request, probeInfo, options, ref forceMp4, ref requestedExtension, ref codecOverride, aggressive);
        }

        var animatedFormat = DetermineAnimatedFormat(mode, metadata, options);
        var hardware = options.HardwareOverride ?? VideoHardwareDetector.Detect(options.FfmpegPath, options.ProbeHardwareCapabilities);
        var autoPrefersHardware = DecideAutoHardware(options, hardware, encoderPreset, mode, probeInfo, capFps, targetFps, maxWidth, maxHeight, playbackSpeed, duplicateFrameRatio);
        var encoderSelection = SelectEncoder(options, hardware, aggressive, forceMp4, requestedExtension, codecOverride, encoderPreset, probeInfo, autoPrefersHardware);
        // "GPU · Constant quality" means fixed quantisers. A bitrate target would replace them (the bitrate branch of
        // BuildVideoCodecArguments never emits the preset's -rc cqp), which is what happened whenever the quality search
        // did not run, e.g. for clips under four seconds. The other presets are bitrate-driven by design.
        if (encoderPreset != VideoEncoderPreset.GpuCqp || !encoderSelection.UseHardwareEncoder)
        {
            encoderSelection = ApplyHardwareBitrateTarget(options, encoderSelection, probeInfo);
        }

        var outputExtension = mode == VideoOptimiserMode.Gif
            ? ResolveAnimatedExtension(animatedFormat)
            : ResolveVideoExtension(encoderSelection, requestedExtension, forceMp4);

        var frameDecimation = BuildFrameDecimationPlan(options, ReadBool(metadata, "video.frameDecimation"), mode);
        // Capping must never *raise* the frame rate: `fps=60` on a 30 fps clip duplicates every frame, doubling encode
        // time and bitrate. Only cap when the probe proves the source is faster than the cap.
        var sourceFps = probeInfo?.Video?.FrameRate;
        var capRequestedExplicitly = ReadInt(metadata, "video.targetFps").HasValue || ReadBool(metadata, "video.capFps") == true;
        var effectiveCapFps = capFps && (capRequestedExplicitly || (sourceFps is double measured && measured > targetFps + 0.5));
        var filters = BuildFilters(maxWidth, maxHeight, playbackSpeed, options.EnforceEvenDimensions, effectiveCapFps, targetFps, frameDecimation, probeInfo?.Video);

        var lookahead = DetermineLookahead(options, encoderSelection);
        var useTwoPass = ShouldUseTwoPass(options, encoderSelection, aggressive, probeInfo);

        var audioPlan = BuildAudioPlan(metadata, options, removeAudio, outputExtension, encoderSelection, probeInfo, playbackSpeed);
        var softwareFallback = encoderSelection.UseHardwareEncoder
            ? CreateSoftwareSelection(options, encoderSelection.Codec, aggressive, forceMp4, requestedExtension, probeInfo)
            : null;

        var videoCodecArgs = BuildVideoCodecArguments(options, encoderSelection, aggressive, lookahead, probeInfo);

        var plan = new VideoOptimiserPlan(
            request.SourcePath,
            mode,
            outputExtension,
            forceMp4,
            audioPlan.RemoveAudio,
            effectiveCapFps,
            targetFps,
            playbackSpeed,
            maxWidth,
            maxHeight,
            filters,
            encoderSelection.UseHardwareEncoder,
            aggressive,
            options.StripMetadata,
            options.PreserveTimestamps,
            options.RequireSmallerSize,
            gifWidth,
            gifFps,
            gifQuality,
            encoderSelection,
            softwareFallback,
            videoCodecArgs,
            audioPlan,
            frameDecimation,
            animatedFormat,
            useTwoPass,
            lookahead,
            options.EnableSceneCutAwareBitrate && encoderSelection.SceneCutAware,
            probeInfo,
            RemuxPlan.Disabled);

        // Subtitles are timed against the original media, so they cannot follow a speed change (the video is retimed
        // with setpts, the text is not) and animated exports have no subtitle track at all.
        if (mode != VideoOptimiserMode.Gif && !IsEffectiveSpeedChange(playbackSpeed) && probeInfo is not null)
        {
            plan = plan with { Subtitles = SubtitlePlan.For(probeInfo.SubtitleCodecs, outputExtension) };
        }

        if (autoPrefersHardware && encoderSelection.UseHardwareEncoder)
        {
            plan = plan with { AutoSelectedHardware = true };
        }

        if (options.EnableContainerAwareRemux)
        {
            var remux = DetermineRemuxPlan(plan, options, probeInfo);
            plan = plan with { Remux = remux };
        }

        return plan;
    }

    /// <summary>
    /// For the "Auto" preset: does this job justify the GPU? Small jobs stay on software SVT-AV1 (smallest files, and the
    /// wait is short); big ones, or any real video on battery, go to the GPU. See <see cref="VideoAutoEncoderPolicy"/>.
    /// </summary>
    private static bool DecideAutoHardware(VideoOptimiserOptions options, VideoHardwareCapabilities hardware, VideoEncoderPreset preset, VideoOptimiserMode mode, VideoProbeInfo? probe, bool capFps, int targetFps, int? maxWidth, int? maxHeight, double? playbackSpeed, double? duplicateFrameRatio)
    {
        if (preset != VideoEncoderPreset.Auto || mode == VideoOptimiserMode.Gif || !options.EnableAdaptiveAutoEncoder || !hardware.HasAnyHardware)
        {
            return false;
        }

        var workload = VideoWorkload.Measure(probe, capFps, targetFps, maxWidth, maxHeight, playbackSpeed);
        if (workload is { } raw && duplicateFrameRatio is > 0)
        {
            workload = new VideoWorkload(raw.TotalMegapixels * (1.0 - duplicateFrameRatio.Value));
        }

        var power = options.PowerStateOverride ?? VideoPowerStatus.Current();
        var decision = VideoAutoEncoderPolicy.Decide(options, hardware, workload, power);
        Log.Info($"Auto encoder: {(decision.UseHardware ? "GPU" : "software")} ({decision.Reason}; power {power}{(duplicateFrameRatio is > 0 ? $"; decimation drops {duplicateFrameRatio:P0}" : string.Empty)})");
        return decision.UseHardware;
    }

    private static VideoEncoderPreset ParseEncoderPreset(IReadOnlyDictionary<string, object?> metadata, VideoEncoderPreset fallback)
    {
        var raw = ReadString(metadata, "video.encoderPreset");
        if (!string.IsNullOrWhiteSpace(raw) && Enum.TryParse<VideoEncoderPreset>(raw, ignoreCase: true, out var preset))
        {
            return preset;
        }

        return fallback;
    }

    private static void ApplyFormatSpecificHeuristics(OptimisationRequest request, VideoProbeInfo probeInfo, VideoOptimiserOptions options, ref bool forceMp4, ref string requestedExtension, ref VideoCodec? codecOverride, bool aggressive)
    {
        var sourceExtension = request.SourcePath.Extension?.TrimStart('.').ToLowerInvariant() ?? string.Empty;
        var codec = probeInfo.NormalizedVideoCodec;

        if (string.Equals(sourceExtension, "webm", StringComparison.OrdinalIgnoreCase) || codec == "vp9")
        {
            forceMp4 = false;
            requestedExtension = "webm";
            codecOverride ??= VideoCodec.Vp9;
            return;
        }

        if (codec is "prores" or "dnx")
        {
            forceMp4 = false;
            if (!string.IsNullOrWhiteSpace(sourceExtension))
            {
                requestedExtension = sourceExtension;
            }
            codecOverride ??= aggressive ? VideoCodec.Av1 : VideoCodec.Hevc;
        }
    }

    private static RemuxPlan DetermineRemuxPlan(VideoOptimiserPlan plan, VideoOptimiserOptions options, VideoProbeInfo? probeInfo)
    {
        if (plan.Mode == VideoOptimiserMode.Gif || probeInfo?.Video is null)
        {
            return RemuxPlan.Disabled;
        }

        if (plan.RequiresFilters || plan.FrameDecimation.Enabled || plan.PlaybackSpeedFactor.HasValue)
        {
            return RemuxPlan.Disabled;
        }

        if (plan.RemoveAudio || !plan.Audio.CopyStream || plan.Audio.NormalizeLoudness)
        {
            return RemuxPlan.Disabled;
        }

        var targetExtension = plan.OutputExtension.Trim().ToLowerInvariant();
        var sourceExtension = plan.SourcePath.Extension?.TrimStart('.').ToLowerInvariant() ?? string.Empty;
        var videoCodec = probeInfo.NormalizedVideoCodec;
        var audioCodec = probeInfo.NormalizedAudioCodec;

        if (!IsCopyCompatible(targetExtension, videoCodec, audioCodec))
        {
            return RemuxPlan.Disabled;
        }

        var containerChanged = !string.Equals(targetExtension, sourceExtension, StringComparison.OrdinalIgnoreCase);
        if (!containerChanged && !ShouldSkipTranscodeForSavings(plan, probeInfo, options))
        {
            return RemuxPlan.Disabled;
        }

        return new RemuxPlan(true, containerChanged ? RemuxReason.ContainerNormalisation : RemuxReason.MinimalSavings);
    }

    private static bool ShouldSkipTranscodeForSavings(VideoOptimiserPlan plan, VideoProbeInfo probeInfo, VideoOptimiserOptions options)
    {
        if (options.MinimumSavingsPercentBeforeReencode <= 0)
        {
            return false;
        }

        var targetCodec = CodecVocabulary.NormalizeVideo(plan.Encoder.Codec);
        var sameCodec = string.Equals(targetCodec, probeInfo.NormalizedVideoCodec, StringComparison.OrdinalIgnoreCase);
        if (!sameCodec)
        {
            return false;
        }

        return !plan.RequiresFilters
            && !plan.FrameDecimation.Enabled
            && !plan.PlaybackSpeedFactor.HasValue
            && !plan.RemoveAudio
            && plan.Audio.CopyStream
            && !plan.Audio.NormalizeLoudness;
    }

    private static bool IsCopyCompatible(string container, string videoCodec, string audioCodec)
    {
        return container switch
        {
            "mp4" or "m4v" => (videoCodec is "h264" or "hevc") && (string.IsNullOrEmpty(audioCodec) || audioCodec == "aac"),
            "mov" => videoCodec is "h264" or "hevc" or "prores" or "dnx",
            "mkv" => !string.IsNullOrEmpty(videoCodec),
            "webm" => (videoCodec is "vp9" or "vp8") && (string.IsNullOrEmpty(audioCodec) || audioCodec is "opus" or "vorbis"),
            _ => false
        };
    }

    private static IReadOnlyList<string> BuildFilters(int? maxWidth, int? maxHeight, double? playbackSpeed, bool enforceEven, bool capFps, int targetFps, FrameDecimationPlan frameDecimation, VideoStreamInfo? sourceVideo = null)
    {
        var filters = new List<string>();

        // Combing artefacts must not be baked into a progressive encode. send_frame keeps the frame rate unchanged.
        if (sourceVideo?.IsInterlaced == true)
        {
            filters.Add("bwdif=mode=send_frame:parity=auto:deint=interlaced");
        }

        if (frameDecimation.Enabled)
        {
            filters.Add($"mpdecimate=hi={frameDecimation.HighThreshold.ToInvariantString()}:lo={frameDecimation.LowThreshold.ToInvariantString()}:max={frameDecimation.MaxDurationDifference.ToInvariantString()}");
        }

        if (maxWidth.HasValue || maxHeight.HasValue)
        {
            // A cap only ever shrinks: min(iw, cap) keeps a 400x300 clip from being scaled up to fill a 720 box, and a
            // missing bound is simply the source size. force_divisible_by keeps the result encodable (even sides).
            var width = maxWidth.HasValue ? $"'min(iw,{EnsureEven(maxWidth.Value, enforceEven)})'" : "iw";
            var height = maxHeight.HasValue ? $"'min(ih,{EnsureEven(maxHeight.Value, enforceEven)})'" : "ih";
            var divisible = enforceEven ? ":force_divisible_by=2" : string.Empty;
            filters.Add($"scale=w={width}:h={height}:force_original_aspect_ratio=decrease{divisible}");
        }
        else if (enforceEven && sourceVideo is { Width: int sourceWidth, Height: int sourceHeight } && (sourceWidth % 2 != 0 || sourceHeight % 2 != 0))
        {
            // yuv420p needs even sides; an odd-sized crop (screen recordings) would otherwise fail to encode at all.
            // Cropping the stray row/column loses a pixel line without resampling anything.
            filters.Add("crop=trunc(iw/2)*2:trunc(ih/2)*2:0:0");
        }

        if (IsEffectiveSpeedChange(playbackSpeed))
        {
            var factor = playbackSpeed!.Value.ToString(CultureInfo.InvariantCulture);
            filters.Add($"setpts=PTS/{factor}");
        }

        if (capFps && targetFps > 0)
        {
            filters.Add($"fps={targetFps}");
        }

        return filters;
    }

    private static string EnsureEven(int value, bool enforceEven)
    {
        return enforceEven ? value.EvenInt().ToInvariantString() : value.ToInvariantString();
    }

    private static VideoCodec? ParseCodec(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "h264" or "avc" => VideoCodec.H264,
            "h265" or "hevc" => VideoCodec.Hevc,
            "av1" => VideoCodec.Av1,
            "vp9" => VideoCodec.Vp9,
            _ => null
        };
    }

    private static AnimatedExportFormat DetermineAnimatedFormat(VideoOptimiserMode mode, IReadOnlyDictionary<string, object?> metadata, VideoOptimiserOptions options)
    {
        if (mode != VideoOptimiserMode.Gif)
        {
            return AnimatedExportFormat.Gif;
        }

        var requested = ReadString(metadata, "video.animatedFormat") ?? ReadString(metadata, "video.animated") ?? ReadString(metadata, "video.gifFormat");
        if (requested is not null && TryParseAnimatedFormat(requested, out var parsed))
        {
            return parsed;
        }

        if (options.PreferAnimatedWebpForHighQuality && (ReadBool(metadata, OptimisationMetadata.VideoAggressive) ?? options.AggressiveQuality))
        {
            return AnimatedExportFormat.AnimatedWebp;
        }

        return options.PreferredAnimatedExport;
    }

    private static bool TryParseAnimatedFormat(string value, out AnimatedExportFormat format)
    {
        format = AnimatedExportFormat.Gif;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        switch (value.Trim().ToLowerInvariant())
        {
            case "gif":
            case "animated-gif":
                format = AnimatedExportFormat.Gif;
                return true;
            case "apng":
                format = AnimatedExportFormat.Apng;
                return true;
            case "webp":
            case "animated-webp":
                format = AnimatedExportFormat.AnimatedWebp;
                return true;
            default:
                return false;
        }
    }

    private static string ResolveAnimatedExtension(AnimatedExportFormat format) => format switch
    {
        AnimatedExportFormat.Apng => "apng",
        AnimatedExportFormat.AnimatedWebp => "webp",
        _ => "gif"
    };

    private static string ResolveVideoExtension(VideoEncoderSelection selection, string requested, bool forceMp4)
    {
        if (forceMp4)
        {
            return "mp4";
        }

        if (string.IsNullOrWhiteSpace(requested))
        {
            return selection.ContainerExtension;
        }

        var candidate = requested.Trim().ToLowerInvariant();
        return IsCodecCompatibleWithExtension(selection.Codec, candidate)
            ? candidate
            : selection.ContainerExtension;
    }

    private static bool IsCodecCompatibleWithExtension(VideoCodec codec, string extension)
    {
        return extension switch
        {
            "mp4" or "m4v" => codec is VideoCodec.H264 or VideoCodec.Hevc or VideoCodec.Av1,
            "mov" => codec is VideoCodec.H264 or VideoCodec.Hevc,
            "mkv" => true,
            "webm" => codec == VideoCodec.Vp9,
            _ => true
        };
    }

    private static FrameDecimationPlan BuildFrameDecimationPlan(VideoOptimiserOptions options, bool? overrideValue, VideoOptimiserMode mode)
    {
        if (mode == VideoOptimiserMode.Gif)
        {
            return FrameDecimationPlan.Disabled;
        }

        var enabled = overrideValue ?? options.EnableFrameDecimation;
        return enabled
            ? new FrameDecimationPlan(true, options.FrameDecimationHighThreshold, options.FrameDecimationLowThreshold, options.FrameDecimationMaxDifference)
            : FrameDecimationPlan.Disabled;
    }

    private static int? DetermineLookahead(VideoOptimiserOptions options, VideoEncoderSelection encoderSelection)
    {
        if (!options.EnableSceneCutAwareBitrate)
        {
            return null;
        }

        if (encoderSelection.SuggestedLookaheadFrames <= 0)
        {
            return null;
        }

        var baseline = encoderSelection.UseHardwareEncoder ? options.HardwareLookaheadFrames : options.SoftwareLookaheadFrames;
        return Math.Max(0, Math.Min(baseline, encoderSelection.SuggestedLookaheadFrames));
    }

    private static bool ShouldUseTwoPass(VideoOptimiserOptions options, VideoEncoderSelection selection, bool aggressive, VideoProbeInfo? probeInfo)
    {
        if (!options.EnableTwoPassEncoding || selection.UseHardwareEncoder || !selection.SupportsTwoPass)
        {
            return false;
        }

        // x264/x265/SVT-AV1 in CRF mode gain nothing from a first pass (it just doubles the encode time); only
        // libvpx-vp9 uses the pass-1 statistics to allocate bits better in constant-quality mode.
        if (selection.Codec != VideoCodec.Vp9)
        {
            return false;
        }

        if (options.TwoPassMinimumDurationSeconds > 0
            && probeInfo?.DurationSeconds is double duration
            && duration < options.TwoPassMinimumDurationSeconds)
        {
            return false;
        }

        return selection.SuggestTwoPass || aggressive;
    }

    private static VideoOptimiserMode ParseMode(IReadOnlyDictionary<string, object?> metadata, VideoOptimiserOptions options)
    {
        if (ReadString(metadata, "video.mode") is { } value && options.GifTriggers.Any(trigger => trigger.Equals(value, StringComparison.OrdinalIgnoreCase)))
        {
            return VideoOptimiserMode.Gif;
        }
        return VideoOptimiserMode.Video;
    }

    private static AudioPlan BuildAudioPlan(IReadOnlyDictionary<string, object?> metadata, VideoOptimiserOptions options, bool removeAudio, string outputExtension, VideoEncoderSelection encoder, VideoProbeInfo? probe, double? playbackSpeed = null)
    {
        if (removeAudio)
        {
            return AudioPlan.Remove;
        }

        var codecOverride = ReadString(metadata, "video.audioCodec")?.Trim();
        var bitrate = ReadInt(metadata, "video.audioBitrate") ?? options.AudioTargetBitrateKbps;
        var channels = ReadInt(metadata, "video.audioChannels") ?? options.AudioDownmixChannels;
        var normalize = ReadBool(metadata, "video.audioNormalize") ?? options.EnableAudioNormalization;

        // The video is retimed with setpts, so the audio has to be retimed by the same factor or the two drift apart.
        // That needs a filter, which a stream copy cannot apply - it overrides even an explicit "copy".
        var tempo = IsEffectiveSpeedChange(playbackSpeed) ? playbackSpeed : null;

        if (tempo is null && codecOverride is not null && codecOverride.Equals("copy", StringComparison.OrdinalIgnoreCase) && !normalize)
        {
            return AudioPlan.Copy;
        }

        var targetEncoder = DetermineAudioEncoder(outputExtension, codecOverride, options);
        if (tempo is not null && codecOverride is not null && codecOverride.Equals("copy", StringComparison.OrdinalIgnoreCase))
        {
            targetEncoder = DetermineAudioEncoder(outputExtension, null, options);
        }

        var loudness = new LoudnessProfile(options.LoudnessTargetIntegrated, options.LoudnessTargetTruePeak, options.LoudnessTargetLra);

        // Copying is lossless and instant. Re-encoding AAC to AAC (the common phone/screen-recorder case) only adds
        // generation loss and rarely saves anything, so streams that already fit the container are passed through.
        var copyable = tempo is null && codecOverride is null && !normalize && CanCopyAudio(probe, outputExtension, options);
        if (copyable)
        {
            return AudioPlan.Copy;
        }

        // Surround stays surround unless the source is huge; only mono/stereo-incompatible layouts are folded down.
        var effectiveChannels = probe?.Audio?.Channels is int sourceChannels && sourceChannels <= channels ? (int?)null : channels;
        return new AudioPlan(false, false, targetEncoder, bitrate, effectiveChannels, normalize, loudness) { TempoFactor = tempo };
    }

    private static bool IsEffectiveSpeedChange(double? playbackSpeed)
        => playbackSpeed is double factor && factor > 0 && Math.Abs(factor - 1d) > 0.0001;

    /// <summary>
    /// <c>atempo</c> filters for a speed factor. Each instance only accepts 0.5-2.0 on older ffmpeg builds, so larger
    /// changes are chained (4x = 2x then 2x).
    /// </summary>
    internal static IReadOnlyList<string> BuildTempoFilters(double factor)
    {
        var filters = new List<string>();
        while (factor > 2d)
        {
            filters.Add("atempo=2.0");
            factor /= 2d;
        }

        while (factor < 0.5d)
        {
            filters.Add("atempo=0.5");
            factor /= 0.5d;
        }

        filters.Add($"atempo={factor.ToString("0.######", CultureInfo.InvariantCulture)}");
        return filters;
    }

    private static bool CanCopyAudio(VideoProbeInfo? probe, string outputExtension, VideoOptimiserOptions options)
    {
        if (probe?.Audio is null)
        {
            // No probe: stay on the conservative side (MP4 + AAC is what we write by default).
            return probe is null && outputExtension.Equals("mp4", StringComparison.OrdinalIgnoreCase);
        }

        var codec = probe.NormalizedAudioCodec;
        var bitrateKbps = probe.Audio.Bitrate is long bits ? bits / 1000 : 0;
        var channels = probe.Audio.Channels ?? 2;
        var affordable = bitrateKbps <= options.AudioCopyMaxBitrateKbps && channels <= Math.Max(2, options.AudioDownmixChannels);

        return outputExtension.ToLowerInvariant() switch
        {
            "mp4" or "m4v" or "mov" => affordable && codec is "aac" or "mp3" or "opus" or "ac3" or "eac3",
            "webm" => affordable && codec is "opus" or "vorbis",
            // Matroska stream headers often omit the bitrate, which reads as "cheap" above, so the codec must be checked:
            // uncompressed PCM, FLAC, TrueHD and DTS tracks are huge and are meant to be re-encoded, not copied.
            "mkv" => affordable && codec is "aac" or "mp3" or "opus" or "vorbis" or "ac3" or "eac3",
            _ => false
        };
    }

    private static string DetermineAudioEncoder(string extension, string? overrideValue, VideoOptimiserOptions options)
    {
        if (!string.IsNullOrWhiteSpace(overrideValue))
        {
            return overrideValue.Trim().ToLowerInvariant() switch
            {
                "opus" => options.AudioEncoderOpus,
                "aac" or "mp4a" => options.AudioEncoderAac,
                "copy" => options.AudioEncoderAac,
                _ => overrideValue
            };
        }

        return extension.Equals("webm", StringComparison.OrdinalIgnoreCase) ? options.AudioEncoderOpus : options.AudioEncoderAac;
    }

    internal static IReadOnlyList<string> BuildVideoCodecArguments(VideoOptimiserOptions options, VideoEncoderSelection selection, bool aggressive, int? lookahead, VideoProbeInfo? sourceProbe)
    {
        var args = new List<string>();

        var usingBitrateTarget = selection.TargetBitrateKbps.HasValue;

        if (selection.UseHardwareEncoder)
        {
            if (!string.IsNullOrWhiteSpace(selection.HardwareAcceleration))
            {
                args.Add("-hwaccel");
                args.Add(selection.HardwareAcceleration!);
            }

            if (!string.IsNullOrWhiteSpace(selection.HardwareOutputFormat))
            {
                args.Add("-hwaccel_output_format");
                args.Add(selection.HardwareOutputFormat!);
            }

            args.Add("-c:v");
            args.Add(selection.VideoEncoder);

            if (selection.ConstantQuality)
            {
                args.AddRange(HardwareConstantQuality.Arguments(selection, selection.Quality));
            }
            else if (usingBitrateTarget)
            {
                AppendBitrateArguments(args, selection.TargetBitrateKbps!.Value, options);
            }
            else if (selection.RateControlFlag.Equals("-cq", StringComparison.OrdinalIgnoreCase) && !selection.VideoEncoder.EndsWith("_nvenc", StringComparison.Ordinal))
            {
                // "-cq" is an NVENC option; AMF and QSV accept it on the command line and then ignore it, encoding at their
                // default bitrate. Give them their own constant-quality mode instead (CQP / ICQ).
                args.AddRange(HardwareConstantQuality.Arguments(selection, HardwareConstantQuality.FixedQuality(selection)));
            }
            else if (!string.IsNullOrWhiteSpace(selection.RateControlFlag))
            {
                args.Add(selection.RateControlFlag);
                var rateControlValue = selection.RateControlValueOverride ?? selection.Quality.ToInvariantString();
                args.Add(rateControlValue);

                if (selection.RateControlFlag.Equals("-cq", StringComparison.OrdinalIgnoreCase))
                {
                    args.Add("-b:v");
                    args.Add("0");
                }
            }

            if (HardwareConstantQuality.KeyframeInterval(selection, sourceProbe?.Video?.FrameRate) is int keyframes)
            {
                args.Add("-g");
                args.Add(keyframes.ToInvariantString());
            }

            // Look-ahead is an NVENC option; AMF and QSV ignore it, and -sc_threshold is an x264 concept no GPU encoder reads.
            if (lookahead.HasValue && lookahead.Value > 0 && selection.VideoEncoder.EndsWith("_nvenc", StringComparison.Ordinal))
            {
                args.Add("-rc-lookahead");
                args.Add(lookahead.Value.ToInvariantString());
            }
        }
        else
        {
            args.Add("-c:v");
            args.Add(selection.VideoEncoder);

            if (usingBitrateTarget)
            {
                AppendBitrateArguments(args, selection.TargetBitrateKbps!.Value, options);
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(selection.RateControlFlag))
                {
                    args.Add(selection.RateControlFlag);
                    var rateControlValue = selection.RateControlValueOverride ?? selection.Quality.ToInvariantString();
                    args.Add(rateControlValue);
                }
            }

            var speed = GetSoftwarePreset(options, selection.Codec, aggressive);
            switch (selection.Codec)
            {
                case VideoCodec.Vp9:
                    // libvpx has no -preset; "good" quality with cpu-used 1-2 is the sweet spot (cpu-used 0 is ~3x slower for ~1% gain).
                    args.AddRange(new[] { "-deadline", "good", "-cpu-used", speed });
                    break;
                default:
                    args.AddRange(new[] { "-preset", speed });
                    break;
            }

            // Look-ahead and scene-cut tuning are x264 concepts; x265 and SVT-AV1 manage both internally and ignore these flags.
            if (selection.Codec == VideoCodec.H264)
            {
                if (lookahead.HasValue && lookahead.Value > 0)
                {
                    args.Add("-rc-lookahead");
                    args.Add(lookahead.Value.ToInvariantString());
                }

                if (options.EnableSceneCutAwareBitrate && selection.SceneCutAware)
                {
                    args.Add("-sc_threshold");
                    args.Add(options.SceneCutThreshold.ToInvariantString());
                }
            }
        }

        args.Add("-pix_fmt");
        args.Add(selection.PixelFormat);

        if (selection.AdditionalArguments.Count > 0)
        {
            // Profile arguments come last, so in constant-quality mode their own rate control (e.g. GpuCqp's fixed
            // QPs) must not override the searched quantiser.
            args.AddRange(selection.ConstantQuality ? HardwareConstantQuality.WithoutRateControl(selection.AdditionalArguments) : selection.AdditionalArguments);
        }

        AppendColorMetadata(options, sourceProbe, args);

        return args;
    }

    private static void AppendColorMetadata(VideoOptimiserOptions options, VideoProbeInfo? probeInfo, List<string> args)
    {
        if (!options.PreserveColorMetadata)
        {
            return;
        }

        var video = probeInfo?.Video;
        if (video is null)
        {
            return;
        }

        TryAppendColorArgument(args, "-color_range", NormalizeColorRange(video.ColorRange));
        TryAppendColorArgument(args, "-colorspace", NormalizeColorValue(video.ColorSpace));
        TryAppendColorArgument(args, "-color_trc", NormalizeColorValue(video.ColorTransfer));
        TryAppendColorArgument(args, "-color_primaries", NormalizeColorValue(video.ColorPrimaries));
    }

    private static void TryAppendColorArgument(List<string> args, string flag, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || ContainsArgument(args, flag))
        {
            return;
        }

        args.Add(flag);
        args.Add(value);
    }

    private static bool ContainsArgument(List<string> args, string flag)
        => args.Any(token => token.Equals(flag, StringComparison.OrdinalIgnoreCase));

    private static string? NormalizeColorRange(string? range)
    {
        if (string.IsNullOrWhiteSpace(range))
        {
            return null;
        }

        return range.Trim().ToLowerInvariant() switch
        {
            "limited" or "limitedrange" or "tv" => "tv",
            "full" or "fullrange" or "jpeg" or "pc" => "pc",
            _ => range.Trim().ToLowerInvariant()
        };
    }

    private static string? NormalizeColorValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().ToLowerInvariant();
    }

    private static void AppendBitrateArguments(List<string> args, int targetKbps, VideoOptimiserOptions options)
    {
        var maxrate = (int)Math.Max(targetKbps, Math.Round(targetKbps * options.HardwareBitrateMaxrateHeadroom, MidpointRounding.AwayFromZero));
        var bufsize = (int)Math.Max(targetKbps, Math.Round(targetKbps * options.HardwareBitrateBufferMultiplier, MidpointRounding.AwayFromZero));

        args.Add("-b:v");
        args.Add($"{targetKbps}k");
        args.Add("-maxrate");
        args.Add($"{maxrate}k");
        args.Add("-bufsize");
        args.Add($"{bufsize}k");
    }

    private static string GetSoftwarePreset(VideoOptimiserOptions options, VideoCodec codec, bool aggressive) => codec switch
    {
        VideoCodec.Hevc => aggressive ? options.SoftwarePresetHevcAggressive : options.SoftwarePresetHevcGentle,
        VideoCodec.Av1 => aggressive ? options.SoftwarePresetAv1Aggressive : options.SoftwarePresetAv1Gentle,
        VideoCodec.Vp9 => aggressive ? options.SoftwarePresetVp9Aggressive : options.SoftwarePresetVp9Gentle,
        _ => aggressive ? options.SoftwarePresetAggressive : options.SoftwarePresetGentle
    };

    private static VideoEncoderSelection SelectEncoder(VideoOptimiserOptions options, VideoHardwareCapabilities hardware, bool aggressive, bool forceMp4, string requestedExtension, VideoCodec? overrideCodec, VideoEncoderPreset preset, VideoProbeInfo? probe, bool autoPrefersHardware = false)
    {
        var candidates = BuildCodecPriorityList(options, aggressive, requestedExtension, overrideCodec, preset).ToList();

        // "Auto" with adaptive selection is a decision made per job (see DecideAutoHardware); without it, Auto keeps
        // software AV1 whenever ffmpeg has it.
        var adaptiveAuto = preset == VideoEncoderPreset.Auto && options.EnableAdaptiveAutoEncoder;

        // An explicit GPU preset means "encode on the GPU". The priority list leads with AV1, and most GPUs have no AV1
        // encoder, so walking it codec by codec would stop at software SVT-AV1 on the first entry and never reach the
        // HEVC/H.264 hardware encoders the preset was chosen for. Offer every codec to the hardware first. A forced
        // codec (WebM -> VP9, ProRes -> HEVC) keeps its own hardware-then-software order below.
        var gpuPreset = preset is not (VideoEncoderPreset.Auto or VideoEncoderPreset.Cpu) || (adaptiveAuto && autoPrefersHardware);
        if (gpuPreset && overrideCodec is null)
        {
            foreach (var codec in candidates)
            {
                if (TrySelectHardwareEncoder(options, hardware, codec, aggressive, forceMp4, requestedExtension, preset, out var gpuSelection))
                {
                    return gpuSelection;
                }
            }
        }

        foreach (var codec in candidates)
        {
            // Hardware AV1 encoders are far less efficient than SVT-AV1, so the automatic choice stays in software.
            var softwareAv1 = codec == VideoCodec.Av1 && preset == VideoEncoderPreset.Auto && hardware.SupportsSoftwareAv1 && !(adaptiveAuto && autoPrefersHardware);
            if (codec == VideoCodec.Av1 && !hardware.SupportsSoftwareAv1 && preset is VideoEncoderPreset.Auto or VideoEncoderPreset.Cpu)
            {
                continue;
            }

            // An adaptive Auto that chose software must not slip onto the GPU through a forced codec (ProRes -> HEVC).
            var hardwareAllowed = preset != VideoEncoderPreset.Cpu && (!adaptiveAuto || autoPrefersHardware);
            if (hardwareAllowed
                && !softwareAv1
                && TrySelectHardwareEncoder(options, hardware, codec, aggressive, forceMp4, requestedExtension, preset, out var hardwareSelection))
            {
                return hardwareSelection;
            }

            var softwareSelection = CreateSoftwareSelection(options, codec, aggressive, forceMp4, requestedExtension, probe);
            if (softwareSelection is not null)
            {
                return softwareSelection;
            }
        }

        return CreateSoftwareSelection(options, VideoCodec.H264, aggressive, forceMp4, requestedExtension, probe)
            ?? VideoEncoderSelection.Software(VideoCodec.H264, options.SoftwareEncoder, ResolveContainerForCodec(VideoCodec.H264, requestedExtension, forceMp4), "yuv420p", AdjustSoftwareCrf(options.SoftwareCrf, aggressive), Array.Empty<string>(), true, true, options.SoftwareLookaheadFrames, true);
    }

    private static IEnumerable<VideoCodec> BuildCodecPriorityList(VideoOptimiserOptions options, bool aggressive, string requestedExtension, VideoCodec? overrideCodec, VideoEncoderPreset preset)
    {
        var seen = new HashSet<VideoCodec>();
        if (overrideCodec.HasValue)
        {
            seen.Add(overrideCodec.Value);
            yield return overrideCodec.Value;
        }

        // The CPU preset is the compatibility choice (x264/x265) and keeps AV1 for aggressive mode only.
        var defaultToAv1 = options.PreferAv1 && preset != VideoEncoderPreset.Cpu;
        if ((defaultToAv1 || (options.PreferAv1WhenAggressive && aggressive)) && seen.Add(VideoCodec.Av1))
        {
            yield return VideoCodec.Av1;
        }

        if (requestedExtension.Equals("webm", StringComparison.OrdinalIgnoreCase) && options.PreferVp9ForWebm && seen.Add(VideoCodec.Vp9))
        {
            yield return VideoCodec.Vp9;
        }

        if (seen.Add(VideoCodec.Hevc))
        {
            yield return VideoCodec.Hevc;
        }

        if (seen.Add(VideoCodec.H264))
        {
            yield return VideoCodec.H264;
        }

        if (seen.Add(VideoCodec.Vp9))
        {
            yield return VideoCodec.Vp9;
        }

        if (seen.Add(VideoCodec.Av1))
        {
            yield return VideoCodec.Av1;
        }
    }

    private static double? CalculateSavingsPercent(long originalSize, long optimisedSize)
    {
        if (originalSize <= 0 || optimisedSize <= 0 || optimisedSize >= originalSize)
        {
            return null;
        }

        var diff = originalSize - optimisedSize;
        return (diff / (double)originalSize) * 100d;
    }

    private static bool ShouldRetryHardwareSavings(VideoOptimiserOptions options, VideoOptimiserPlan plan, long originalSize, long optimisedSize, int attemptCount)
    {
        if (!plan.UseHardwareAcceleration
            || !plan.RequireSizeReduction
            || plan.Encoder.TargetBitrateKbps is null
            || options.HardwareBitrateRetryLimit <= 0
            || options.HardwareMinimumSavingsPercent <= 0)
        {
            return false;
        }

        if (attemptCount >= options.HardwareBitrateRetryLimit)
        {
            return false;
        }

        var savingsPercent = CalculateSavingsPercent(originalSize, optimisedSize);
        return savingsPercent.HasValue && savingsPercent.Value < options.HardwareMinimumSavingsPercent;
    }

    private static VideoOptimiserPlan? TryCreateTightenedHardwarePlan(VideoOptimiserPlan plan, VideoOptimiserOptions options)
    {
        if (plan.Encoder.TargetBitrateKbps is not int current || current <= options.HardwareBitrateFloorKbps)
        {
            return null;
        }

        var reductionRatio = options.HardwareBitrateRetryReductionRatio;
        if (reductionRatio <= 0 || reductionRatio >= 1)
        {
            reductionRatio = 0.75;
        }

        var next = (int)Math.Round(current * reductionRatio, MidpointRounding.AwayFromZero);
        next = Math.Max(options.HardwareBitrateFloorKbps, next);

        if (next >= current)
        {
            next = Math.Max(options.HardwareBitrateFloorKbps, current - 1);
        }

        if (next <= 0 || next >= current)
        {
            return null;
        }

        var updatedEncoder = plan.Encoder with { TargetBitrateKbps = next };
        var updatedArgs = BuildVideoCodecArguments(options, updatedEncoder, plan.AggressiveQuality, plan.LookaheadFrames, plan.SourceProbe);
        return plan with { Encoder = updatedEncoder, VideoCodecArguments = updatedArgs };
    }

    private static VideoEncoderSelection ApplyHardwareBitrateTarget(VideoOptimiserOptions options, VideoEncoderSelection selection, VideoProbeInfo? probeInfo)
    {
        if (!selection.UseHardwareEncoder)
        {
            return selection;
        }

        var sourceBitrate = EstimateSourceBitrateKbps(probeInfo);
        int target;

        if (sourceBitrate.HasValue && sourceBitrate.Value > 0)
        {
            var scaled = (int)Math.Round(sourceBitrate.Value * options.HardwareBitrateReductionRatio, MidpointRounding.AwayFromZero);
            target = Math.Clamp(scaled, options.HardwareBitrateFloorKbps, options.HardwareBitrateCeilingKbps);
        }
        else
        {
            var fallback = (int)Math.Round(options.HardwareBitrateCeilingKbps * options.HardwareBitrateReductionRatio, MidpointRounding.AwayFromZero);
            target = Math.Clamp(fallback, options.HardwareBitrateFloorKbps, options.HardwareBitrateCeilingKbps);
        }

        return target > 0
            ? selection with { TargetBitrateKbps = target }
            : selection;
    }

    private static int? EstimateSourceBitrateKbps(VideoProbeInfo? probeInfo)
    {
        if (probeInfo is null)
        {
            return null;
        }

        if (probeInfo.Video?.Bitrate is long videoBitrate && videoBitrate > 0)
        {
            return (int)Math.Max(1, videoBitrate / 1000);
        }

        if (probeInfo.ContainerBitrate.HasValue && probeInfo.ContainerBitrate.Value > 0)
        {
            return (int)Math.Max(1, probeInfo.ContainerBitrate.Value / 1000);
        }

        if (probeInfo.ContainerSize.HasValue && probeInfo.ContainerSize.Value > 0 && probeInfo.DurationSeconds is > 0)
        {
            var bitsPerSecond = (probeInfo.ContainerSize.Value * 8d) / probeInfo.DurationSeconds.Value;
            return (int)Math.Max(1, bitsPerSecond / 1000d);
        }

        return null;
    }

    private static bool TrySelectHardwareEncoder(VideoOptimiserOptions options, VideoHardwareCapabilities hardware, VideoCodec codec, bool aggressive, bool forceMp4, string requestedExtension, VideoEncoderPreset preset, out VideoEncoderSelection selection)
    {
        selection = null!;
        if (!options.UseHardwareAcceleration || !hardware.HasAnyHardware || preset == VideoEncoderPreset.Cpu)
        {
            return false;
        }

        var container = ResolveContainerForCodec(codec, requestedExtension, forceMp4);
        // ffmpeg writes HEVC into MP4/MOV as "hev1", which QuickTime, iOS/macOS and the Windows shell refuse to play;
        // "hvc1" is the tag they recognise (the software path already sets it).
        var hevcTag = IsAppleFriendlyContainer(container) ? new[] { "-tag:v", "hvc1" } : Array.Empty<string>();
        int BuildHardwareQuality(VideoCodec targetCodec, int baseline, int offset = 2)
        {
            var adjusted = AdjustHardwareQuality(baseline, aggressive, offset);
            return HardwareRateControlHelper.GetQuality(targetCodec, adjusted, options, aggressive);
        }

        // From RDNA 3 on, AMD's video engine takes decode and encode work from one queue, so decoding there steals time from the
        // encoder: 1080p60 ran 1.8x faster decoded on the CPU. On battery the engine still does both, for a fraction of the energy.
        var onBattery = (options.PowerStateOverride ?? VideoPowerStatus.Current()) is VideoPowerState.Battery or VideoPowerState.BatterySaver;
        var amfDecoder = hardware.SupportsAv1Amf && !onBattery ? null : "d3d11va";

        // NVIDIA's newest silicon has the "ultra high quality" tune; everything else uses plain "hq".
        var nvencTune = hardware.FlagshipAv1Silicon && hardware.SupportsAv1Nvenc ? "uhq" : "hq";

        switch (codec)
        {
            case VideoCodec.H264:
                if (hardware.CanEncodeH264Nvenc)
                {
                    var quality = BuildHardwareQuality(VideoCodec.H264, options.HardwareQuality);
                    selection = VideoEncoderSelection.Hardware(VideoCodec.H264, "h264_nvenc", container, "yuv420p", "cuda", "cuda", quality, NvencProfile(VideoCodec.H264, preset, "hq"), supportsTwoPass: false, suggestedLookahead: 12, sceneCutAware: false);
                    return true;
                }
                if (hardware.CanEncodeH264Amf)
                {
                    var quality = BuildHardwareQuality(VideoCodec.H264, options.HardwareQuality);
                    selection = VideoEncoderSelection.Hardware(VideoCodec.H264, options.HardwareEncoder, container, "yuv420p", amfDecoder, null, quality, AmfProfile(preset), supportsTwoPass: false, suggestedLookahead: 0, sceneCutAware: false);
                    return true;
                }
                if (hardware.CanEncodeH264Qsv)
                {
                    var quality = BuildHardwareQuality(VideoCodec.H264, options.HardwareQuality);
                    selection = VideoEncoderSelection.Hardware(VideoCodec.H264, "h264_qsv", container, "yuv420p", "qsv", null, quality, QsvProfile(preset, Array.Empty<string>()), supportsTwoPass: false, suggestedLookahead: 0, sceneCutAware: false);
                    return true;
                }
                break;
            case VideoCodec.Hevc:
                if (hardware.SupportsHevcNvenc)
                {
                    var quality = BuildHardwareQuality(VideoCodec.Hevc, options.HardwareQualityHevc, 3);
                    selection = VideoEncoderSelection.Hardware(VideoCodec.Hevc, "hevc_nvenc", container, "p010le", "cuda", "cuda", quality, NvencProfile(VideoCodec.Hevc, preset, nvencTune, hevcTag), supportsTwoPass: false, suggestedLookahead: 12, sceneCutAware: false);
                    return true;
                }
                if (hardware.SupportsHevcAmf)
                {
                    var quality = BuildHardwareQuality(VideoCodec.Hevc, options.HardwareQualityHevc, 3);
                    var amdProfile = ResolveAmdHevcProfile(preset);
                    selection = VideoEncoderSelection.Hardware(
                        VideoCodec.Hevc,
                        options.HardwareEncoderHevc,
                        container,
                        "p010le",
                        amfDecoder,
                        null,
                        quality,
                        amdProfile.Arguments.Concat(hevcTag).ToArray(),
                        supportsTwoPass: false,
                        suggestedLookahead: 0,
                        sceneCutAware: false,
                        rateControlFlag: amdProfile.RateControlFlag,
                        rateControlValueOverride: amdProfile.RateControlValueOverride);
                    return true;
                }
                if (hardware.SupportsHevcQsv)
                {
                    var quality = BuildHardwareQuality(VideoCodec.Hevc, options.HardwareQualityHevc, 3);
                    selection = VideoEncoderSelection.Hardware(VideoCodec.Hevc, "hevc_qsv", container, "p010le", "qsv", null, quality, QsvProfile(preset, hevcTag), supportsTwoPass: false, suggestedLookahead: 0, sceneCutAware: false);
                    return true;
                }
                break;
            case VideoCodec.Av1:
                if (hardware.SupportsAv1Nvenc)
                {
                    var quality = BuildHardwareQuality(VideoCodec.Av1, options.HardwareQualityAv1, 4);
                    selection = VideoEncoderSelection.Hardware(VideoCodec.Av1, "av1_nvenc", container, "p010le", "cuda", "cuda", quality, NvencProfile(VideoCodec.Av1, preset, nvencTune), supportsTwoPass: false, suggestedLookahead: 14, sceneCutAware: false);
                    return true;
                }
                if (hardware.SupportsAv1Amf)
                {
                    var quality = BuildHardwareQuality(VideoCodec.Av1, options.HardwareQualityAv1, 4);
                    selection = VideoEncoderSelection.Hardware(VideoCodec.Av1, options.HardwareEncoderAv1, container, "p010le", amfDecoder, null, quality, AmfProfile(preset), supportsTwoPass: false, suggestedLookahead: 0, sceneCutAware: false);
                    return true;
                }
                if (hardware.SupportsAv1Qsv)
                {
                    var quality = BuildHardwareQuality(VideoCodec.Av1, options.HardwareQualityAv1, 4);
                    selection = VideoEncoderSelection.Hardware(VideoCodec.Av1, "av1_qsv", container, "p010le", "qsv", null, quality, QsvProfile(preset, Array.Empty<string>(), adaptiveFrames: false), supportsTwoPass: false, suggestedLookahead: 0, sceneCutAware: false);
                    return true;
                }
                break;
            case VideoCodec.Vp9:
                if (hardware.CanEncodeVp9Qsv)
                {
                    var quality = BuildHardwareQuality(VideoCodec.Vp9, options.HardwareQualityVp9, 4);
                    selection = VideoEncoderSelection.Hardware(VideoCodec.Vp9, "vp9_qsv", container, "yuv420p", "qsv", null, quality, Array.Empty<string>(), supportsTwoPass: false, suggestedLookahead: 0, sceneCutAware: false);
                    return true;
                }
                break;
        }

        return false;
    }

    /// <summary>
    /// NVENC encoder profile. <c>-rc vbr</c> replaces the legacy <c>vbr_hq</c> (gone from current ffmpeg, where the encoder
    /// then refuses to open), and the perceptual extras are what separate a good NVENC file from a poor one at the same
    /// quantiser: quarter-resolution multipass, spatial (and, for H.264/HEVC, temporal) adaptive quantisation, and B-frames
    /// as references. Features a particular chip lacks are switched off by ffmpeg with a warning, not an error.
    /// </summary>
    internal static string[] NvencProfile(VideoCodec codec, VideoEncoderPreset preset, string tune, IEnumerable<string>? extra = null)
    {
        var simple = preset == VideoEncoderPreset.GpuSimple;
        var args = new List<string>
        {
            "-preset", simple ? "p4" : "p7",
            "-tune", tune,
            "-rc", "vbr",
            "-multipass", simple ? "disabled" : "qres",
            "-spatial-aq", "1",
            "-b_ref_mode", "middle"
        };

        if (codec != VideoCodec.Av1)
        {
            args.AddRange(new[] { "-temporal-aq", "1" });
        }

        if (extra is not null)
        {
            args.AddRange(extra);
        }

        return args.ToArray();
    }

    /// <summary>
    /// AMF profile for H.264 and AV1 (HEVC has its own, see <see cref="ResolveAmdHevcProfile"/>). Deliberately without
    /// pre-analysis: it makes AMF load an ML runtime, ran about 3x slower on RDNA 4, and stalled outright with AV1. Nor
    /// <c>-aq_mode caq</c> for AV1: it shrinks the file at a given quantiser (by 27-35%) but lowers the quality at that
    /// quantiser too, and at equal SSIMULACRA2 it came out larger on 2 of 3 real clips (Sintel +56%, Jellyfish +23%).
    /// </summary>
    internal static string[] AmfProfile(VideoEncoderPreset preset)
        => new[] { "-quality", AmfSpeed(preset), "-usage", "transcoding" };

    /// <summary>
    /// Auto takes AMF's "balanced" speed: nearly twice as fast as "quality" (400 against 220 fps for 1080p AV1 on RDNA 4) for
    /// about 6% more bytes. Choosing a GPU preset by hand asks for the GPU's best quality.
    /// </summary>
    private static string AmfSpeed(VideoEncoderPreset preset)
        => preset is VideoEncoderPreset.GpuSimple or VideoEncoderPreset.Auto ? "balanced" : "quality";

    internal static string[] QsvProfile(VideoEncoderPreset preset, IEnumerable<string> extra, bool adaptiveFrames = true)
    {
        var args = new List<string> { "-preset", preset == VideoEncoderPreset.GpuSimple ? "medium" : "slower" };
        if (adaptiveFrames)
        {
            args.AddRange(new[] { "-adaptive_i", "1", "-adaptive_b", "1" });
        }

        args.AddRange(extra);
        return args.ToArray();
    }

    // AMD's HEVC encoder has no B-frames (-bf changes nothing and -qp_b is reported as unused), so none are requested.
    private static (IReadOnlyList<string> Arguments, string RateControlFlag, string? RateControlValueOverride) ResolveAmdHevcProfile(VideoEncoderPreset preset)
    {
        return preset switch
        {
            VideoEncoderPreset.GpuSimple => (new[]
            {
                "-quality", "balanced",
                "-usage", "transcoding",
                "-profile:v", "main10",
                "-level", "5.1"
            }, "-rc", "vbr_peak"),
            VideoEncoderPreset.GpuCqp => (new[]
            {
                "-quality", "quality",
                "-usage", "transcoding",
                "-profile:v", "main10",
                "-level", "5.1",
                "-qp_i", "22",
                "-qp_p", "24"
            }, "-rc", "cqp"),
            _ => (new[]
            {
                "-quality", AmfSpeed(preset),
                "-usage", "transcoding",
                "-profile:v", "main10",
                "-level", "5.1"
            }, "-rc", "vbr_peak")
        };
    }

    private static int AdjustHardwareQuality(int baseline, bool aggressive, int offset = 2)
    {
        // Higher quality index usually means lower bitrate with these presets; push it up when aggressive is requested.
        return aggressive ? baseline + offset : baseline;
    }


    private static string ResolveContainerForCodec(VideoCodec codec, string requestedExtension, bool forceMp4)
    {
        var defaultContainer = codec switch
        {
            VideoCodec.Vp9 => "webm",
            VideoCodec.Av1 => "mkv",
            _ => "mp4"
        };

        if (forceMp4)
        {
            return "mp4";
        }

        if (string.IsNullOrWhiteSpace(requestedExtension))
        {
            return defaultContainer;
        }

        return IsCodecCompatibleWithExtension(codec, requestedExtension) ? requestedExtension : defaultContainer;
    }

    /// <summary>
    /// SVT-AV1 ships tuned for PSNR (tune=1) with variance boost off, which smooths fine texture and bands in flat or dark
    /// areas. tune=0 (visual quality) plus variance boost spends bits where the eye notices, and frequency-adaptive
    /// quantization matrices (enable-qm=1, qm-min=0: full flatness range) keep fine detail, which is what the SSIMULACRA2
    /// search rewards: the same score is reached at a higher CRF. keyint=10s doubles SVT-AV1's own keyframe distance to x264's
    /// usual one: 8-11% smaller at the same score on screen, web and game footage. Other tunes, ac-bias, tf-strength and
    /// chroma-qm-min all measured within 3% of this, up on one clip and down on the next.
    /// </summary>
    private static readonly string[] Svtav1VisualTuning = { "-svtav1-params", "tune=0:enable-variance-boost=1:enable-qm=1:qm-min=0:keyint=10s" };

    private static VideoEncoderSelection? CreateSoftwareSelection(VideoOptimiserOptions options, VideoCodec codec, bool aggressive, bool forceMp4, string requestedExtension, VideoProbeInfo? probe)
    {
        var container = ResolveContainerForCodec(codec, requestedExtension, forceMp4);
        var wide = SourceUsesHighBitDepth(probe);
        var appleFriendly = IsAppleFriendlyContainer(container);

        return codec switch
        {
            VideoCodec.H264 => VideoEncoderSelection.Software(VideoCodec.H264, options.SoftwareEncoder, container, wide ? "yuv420p10le" : "yuv420p", AdjustSoftwareCrf(options.SoftwareCrf, aggressive), additionalArgs: Array.Empty<string>(), supportsTwoPass: false, suggestTwoPass: false, suggestedLookahead: options.SoftwareLookaheadFrames, sceneCutAware: true),

            // 8-bit HEVC from 8-bit sources keeps playback universal; the hvc1 tag is what QuickTime, iOS, macOS and the
            // Windows shell need to recognise HEVC in MP4/MOV (ffmpeg's default hev1 tag is rejected by them).
            VideoCodec.Hevc => VideoEncoderSelection.Software(VideoCodec.Hevc, options.SoftwareEncoderHevc, container, wide ? "yuv420p10le" : "yuv420p", AdjustSoftwareCrf(options.SoftwareCrfHevc, aggressive, 3), additionalArgs: appleFriendly ? new[] { "-tag:v", "hvc1" } : Array.Empty<string>(), supportsTwoPass: false, suggestTwoPass: false, suggestedLookahead: options.SoftwareLookaheadFrames, sceneCutAware: true),

            // SVT-AV1 gains ~25% from 10-bit even for 8-bit sources (less banding, better prediction) and every AV1 decoder supports it.
            VideoCodec.Av1 => VideoEncoderSelection.Software(VideoCodec.Av1, options.SoftwareEncoderAv1, container, "yuv420p10le", AdjustSoftwareCrf(options.SoftwareCrfAv1, aggressive, 6), additionalArgs: Svtav1VisualTuning, supportsTwoPass: false, suggestTwoPass: false, suggestedLookahead: options.SoftwareLookaheadFrames, sceneCutAware: false),

            // libvpx-vp9 needs -b:v 0 for constant quality, row-mt/tile columns for multi-core speed, and its own
            // speed knobs (-deadline/-cpu-used); x264-style -preset is silently ignored by it. Two-pass is the one
            // place two-pass pays off with CRF, so VP9 keeps it.
            VideoCodec.Vp9 => VideoEncoderSelection.Software(VideoCodec.Vp9, options.SoftwareEncoderVp9, container, wide ? "yuv420p10le" : "yuv420p", AdjustSoftwareCrf(options.SoftwareCrfVp9, aggressive, 5), additionalArgs: new[] { "-b:v", "0", "-row-mt", "1", "-tile-columns", "2", "-auto-alt-ref", "1", "-lag-in-frames", "25" }, supportsTwoPass: true, suggestTwoPass: true, suggestedLookahead: 0, sceneCutAware: false),
            _ => null
        };
    }

    private static bool IsAppleFriendlyContainer(string container)
        => container.Equals("mp4", StringComparison.OrdinalIgnoreCase)
            || container.Equals("mov", StringComparison.OrdinalIgnoreCase)
            || container.Equals("m4v", StringComparison.OrdinalIgnoreCase);

    private static bool SourceUsesHighBitDepth(VideoProbeInfo? probe)
    {
        var pixelFormat = probe?.Video?.PixelFormat;
        return probe?.Video?.IsHdr == true
            || (!string.IsNullOrEmpty(pixelFormat)
                && (pixelFormat.Contains("10", StringComparison.Ordinal) || pixelFormat.Contains("12", StringComparison.Ordinal) || pixelFormat.StartsWith("p01", StringComparison.Ordinal)));
    }

    private static int AdjustSoftwareCrf(int baseline, bool aggressive, int offset = 4)
    {
        // Higher CRF yields smaller outputs; when aggressive, raise the CRF to target smaller files instead of just higher fidelity.
        return aggressive ? baseline + offset : baseline;
    }

    private static bool? ReadBool(IReadOnlyDictionary<string, object?> metadata, string key)
    {
        if (!TryGetMetadataValue(metadata, key, out var raw))
        {
            return null;
        }

        return raw switch
        {
            bool value => value,
            string str when bool.TryParse(str, out var parsed) => parsed,
            JsonElement element when element.ValueKind == JsonValueKind.True || element.ValueKind == JsonValueKind.False => element.GetBoolean(),
            _ => null
        };
    }

    private static int? ReadInt(IReadOnlyDictionary<string, object?> metadata, string key)
    {
        if (!TryGetMetadataValue(metadata, key, out var raw))
        {
            return null;
        }

        return raw switch
        {
            int value => value,
            long value => (int)value,
            double value => (int)Math.Round(value, MidpointRounding.AwayFromZero),
            string str when int.TryParse(str, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            JsonElement element when element.ValueKind == JsonValueKind.Number => element.TryGetInt32(out var parsed) ? parsed : null,
            _ => null
        };
    }

    private static double? ReadDouble(IReadOnlyDictionary<string, object?> metadata, string key)
    {
        if (!TryGetMetadataValue(metadata, key, out var raw))
        {
            return null;
        }

        return raw switch
        {
            double value => value,
            float value => value,
            int value => value,
            long value => value,
            string str when double.TryParse(str, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) => parsed,
            JsonElement element when element.ValueKind == JsonValueKind.Number => element.GetDouble(),
            _ => null
        };
    }

    private static string? ReadString(IReadOnlyDictionary<string, object?> metadata, string key)
    {
        if (!TryGetMetadataValue(metadata, key, out var raw))
        {
            return null;
        }

        return raw switch
        {
            string value => value,
            JsonElement element when element.ValueKind == JsonValueKind.String => element.GetString(),
            _ => raw?.ToString()
        };
    }

    private static bool TryGetMetadataValue(IReadOnlyDictionary<string, object?> metadata, string key, out object? value)
    {
        if (metadata.TryGetValue(key, out value))
        {
            return true;
        }

        if (!key.StartsWith("video.", StringComparison.OrdinalIgnoreCase))
        {
            var videoKey = $"video.{key}";
            if (metadata.TryGetValue(videoKey, out value))
            {
                return true;
            }
        }

        value = null;
        return false;
    }
}

public enum VideoOptimiserMode
{
    Video,
    Gif
}

public sealed record VideoOptimiserPlan(
    FilePath SourcePath,
    VideoOptimiserMode Mode,
    string OutputExtension,
    bool ForceMp4,
    bool RemoveAudio,
    bool CapFps,
    int TargetFps,
    double? PlaybackSpeedFactor,
    int? MaxWidth,
    int? MaxHeight,
    IReadOnlyList<string> Filters,
    bool UseHardwareAcceleration,
    bool AggressiveQuality,
    bool StripMetadata,
    bool PreserveTimestamps,
    bool RequireSizeReduction,
    int GifMaxWidth,
    int GifFps,
    int GifQuality,
    VideoEncoderSelection Encoder,
    VideoEncoderSelection? SoftwareFallback,
    IReadOnlyList<string> VideoCodecArguments,
    AudioPlan Audio,
    FrameDecimationPlan FrameDecimation,
    AnimatedExportFormat AnimatedFormat,
    bool UseTwoPass,
    int? LookaheadFrames,
    bool SceneCutAware,
    VideoProbeInfo? SourceProbe,
    RemuxPlan Remux)
{
    public bool RequiresFilters => Filters.Count > 0;

    /// <summary>
    /// True when a filter other than frame decimation is applied (scaling, fps change, ...). Decimation only drops
    /// duplicate frames and is already part of the sampled encodes, so it must not stop a bitrate comparison.
    /// </summary>
    public bool RequiresFiltersBeyondDecimation => HasFiltersBeyondDecimation(Filters);

    internal static bool HasFiltersBeyondDecimation(IReadOnlyList<string> filters)
        => filters.Any(filter => !filter.StartsWith("mpdecimate", StringComparison.Ordinal));

    public bool ShouldRemux => Remux.Enabled;

    /// <summary>Subtitle streams carried into the output (none unless the probe found convertible ones).</summary>
    public SubtitlePlan Subtitles { get; init; } = SubtitlePlan.None;

    /// <summary>
    /// Set when frame decimation was dropped so the GPU can keep frames in video memory end to end; holds the filter chain
    /// as it was, for the retry if that zero-copy encode fails.
    /// </summary>
    public IReadOnlyList<string>? FiltersBeforeZeroCopy { get; init; }

    /// <summary>The GPU was picked by the adaptive Auto policy (not by an explicit GPU preset), so Auto may still take it back.</summary>
    public bool AutoSelectedHardware { get; init; }
}

public interface IVideoToolchain
{
    Task<ToolchainResult> TranscodeAsync(VideoOptimiserPlan plan, FilePath tempOutput, OptimiserExecutionContext context, CancellationToken cancellationToken);

    Task<ToolchainResult> ConvertToAnimatedAsync(VideoOptimiserPlan plan, FilePath tempOutput, OptimiserExecutionContext context, CancellationToken cancellationToken);

    Task<ToolchainResult> RemuxAsync(VideoOptimiserPlan plan, FilePath tempOutput, OptimiserExecutionContext context, CancellationToken cancellationToken);
}

public sealed record ToolchainResult(bool Success, string? ErrorMessage = null)
{
    public static ToolchainResult Successful(string? message = null) => new(true, message);

    public static ToolchainResult Failure(string message) => new(false, message);
}

internal sealed class ExternalVideoToolchain : IVideoToolchain
{
    private readonly VideoOptimiserOptions _options;

    public ExternalVideoToolchain(VideoOptimiserOptions options)
    {
        _options = options;
    }

    public async Task<ToolchainResult> TranscodeAsync(VideoOptimiserPlan plan, FilePath tempOutput, OptimiserExecutionContext context, CancellationToken cancellationToken)
    {
        return await RunTranscodeAsync(plan, tempOutput, context, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ToolchainResult> ConvertToAnimatedAsync(VideoOptimiserPlan plan, FilePath tempOutput, OptimiserExecutionContext context, CancellationToken cancellationToken)
    {
        return plan.AnimatedFormat switch
        {
            AnimatedExportFormat.Gif => await ConvertToGifViaPaletteAsync(plan, tempOutput, context, cancellationToken).ConfigureAwait(false),
            AnimatedExportFormat.Apng => await ConvertToApngAsync(plan, tempOutput, context, cancellationToken).ConfigureAwait(false),
            AnimatedExportFormat.AnimatedWebp => await ConvertToWebpAsync(plan, tempOutput, context, cancellationToken).ConfigureAwait(false),
            _ => ToolchainResult.Failure("Unsupported animated format")
        };
    }

    public async Task<ToolchainResult> RemuxAsync(VideoOptimiserPlan plan, FilePath tempOutput, OptimiserExecutionContext context, CancellationToken cancellationToken)
    {
        var tracker = new FfmpegProgressTracker("Remuxing");
        var args = BuildRemuxArguments(plan, tempOutput);
        return await RunProcessAsync(_options.FfmpegPath, args, context, cancellationToken, line => tracker.Process(line, context)).ConfigureAwait(false);
    }

    private async Task<ToolchainResult> RunTranscodeAsync(VideoOptimiserPlan plan, FilePath tempOutput, OptimiserExecutionContext context, CancellationToken cancellationToken)
    {
        var tracker = new FfmpegProgressTracker("Encoding");

        if (plan.UseTwoPass)
        {
            var firstPassExtension = string.IsNullOrWhiteSpace(plan.OutputExtension)
                ? null
                : plan.OutputExtension;
            var firstPassOutput = FilePath.TempFile("squish-pass", firstPassExtension, addUniqueSuffix: true);
            var passLogBase = Path.Combine(Path.GetTempPath(), $"squish-pass-{Guid.NewGuid():N}");

            try
            {
                var firstPassArgs = BuildTranscodeArguments(plan, firstPassOutput, includeAudio: false);
                var firstInsertIndex = firstPassArgs.IndexOf("-progress");
                if (firstInsertIndex < 0)
                {
                    firstInsertIndex = firstPassArgs.Count - 1;
                }
                firstPassArgs.Insert(firstInsertIndex, "-pass");
                firstPassArgs.Insert(firstInsertIndex + 1, "1");
                firstPassArgs.Insert(firstInsertIndex + 2, "-passlogfile");
                firstPassArgs.Insert(firstInsertIndex + 3, passLogBase);

                var firstResult = await RunProcessAsync(_options.FfmpegPath, firstPassArgs, context, cancellationToken, line => tracker.Process(line, context)).ConfigureAwait(false);
                TryDelete(firstPassOutput);

                if (!firstResult.Success)
                {
                    CleanupPassLogs(passLogBase);
                    return firstResult;
                }

                var secondPassArgs = BuildTranscodeArguments(plan, tempOutput, includeAudio: true);
                var secondInsertIndex = secondPassArgs.IndexOf("-progress");
                if (secondInsertIndex < 0)
                {
                    secondInsertIndex = secondPassArgs.Count - 1;
                }
                secondPassArgs.Insert(secondInsertIndex, "-pass");
                secondPassArgs.Insert(secondInsertIndex + 1, "2");
                secondPassArgs.Insert(secondInsertIndex + 2, "-passlogfile");
                secondPassArgs.Insert(secondInsertIndex + 3, passLogBase);

                var secondResult = await RunProcessAsync(_options.FfmpegPath, secondPassArgs, context, cancellationToken, line => tracker.Process(line, context)).ConfigureAwait(false);
                CleanupPassLogs(passLogBase);

                if (secondResult.Success)
                {
                    return secondResult;
                }

                return await TrySoftwareFallbackAsync(plan, tempOutput, context, cancellationToken, tracker, secondResult).ConfigureAwait(false);
            }
            finally
            {
                TryDelete(firstPassOutput);
                CleanupPassLogs(passLogBase);
            }
        }

        var args = BuildTranscodeArguments(plan, tempOutput, includeAudio: true);
        var result = await RunProcessAsync(_options.FfmpegPath, args, context, cancellationToken, line => tracker.Process(line, context)).ConfigureAwait(false);

        if (result.Success)
        {
            return result;
        }

        return await TrySoftwareFallbackAsync(plan, tempOutput, context, cancellationToken, tracker, result).ConfigureAwait(false);
    }

    private async Task<ToolchainResult> TrySoftwareFallbackAsync(VideoOptimiserPlan plan, FilePath tempOutput, OptimiserExecutionContext context, CancellationToken cancellationToken, FfmpegProgressTracker tracker, ToolchainResult lastResult)
    {
        // Step 1: the same GPU, plain profile and the original filters. Tuned flags and zero-copy decoding are the parts a
        // driver or chip is most likely to refuse, and a plain GPU encode is far cheaper than the software one.
        if (VideoOptimiser.BuildConservativeHardwarePlan(_options, plan) is { } conservative)
        {
            Log.Info("Tuned hardware encode failed; retrying the GPU with a conservative profile.");
            context.ReportProgress(5, "Retrying GPU encode");
            TryDelete(tempOutput);

            var retryArgs = BuildTranscodeArguments(conservative, tempOutput, includeAudio: true);
            var retry = await RunProcessAsync(_options.FfmpegPath, retryArgs, context, cancellationToken, line => tracker.Process(line, context)).ConfigureAwait(false);
            if (retry.Success)
            {
                return retry;
            }

            lastResult = retry;
        }

        // Step 2: software.
        if (plan.SoftwareFallback is null)
        {
            return lastResult;
        }

        Log.Info("Hardware video encoder failed; falling back to software encoder.");
        context.ReportProgress(5, "Switching to software encoder");

        TryDelete(tempOutput);

        var fallbackArgs = VideoOptimiser.BuildVideoCodecArguments(_options, plan.SoftwareFallback, plan.AggressiveQuality, plan.LookaheadFrames, plan.SourceProbe);
        var fallbackPlan = plan with
        {
            Encoder = plan.SoftwareFallback,
            SoftwareFallback = null,
            UseTwoPass = false,
            UseHardwareAcceleration = plan.SoftwareFallback.UseHardwareEncoder,
            VideoCodecArguments = fallbackArgs
        };

        var args = BuildTranscodeArguments(fallbackPlan, tempOutput, includeAudio: true);
        return await RunProcessAsync(_options.FfmpegPath, args, context, cancellationToken, line => tracker.Process(line, context)).ConfigureAwait(false);
    }

    private static void TryDelete(FilePath path)
    {
        try
        {
            if (File.Exists(path.Value))
            {
                File.Delete(path.Value);
            }
        }
        catch
        {
            // best effort cleanup
        }
    }

    private static void CleanupPassLogs(string passLogBase)
    {
        try
        {
            var directory = Path.GetDirectoryName(passLogBase) ?? Path.GetTempPath();
            var prefix = Path.GetFileName(passLogBase);
            if (Directory.Exists(directory))
            {
                foreach (var file in Directory.EnumerateFiles(directory, $"{prefix}*"))
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch
                    {
                        // ignore
                    }
                }
            }
        }
        catch
        {
            // best effort cleanup
        }
    }

    internal List<string> BuildTranscodeArguments(VideoOptimiserPlan plan, FilePath output, bool includeAudio)
    {
        var args = new List<string>
        {
            "-y"
        };

        var (inputScoped, encoderScoped) = PartitionCodecArguments(plan.VideoCodecArguments);
        if (plan.RequiresFilters)
        {
            // -vf filters (mpdecimate, scale, fps, ...) run on the CPU. With -hwaccel_output_format the decoded frames stay
            // in GPU memory and the filter graph fails to negotiate a format, so the GPU encode would always crash and
            // fall back to software. Without it ffmpeg still decodes on the GPU and downloads the frames for the filters.
            RemoveOptionWithValue(inputScoped, "-hwaccel_output_format");
        }
        else if (inputScoped.Contains("-hwaccel_output_format", StringComparer.OrdinalIgnoreCase))
        {
            // Frames stay in GPU memory end to end, so there is no CPU filter to convert them: a forced -pix_fmt would ask
            // ffmpeg to convert hardware frames, which it cannot. The encoder takes the surface format as decoded.
            RemoveOptionWithValue(encoderScoped, "-pix_fmt");
        }

        if (inputScoped.Count > 0)
        {
            args.AddRange(inputScoped);
        }

        args.AddRange(new[] { "-i", plan.SourcePath.Value });

        if (plan.RequiresFilters)
        {
            args.Add("-vf");
            args.Add(string.Join(',', plan.Filters));
        }

        args.AddRange(encoderScoped);

        // First video stream only: attached cover art (a second "video" stream) must not be re-encoded as a movie track.
        args.AddRange(new[] { "-map", "0:v:0" });

        if (includeAudio)
        {
            AppendAudioArguments(plan, args);
            AppendSubtitleArguments(plan.Subtitles, args);
        }
        else
        {
            args.Add("-an");
        }

        if (plan.StripMetadata)
        {
            // Global level only: "-map_metadata -1" also erases every stream's language and title, which breaks audio/subtitle track
            // selection. Location, device and title tags live in the container metadata, which this still removes.
            args.AddRange(new[] { "-map_metadata:g", "-1", "-map_chapters", "-1" });
        }

        if (SupportsFastStart(plan.OutputExtension))
        {
            args.AddRange(new[] { "-movflags", "+faststart" });
        }

        args.AddRange(new[] { "-progress", "pipe:2", "-nostats", "-hide_banner", "-stats_period", "0.2", output.Value });
        return args;
    }

    private static bool SupportsFastStart(string extension)
        => extension.Equals("mp4", StringComparison.OrdinalIgnoreCase)
            || extension.Equals("m4v", StringComparison.OrdinalIgnoreCase)
            || extension.Equals("mov", StringComparison.OrdinalIgnoreCase);

    internal static (List<string> InputScoped, List<string> EncoderScoped) PartitionCodecArguments(IReadOnlyList<string> arguments)
    {
        var inputScoped = new List<string>();
        var encoderScoped = new List<string>();

        for (var i = 0; i < arguments.Count; i++)
        {
            var flag = arguments[i];
            if (IsInputScopedCodecOption(flag))
            {
                inputScoped.Add(flag);
                if (i + 1 < arguments.Count)
                {
                    inputScoped.Add(arguments[++i]);
                }
                continue;
            }

            encoderScoped.Add(flag);
        }

        return (inputScoped, encoderScoped);
    }

    private static void RemoveOptionWithValue(List<string> arguments, string option)
    {
        for (var i = arguments.Count - 1; i >= 0; i--)
        {
            if (arguments[i].Equals(option, StringComparison.OrdinalIgnoreCase))
            {
                arguments.RemoveRange(i, Math.Min(2, arguments.Count - i));
            }
        }
    }

    private static bool IsInputScopedCodecOption(string value)
    {
        return value.Equals("-hwaccel", StringComparison.OrdinalIgnoreCase)
            || value.Equals("-hwaccel_output_format", StringComparison.OrdinalIgnoreCase)
            || value.Equals("-init_hw_device", StringComparison.OrdinalIgnoreCase);
    }

    private List<string> BuildRemuxArguments(VideoOptimiserPlan plan, FilePath output)
    {
        var args = new List<string>
        {
            "-y",
            "-i", plan.SourcePath.Value,
            "-c", "copy",
            "-map", "0"
        };

        // `-c copy -map 0` hands every subtitle stream to the muxer, and MP4/MOV reject SRT/ASS/bitmap tracks outright
        // ("codec not currently supported in container"), failing the whole remux. Matroska takes them all unchanged.
        if (!plan.OutputExtension.Equals("mkv", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(new[] { "-map", "-0:s?" });
            AppendSubtitleArguments(plan.Subtitles, args);
        }

        if (plan.StripMetadata)
        {
            // Global level only: "-map_metadata -1" also erases every stream's language and title, which breaks audio/subtitle track
            // selection. Location, device and title tags live in the container metadata, which this still removes.
            args.AddRange(new[] { "-map_metadata:g", "-1" });
        }

        if (plan.OutputExtension.Equals("mp4", StringComparison.OrdinalIgnoreCase) || plan.OutputExtension.Equals("m4v", StringComparison.OrdinalIgnoreCase) || plan.OutputExtension.Equals("mov", StringComparison.OrdinalIgnoreCase))
        {
            args.AddRange(new[] { "-movflags", "+faststart" });
        }

        args.AddRange(new[] { "-progress", "pipe:2", "-nostats", "-hide_banner", "-stats_period", "0.2", output.Value });
        return args;
    }

    /// <summary>Maps the planned subtitle streams and sets how they are written (mov_text conversion or stream copy).</summary>
    private static void AppendSubtitleArguments(SubtitlePlan subtitles, List<string> args)
    {
        if (!subtitles.Any)
        {
            return;
        }

        foreach (var index in subtitles.Streams)
        {
            args.AddRange(new[] { "-map", $"0:s:{index.ToInvariantString()}" });
        }

        args.AddRange(new[] { "-c:s", subtitles.Codec! });
    }

    private static void AppendAudioArguments(VideoOptimiserPlan plan, List<string> args)
    {
        if (plan.Audio.RemoveAudio)
        {
            args.Add("-an");
            return;
        }

        if (plan.Audio.CopyStream)
        {
            args.AddRange(new[] { "-c:a", "copy", "-map", "0:a?" });
            return;
        }

        var encoder = plan.Audio.Encoder ?? "aac";
        args.AddRange(new[] { "-c:a", encoder });

        if (plan.Audio.BitrateKbps.HasValue)
        {
            args.Add("-b:a");
            args.Add($"{plan.Audio.BitrateKbps.Value}k");
        }

        if (plan.Audio.Channels.HasValue)
        {
            args.Add("-ac");
            args.Add(plan.Audio.Channels.Value.ToInvariantString());
        }

        var audioFilters = new List<string>();
        if (plan.Audio.TempoFactor is double tempo)
        {
            audioFilters.AddRange(VideoOptimiser.BuildTempoFilters(tempo));
        }

        if (plan.Audio.NormalizeLoudness)
        {
            var profile = plan.Audio.Loudness;
            audioFilters.Add($"loudnorm=I={profile.Integrated.ToInvariantString()}:TP={profile.TruePeak.ToInvariantString()}:LRA={profile.LoudnessRange.ToInvariantString()}:print_format=summary");
        }

        if (audioFilters.Count > 0)
        {
            args.Add("-af");
            args.Add(string.Join(',', audioFilters));
        }

        args.AddRange(new[] { "-map", "0:a?" });
    }

    private async Task<ToolchainResult> ConvertToGifViaPaletteAsync(VideoOptimiserPlan plan, FilePath tempOutput, OptimiserExecutionContext context, CancellationToken cancellationToken)
    {
        var tracker = new FfmpegProgressTracker("Encoding GIF");
        var filterGraph = BuildGifFilterGraph(plan);
        var args = new List<string> { "-y", "-i", plan.SourcePath.Value, "-vf", filterGraph, "-loop", "0", "-progress", "pipe:2", "-nostats", "-hide_banner", "-stats_period", "0.2", tempOutput.Value };
        return await RunProcessAsync(_options.FfmpegPath, args, context, cancellationToken, line => tracker.Process(line, context)).ConfigureAwait(false);
    }

    private async Task<ToolchainResult> ConvertToApngAsync(VideoOptimiserPlan plan, FilePath tempOutput, OptimiserExecutionContext context, CancellationToken cancellationToken)
    {
        var tracker = new FfmpegProgressTracker("Encoding APNG");
        var filter = BuildAnimatedFilterChain(plan);
        var args = new List<string> { "-y", "-i", plan.SourcePath.Value };
        if (!string.IsNullOrWhiteSpace(filter))
        {
            args.AddRange(new[] { "-vf", filter });
        }
        args.AddRange(new[] { "-plays", "0", "-progress", "pipe:2", "-nostats", "-hide_banner", "-stats_period", "0.2", tempOutput.Value });
        return await RunProcessAsync(_options.FfmpegPath, args, context, cancellationToken, line => tracker.Process(line, context)).ConfigureAwait(false);
    }

    private async Task<ToolchainResult> ConvertToWebpAsync(VideoOptimiserPlan plan, FilePath tempOutput, OptimiserExecutionContext context, CancellationToken cancellationToken)
    {
        var tracker = new FfmpegProgressTracker("Encoding WebP");
        var filter = BuildAnimatedFilterChain(plan);
        var args = new List<string> { "-y", "-i", plan.SourcePath.Value };
        if (!string.IsNullOrWhiteSpace(filter))
        {
            args.AddRange(new[] { "-vf", filter });
        }
        args.AddRange(new[]
        {
            "-c:v", "libwebp_anim",
            "-loop", "0",
            "-quality", plan.GifQuality.ToInvariantString(),
            "-compression_level", "6",
            "-progress", "pipe:2",
            "-nostats",
            "-hide_banner",
            "-stats_period", "0.2",
            tempOutput.Value
        });
        return await RunProcessAsync(_options.FfmpegPath, args, context, cancellationToken, line => tracker.Process(line, context)).ConfigureAwait(false);
    }

    private static string BuildGifFilterGraph(VideoOptimiserPlan plan)
    {
        var baseFilters = BuildBaseAnimationFilters(plan);
        var chain = baseFilters.Count > 0 ? string.Join(',', baseFilters) + "," : string.Empty;
        // diff_mode=rectangle only re-codes the area that changed between frames: smaller GIFs, identical pixels.
        return chain + "split[s0][s1];[s0]palettegen=stats_mode=full[p];[s1][p]paletteuse=dither=bayer:diff_mode=rectangle";
    }

    private static string BuildAnimatedFilterChain(VideoOptimiserPlan plan)
    {
        var filters = BuildBaseAnimationFilters(plan);
        return filters.Count == 0 ? string.Empty : string.Join(',', filters);
    }

    private static List<string> BuildBaseAnimationFilters(VideoOptimiserPlan plan)
    {
        var filters = new List<string>();
        if (plan.Filters.Count > 0)
        {
            filters.AddRange(plan.Filters);
        }

        // min(iw, cap): a clip narrower than the cap must not be scaled up (bigger file, no extra detail).
        var scaleFilter = $"scale=w='min(iw,{plan.GifMaxWidth})':h=-2:force_original_aspect_ratio=decrease";
        if (!filters.Any(f => f.StartsWith("scale=", StringComparison.OrdinalIgnoreCase)))
        {
            filters.Add(scaleFilter);
        }

        var fpsFilter = $"fps={plan.GifFps}";
        if (!filters.Any(f => f.StartsWith("fps=", StringComparison.OrdinalIgnoreCase)))
        {
            filters.Add(fpsFilter);
        }
        return filters;
    }

    private static async Task<ToolchainResult> RunProcessAsync(string executable, IReadOnlyList<string> arguments, OptimiserExecutionContext context, CancellationToken cancellationToken, Action<string>? progressCallback)
    {
        var resolved = ToolLocator.ResolveOnPath(executable);
        if (resolved is null)
        {
            return ToolchainResult.Failure($"Unable to locate '{executable}'. Run scripts/fetch-tools.ps1 or install it on PATH.");
        }

        executable = resolved;
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        // Only the tail is ever reported (on failure), and `-progress pipe:2` emits ~60 lines a second, so keep a bounded window
        // of the non-progress lines instead of every line of a multi-hour encode.
        var stdout = new TailLog(100);
        var stderr = new TailLog(100);
        var stdoutCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stderrCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                stdoutCompletion.TrySetResult();
            }
            else
            {
                stdout.Add(e.Data);
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null)
            {
                stderrCompletion.TrySetResult();
            }
            else
            {
                stderr.Add(e.Data);
                progressCallback?.Invoke(e.Data);
            }
        };

        try
        {
            if (!process.Start())
            {
                return ToolchainResult.Failure($"Unable to start process '{executable}'");
            }
        }
        catch (Exception ex)
        {
            return ToolchainResult.Failure($"Unable to start '{executable}': {ex.Message}");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var registration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // ignored
            }
        });

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Wait for the killed child to release its file handles before callers delete temp outputs.
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // already exited
            }

            try
            {
                using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await process.WaitForExitAsync(exitTimeout.Token).ConfigureAwait(false);
            }
            catch
            {
                // best effort
            }

            throw;
        }

        await Task.WhenAll(stdoutCompletion.Task, stderrCompletion.Task).ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            var error = $"Process '{executable}' exited with code {process.ExitCode}";
            Log.Error($"{error}\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
            return ToolchainResult.Failure(error);
        }

        return ToolchainResult.Successful();
    }

    /// <summary>Keeps the last <c>capacity</c> diagnostic lines; ffmpeg's key=value progress records are dropped.</summary>
    private sealed class TailLog
    {
        private static readonly Regex ProgressLine = new(
            @"^(frame|fps|stream_\d+_\d+_q|bitrate|total_size|out_time_us|out_time_ms|out_time|dup_frames|drop_frames|speed|progress)=",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private readonly int _capacity;
        private readonly Queue<string> _lines = new();

        public TailLog(int capacity)
        {
            _capacity = capacity;
        }

        public void Add(string line)
        {
            if (ProgressLine.IsMatch(line))
            {
                return;
            }

            lock (_lines)
            {
                if (_lines.Count >= _capacity)
                {
                    _lines.Dequeue();
                }

                _lines.Enqueue(line);
            }
        }

        public override string ToString()
        {
            lock (_lines)
            {
                return string.Join(Environment.NewLine, _lines);
            }
        }
    }

    private sealed class FfmpegProgressTracker
    {
        private static readonly Regex DurationRegex = new(@"Duration:\s*(\d+):(\d+):(\d+)\.(\d+)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private readonly string _phase;
        private long? _durationUs;

        public FfmpegProgressTracker(string phase)
        {
            _phase = phase;
        }

        public void Process(string line, OptimiserExecutionContext context)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            var durationMatch = DurationRegex.Match(line);
            if (durationMatch.Success)
            {
                var hours = long.Parse(durationMatch.Groups[1].Value, CultureInfo.InvariantCulture);
                var minutes = long.Parse(durationMatch.Groups[2].Value, CultureInfo.InvariantCulture);
                var seconds = long.Parse(durationMatch.Groups[3].Value, CultureInfo.InvariantCulture);
                var centiseconds = long.Parse(durationMatch.Groups[4].Value, CultureInfo.InvariantCulture);
                var totalMs = ((hours * 3600 + minutes * 60 + seconds) * 1000) + (centiseconds * 10);
                _durationUs = totalMs * 1000;
                context.ReportProgress(5, $"{_phase} – duration {FormatTime(_durationUs.Value)}");
                return;
            }

            if (line.StartsWith("out_time_us=", StringComparison.OrdinalIgnoreCase) && long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var micros))
            {
                var percent = _durationUs.HasValue && _durationUs.Value > 0
                    ? Math.Clamp(micros / (double)_durationUs.Value * 100d, 0d, 99.0d)
                    : Math.Min(98d, micros / 10_000_000d);
                context.ReportProgress(percent, $"{_phase} {FormatTime(micros)}");
                return;
            }

            if (line.StartsWith("progress=end", StringComparison.OrdinalIgnoreCase))
            {
                context.ReportProgress(99, "Finalising");
            }
        }

        private static string FormatTime(long microseconds)
        {
            var ts = TimeSpan.FromMilliseconds(microseconds / 1000d);
            return ts.TotalHours >= 1
                ? ts.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture)
                : ts.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
        }
    }

}