using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Threading.Channels;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Squish.BackgroundService.Automation;
using Squish.Core.Optimizers;
using Squish.Core.Settings;
using Squish.Core.Shared;
using Microsoft.Extensions.Logging;
using WinFormsClipboard = System.Windows.Forms.Clipboard;
using DataFormats = System.Windows.Forms.DataFormats;

namespace Squish.BackgroundService.Clipboard;

[SupportedOSPlatform("windows")]
public sealed class ClipboardOptimisationService : IAsyncDisposable
{
    private readonly OptimisationCoordinator _coordinator;
    private readonly ClipboardMonitor _monitor;
    private readonly OptimisedFileRegistry _optimisedFiles;
    private readonly ILogger<ClipboardOptimisationService> _logger;
    private readonly ConcurrentDictionary<string, PendingClipboardWork> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _inFlightPaths = new(StringComparer.Ordinal);
    // One screenshot reaches the clipboard several times; this collapses those writes into one optimisation.
    private readonly ClipboardImageTracker _recentImages = new();
    // Requests cancelled because a newer clipboard image replaced theirs; a result that still arrives is discarded.
    private readonly ConcurrentDictionary<string, byte> _superseded = new(StringComparer.Ordinal);
    // origin snapshot sequence -> sequence produced by our latest write for it (several files from one copy)
    private readonly ConcurrentDictionary<uint, uint> _ownWrites = new();
    private readonly object _stateGate = new();
    private readonly object _settingsGate = new();
    // Snapshots are handled one at a time, in the order the user copied them. If processing ever falls behind, the
    // oldest are dropped: only the most recent clipboard contents are interesting.
    private volatile Channel<ClipboardSnapshot>? _snapshots;

    private bool _monitorRunning;
    private volatile bool _enableClipboard;
    private volatile bool _paused;
    private volatile bool _autoCopy;
    private volatile bool _copyImageFilePath;
    private volatile bool _useCustomTemplate;
    private volatile bool _optimiseVideoClipboard;
    private volatile bool _optimiseClipboardFileDrops;
    private volatile bool _optimiseImagePathClipboard;
    private volatile bool _optimiseDocumentClipboard;
    private string _customTemplate = string.Empty;
    // An image is tracked once it has been captured, a debounce after Windows recorded the copy in its history.
    private static readonly TimeSpan CopyLeadTime = TimeSpan.FromSeconds(5);
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public ClipboardOptimisationService(
        OptimisationCoordinator coordinator,
        ClipboardMonitor monitor,
        OptimisedFileRegistry optimisedFiles,
        ILogger<ClipboardOptimisationService> logger)
    {
        _coordinator = coordinator;
        _monitor = monitor;
        _optimisedFiles = optimisedFiles;
        _logger = logger;
        SettingsHost.EnsureInitialized();
        RefreshSettings(updateMonitor: false);

        _monitor.ClipboardChanged += HandleClipboardChanged;
        SettingsHost.SettingChanged += OnSettingChanged;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<ClipboardSnapshot>(new BoundedChannelOptions(16)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest,
            AllowSynchronousContinuations = false
        });
        _snapshots = channel;

        UpdateMonitorState();
        var consumer = Task.Run(() => ConsumeSnapshotsAsync(channel.Reader, cancellationToken), CancellationToken.None);

        try
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        finally
        {
            _snapshots = null;
            channel.Writer.TryComplete();

            lock (_stateGate)
            {
                if (_monitorRunning)
                {
                    _monitor.Stop();
                    _monitorRunning = false;
                }
            }

            try
            {
                await consumer.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // shutting down
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        SettingsHost.SettingChanged -= OnSettingChanged;
        _monitor.ClipboardChanged -= HandleClipboardChanged;

        lock (_stateGate)
        {
            if (_monitorRunning)
            {
                _monitor.Stop();
                _monitorRunning = false;
            }
        }

        return ValueTask.CompletedTask;
    }

    private void HandleClipboardChanged(object? sender, ClipboardSnapshot snapshot)
    {
        // Runs on the monitor's message-loop thread: hand off immediately.
        _snapshots?.Writer.TryWrite(snapshot);
    }

    private async Task ConsumeSnapshotsAsync(ChannelReader<ClipboardSnapshot> reader, CancellationToken token)
    {
        await foreach (var snapshot in reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            try
            {
                ProcessSnapshot(snapshot);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing clipboard snapshot.");
            }
        }
    }

    private async Task HandleCompletionAsync(OptimisationResult result)
    {
        if (!_pending.TryRemove(result.RequestId, out var work))
        {
            _logger.LogDebug("No pending clipboard context found for request {RequestId}", result.RequestId);
            return;
        }

        var item = work.Item;
        _inFlightPaths.TryRemove(item.SourcePath.Value, out _);
        var superseded = _superseded.TryRemove(result.RequestId, out _);

        ClipboardItem? contributionItem = null;
        FilePath? contributionPath = null;
        FilePath? resultPath = null;
        try
        {
            var sourcePath = item.SourcePath;
            var finalPath = sourcePath;

            if (result.Status == OptimisationStatus.Succeeded && superseded && item.IsTemporary)
            {
                // The cancel arrived too late to stop the job, but a newer clipboard image has replaced this one:
                // the result can never be written back, and the temporary file would otherwise sit in the images folder.
                _logger.LogDebug("Discarding clipboard optimisation {RequestId}; a newer clipboard image replaced it.", result.RequestId);
                var output = result.OutputPath ?? sourcePath;
                TryDeleteFile(output);
                if (!PathsEqual(sourcePath, output))
                {
                    TryDeleteFile(sourcePath);
                }
            }
            else if (result.Status == OptimisationStatus.Succeeded)
            {
                var output = result.OutputPath ?? sourcePath;
                finalPath = output;

                if (item.IsImage && item.Origin == ClipboardOrigin.Bitmap && _copyImageFilePath && _useCustomTemplate)
                {
                    finalPath = RenameOptimisedClipboardImage(output);
                }

                if (_autoCopy)
                {
                    contributionItem = item;
                    contributionPath = finalPath;
                }

                RegisterOptimisedResult(finalPath);
                resultPath = finalPath;

                if (item.IsTemporary && !PathsEqual(sourcePath, finalPath))
                {
                    TryDeleteFile(sourcePath);
                }
            }
            else if (superseded && result.Status == OptimisationStatus.Cancelled)
            {
                _logger.LogDebug("Clipboard optimisation {RequestId} cancelled; a newer clipboard image replaced it.", result.RequestId);
                if (item.IsTemporary)
                {
                    TryDeleteFile(sourcePath);
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(result.Message))
                {
                    _logger.LogWarning("Clipboard optimisation {RequestId} finished with status {Status}: {Message}", result.RequestId, result.Status, result.Message);
                }
                else
                {
                    _logger.LogWarning("Clipboard optimisation {RequestId} finished with status {Status}", result.RequestId, result.Status);
                }

                if (item.IsTemporary)
                {
                    TryDeleteFile(sourcePath);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed finalising clipboard optimisation {RequestId}", result.RequestId);
        }

        try
        {
            await work.Batch.ContributeAsync(this, contributionItem, contributionPath).ConfigureAwait(false);
        }
        finally
        {
            // Keep a success on record briefly so a late repeat of the same snip is still recognised.
            _recentImages.Finish(result.RequestId, keep: result.Status == OptimisationStatus.Succeeded && !superseded, resultPath);
        }
    }

    /// <summary>
    /// Optimising can take seconds. If the user copied something else meanwhile, writing our result back would
    /// silently replace what they just copied.
    /// </summary>
    private bool CanWriteBack(ClipboardItem item)
    {
        if (item.OriginSequence == 0)
        {
            return true;
        }

        var current = _monitor.CurrentSequence;
        return current == item.OriginSequence ||
               _recentImages.IsLatestSequence(item.OriginSequence, current) ||
               (_ownWrites.TryGetValue(item.OriginSequence, out var ownSequence) && current == ownSequence);
    }

    private void ProcessSnapshot(ClipboardSnapshot snapshot)
    {
        if (!_enableClipboard)
        {
            return;
        }

        if (_paused)
        {
            _logger.LogTrace("Clipboard watcher paused; ignoring clipboard change.");
            return;
        }

        if (snapshot.IsExcluded)
        {
            _logger.LogTrace("Skipping clipboard contents pasted from Win+V or excluded from monitoring.");
            return;
        }

        if (!snapshot.HasContent)
        {
            return;
        }

        if (snapshot.HasOptimisationMarker)
        {
            _logger.LogTrace("Skipping clipboard entry tagged with Squish marker.");
            return;
        }

        var items = BuildItems(snapshot);
        if (items.Count == 0)
        {
            _logger.LogTrace("Clipboard change did not contain optimisable content.");
            return;
        }

        CancelSupersededImages();

        // One clipboard generation for the whole copy. Writing each file back as it finishes fills Win+V
        // with an entry per file, and only the last one is actually on the clipboard.
        var batch = new CopyBatch(items.Count);
        foreach (var item in items)
        {
            EnqueueItem(item, batch);
        }
    }

    private List<ClipboardItem> BuildItems(ClipboardSnapshot snapshot)
    {
        var results = new List<ClipboardItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_optimiseClipboardFileDrops || _optimiseDocumentClipboard)
        {
            foreach (var rawPath in snapshot.FilePaths)
            {
                var pathText = rawPath.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(pathText))
                {
                    continue;
                }

                if (!File.Exists(pathText))
                {
                    continue;
                }

                if (!seen.Add(pathText))
                {
                    continue;
                }

                var filePath = FilePath.From(pathText);
                if (ShouldSkipSourceFile(filePath))
                {
                    continue;
                }

                if (MediaFormats.IsImage(filePath))
                {
                    if (_optimiseClipboardFileDrops)
                    {
                        results.Add(new ClipboardItem(filePath, ItemType.Image, ClipboardOrigin.FileDrop, false, true, snapshot.Sequence));
                    }
                }
                else if (MediaFormats.IsVideo(filePath))
                {
                    if (_optimiseClipboardFileDrops && _optimiseVideoClipboard)
                    {
                        results.Add(new ClipboardItem(filePath, ItemType.Video, ClipboardOrigin.FileDrop, false, false, snapshot.Sequence));
                    }
                }
                else if (_optimiseDocumentClipboard && DocumentTypeOf(filePath) is { } documentType)
                {
                    results.Add(new ClipboardItem(filePath, documentType, ClipboardOrigin.FileDrop, false, false, snapshot.Sequence));
                }
            }
        }

        // Apps that copy an image file also publish a preview bitmap of it; optimising both would do the work twice.
        if (results.Count == 0 && snapshot.ImageBytes is { Length: > 0 } bytes)
        {
            var item = BuildBitmapItem(bytes, snapshot.Sequence);
            if (item is not null)
            {
                results.Add(item);
            }
        }

        if (_optimiseImagePathClipboard && !string.IsNullOrWhiteSpace(snapshot.Text))
        {
            var candidates = snapshot.Text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim().Trim('\"'))
                .Where(line => !string.IsNullOrWhiteSpace(line));

            foreach (var candidate in candidates)
            {
                if (!File.Exists(candidate) || !seen.Add(candidate))
                {
                    continue;
                }

                var filePath = FilePath.From(candidate);
                if (ShouldSkipSourceFile(filePath))
                {
                    continue;
                }

                if (MediaFormats.IsImage(filePath))
                {
                    results.Add(new ClipboardItem(filePath, ItemType.Image, ClipboardOrigin.TextPath, false, true, snapshot.Sequence));
                    continue;
                }

                if (_optimiseVideoClipboard && MediaFormats.IsVideo(filePath))
                {
                    results.Add(new ClipboardItem(filePath, ItemType.Video, ClipboardOrigin.TextPath, false, false, snapshot.Sequence));
                    continue;
                }

                if (_optimiseDocumentClipboard && DocumentTypeOf(filePath) is { } documentType)
                {
                    results.Add(new ClipboardItem(filePath, documentType, ClipboardOrigin.TextPath, false, false, snapshot.Sequence));
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Turns a clipboard bitmap into an item to optimise, unless it is a repeat. A single Windows screenshot is
    /// written to the clipboard two or three times (the capture overlay, then Snipping Tool's own PNG), and each write
    /// is a separate snapshot; the repeats are recognised here, before anything is written to disk.
    /// </summary>
    private ClipboardItem? BuildBitmapItem(byte[] bytes, uint sequence)
    {
        var signature = ClipboardImageSignature.Create(bytes);

        if (_recentImages.FindDuplicate(signature, sequence) is { } duplicate)
        {
            _logger.LogDebug("Clipboard image is a repeat of one already handled ({Width}x{Height}); skipping.", signature.Width, signature.Height);
            RepublishFinishedResult(duplicate, sequence);
            return null;
        }

        // Output we produced earlier (or any recently optimised file with identical bytes) needs no second pass.
        if (_optimisedFiles.WasFingerprintRecentlyOptimised(signature.Fingerprint))
        {
            _logger.LogDebug("Clipboard image matches a recently optimised file; skipping.");
            return null;
        }

        // The same output after another program re-encoded it (a clipboard manager, or pasted and copied back).
        if (signature.Pixels is { } known && _optimisedFiles.IsOutputPixels(known.Key))
        {
            _logger.LogDebug("Clipboard image is one Squish already optimised ({Width}x{Height}); skipping.", signature.Width, signature.Height);
            return null;
        }

        // The same screenshot may also have been saved to a watched folder (Snipping Tool, PrintScreen, ShareX), where the
        // folder watcher is already optimising it. One screenshot should produce one job.
        if (signature.PixelHash is not null && MatchesWatcherImage(signature))
        {
            _logger.LogDebug("Clipboard image is the screenshot the folder watcher is already optimising ({Width}x{Height}); skipping.", signature.Width, signature.Height);
            return null;
        }

        var tempPath = PersistClipboardImage(bytes);
        if (tempPath is null)
        {
            return null;
        }

        if (signature.Pixels is { } pixels)
        {
            _optimisedFiles.RegisterImagePixels(pixels.Key);
        }

        var entry = _recentImages.Add(signature, sequence);
        return new ClipboardItem(tempPath.Value, ItemType.Image, ClipboardOrigin.Bitmap, true, true, sequence)
        {
            ImageEntry = entry
        };
    }

    private bool MatchesWatcherImage(ClipboardImageSignature signature)
    {
        // At most a handful of files the watcher picked up in the last few seconds, so this decodes a few small screenshots, not a folder.
        foreach (var file in _optimisedFiles.RecentWatcherImages())
        {
            var pixels = ImagePixelHasher.TryHashFile(file);
            if (pixels is { } found &&
                found.Width == signature.Width &&
                found.Height == signature.Height &&
                string.Equals(found.Hash, signature.PixelHash, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The same picture was copied again after its optimisation finished. Saving and optimising it a second time would
    /// only leave an identical file behind, so the file already produced goes back on the clipboard instead.
    /// </summary>
    private void RepublishFinishedResult(ClipboardImageEntry entry, uint sequence)
    {
        if (!_autoCopy || _recentImages.GetResult(entry) is not { } path)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // The user may have copied something else while this was queued; never replace newer contents.
                if (!File.Exists(path.Value) || _monitor.CurrentSequence != sequence)
                {
                    return;
                }

                await CopyImageToClipboardAsync(path, null, entry).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Could not put the optimised clipboard image {Path} back on the clipboard.", path.Value);
            }
        });
    }

    /// <summary>
    /// A different clipboard image arrived while older ones are still being optimised. The clipboard holds one
    /// thing, so their results could never be written back; stop them instead of finishing and discarding the work.
    /// </summary>
    private void CancelSupersededImages()
    {
        if (!_autoCopy)
        {
            // Without write-back the optimised file in the images folder is the result, and each one is still wanted.
            return;
        }

        foreach (var requestId in _recentImages.SupersedeInFlight())
        {
            _superseded[requestId] = 0;
            _logger.LogDebug("Cancelling clipboard optimisation {RequestId}; the clipboard now holds a different image.", requestId);
            _coordinator.Cancel(requestId, "Superseded by newer clipboard content");
        }
    }

    private static ItemType? DocumentTypeOf(FilePath filePath)
    {
        if (MediaFormats.IsPdf(filePath))
        {
            return ItemType.Pdf;
        }

        return MediaFormats.IsDocument(filePath) ? ItemType.Document : null;
    }

    private bool ShouldSkipSourceFile(FilePath filePath)
    {
        if (SquishFileGuards.IsSquishGenerated(filePath))
        {
            _logger.LogTrace("Skipping clipboard source {Path}; detected Squish output.", filePath.Value);
            return true;
        }

        if (SquishOptimisationMarker.HasValidMarker(filePath))
        {
            _logger.LogTrace("Skipping clipboard source {Path}; optimisation marker present.", filePath.Value);
            return true;
        }

        if (_optimisedFiles.WasPathRecentlyOptimised(filePath))
        {
            _logger.LogTrace("Skipping clipboard source {Path}; recently optimised.", filePath.Value);
            return true;
        }

        return false;
    }

    private FilePath? PersistClipboardImage(byte[] bytes)
    {
        try
        {
            var directory = FilePath.Images;
            directory.EnsurePathExists();
            var fileName = $"clipboard-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmssfff}-{NanoId.New(6)}.png";
            var path = directory.Append(fileName);
            File.WriteAllBytes(path.Value, bytes);
            return path;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist clipboard image for optimisation.");
            return null;
        }
    }

    private void EnqueueItem(ClipboardItem item, CopyBatch batch)
    {
        if (!_inFlightPaths.TryAdd(item.SourcePath.Value, 0))
        {
            _logger.LogTrace("Clipboard item {Path} is already queued; skipping", item.SourcePath.Value);
            if (item.IsTemporary)
            {
                TryDeleteFile(item.SourcePath);
            }

            DiscardImageEntry(item);
            _ = batch.ContributeAsync(this, null, null);
            return;
        }

        string? requestId = null;
        try
        {
            var metadata = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["source"] = "clipboard",
                ["clipboard.origin"] = item.Origin.ToString()
            };

            OutputBehaviourSettings.ApplyTo(metadata);
            VideoEncoderPresetSettings.ApplyTo(metadata);
            AggressiveOptimisationHelper.Apply(item.ItemType, item.SourcePath, metadata);

            var request = new OptimisationRequest(item.ItemType, item.SourcePath, metadata: metadata);
            requestId = request.RequestId;
            _pending[requestId] = new PendingClipboardWork(item, batch);
            if (item.ImageEntry is { } imageEntry)
            {
                _recentImages.MarkQueued(imageEntry, requestId);
            }

            var ticket = _coordinator.Enqueue(request);
            // The ticket is the single source of truth: it completes for success, failure, cancellation and the
            // "could not queue" path alike, so the in-flight bookkeeping cannot leak. HandleCompletionAsync is idempotent.
            _ = ticket.Completion.ContinueWith(
                static (task, state) =>
                {
                    var (service, id) = ((ClipboardOptimisationService, string))state!;
                    var result = task.Status == TaskStatus.RanToCompletion
                        ? task.Result
                        : task.IsCanceled ? OptimisationResult.Cancelled(id) : OptimisationResult.Failure(id, task.Exception?.GetBaseException().Message);
                    return service.HandleCompletionAsync(result);
                },
                (this, requestId),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to queue clipboard optimisation for {Path}.", item.SourcePath.Value);
            if (requestId is not null && _pending.ContainsKey(requestId))
            {
                _ = HandleCompletionAsync(OptimisationResult.Failure(requestId, ex.Message));
            }
            else
            {
                _inFlightPaths.TryRemove(item.SourcePath.Value, out _);
                DiscardImageEntry(item);
                _ = batch.ContributeAsync(this, null, null);
            }
        }
    }

    private void DiscardImageEntry(ClipboardItem item)
    {
        if (item.ImageEntry is { } entry)
        {
            _recentImages.Discard(entry);
        }
    }

    private async Task FlushBatchAsync(IReadOnlyList<(ClipboardItem Item, FilePath Path)> ready)
    {
        var representative = ready[0].Item;
        if (!CanWriteBack(representative))
        {
            _logger.LogDebug("Clipboard changed while {Count} item(s) were being optimised; leaving the newer clipboard contents alone.", ready.Count);
            return;
        }

        var images = 0;
        var videos = 0;
        foreach (var entry in ready)
        {
            if (entry.Item.IsImage)
            {
                images++;
            }
            else if (entry.Item.IsVideo)
            {
                videos++;
            }
        }

        // A single copied bitmap (screenshot, "Copy image") has to stay the picture, so paste targets that only accept
        // a bitmap keep working. A file copied in Explorer has to stay a file: writing only a bitmap would remove
        // CF_HDROP and Ctrl+V into a folder would stop working.
        // Several files are one file drop: Win+V then has one entry, and paste drops every optimised file.
        if (images == 1 && videos == 0)
        {
            var image = ready.First(entry => entry.Item.IsImage);
            if (image.Item.Origin != ClipboardOrigin.FileDrop)
            {
                await CopyImageToClipboardAsync(image.Path, image.Item, image.Item.ImageEntry).ConfigureAwait(false);
                return;
            }
        }

        await CopyFilesToClipboardAsync(ready.Select(entry => entry.Path).ToArray(), representative).ConfigureAwait(false);
    }

    private FilePath RenameOptimisedClipboardImage(FilePath currentPath)
    {
        string template;
        lock (_settingsGate)
        {
            template = _customTemplate;
        }

        if (string.IsNullOrWhiteSpace(template))
        {
            return currentPath;
        }

        try
        {
            int autoNumber;
            lock (_settingsGate)
            {
                autoNumber = SettingsHost.Get(SettingsRegistry.LastAutoIncrementingNumber);
            }

            var generated = FilePathGenerator.Generate(template, currentPath, ref autoNumber, createDirectories: true);
            if (generated is null)
            {
                _logger.LogWarning("Clipboard naming template '{Template}' produced an invalid path; keeping {Path}", template, currentPath.Value);
                return currentPath;
            }

            var target = generated.Value;
            if (string.IsNullOrWhiteSpace(target.Extension))
            {
                var extension = currentPath.Extension ?? "png";
                target = target.WithExtension(extension);
            }

            target = EnsureUniquePath(target);

            if (!string.Equals(target.Value, currentPath.Value, StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(target.Parent.Value);
                File.Move(currentPath.Value, target.Value, overwrite: false);
                currentPath = target;
            }

            SettingsHost.Set(SettingsRegistry.LastAutoIncrementingNumber, autoNumber);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to apply clipboard naming template to {Path}", currentPath.Value);
        }

        return currentPath;
    }

    private async Task CopyImageToClipboardAsync(FilePath path, ClipboardItem? item, ClipboardImageEntry? replaces)
    {
        System.Drawing.Bitmap? bitmap = null;
        MemoryStream? bitmapStream = null;
        MemoryStream? pngStream = null;

        try
        {
            // Read the bytes before touching the STA thread so the clipboard thread only does clipboard work.
            var fileBytes = await File.ReadAllBytesAsync(path.Value).ConfigureAwait(false);
            // GDI+ cannot decode WebP/AVIF/HEIC (an allowed output format); hand it a PNG of the same pixels instead.
            var imageBytes = Squish.Core.Imaging.ClipboardImageConverter.ToGdiCompatibleBytes(path.Value, fileBytes, out _);
            var copyPath = _copyImageFilePath;
            var includePng = imageBytes.Length >= PngSignature.Length && imageBytes.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature);

            var original = replaces?.Signature.Pixels;
            var written = original is null ? null : HashPixels(imageBytes);
            if (written is { } output && output.Key != original?.Key)
            {
                // A lossless result has the original's pixels; remembering those would block copying the original again.
                _optimisedFiles.RegisterOutputPixels(output.Key);
            }

            var writtenAt = DateTimeOffset.UtcNow;
            var sequence = await _monitor.WriteAsync(
                () =>
                {
                    bitmapStream = new MemoryStream(imageBytes, writable: false);
                    bitmap = new System.Drawing.Bitmap(bitmapStream);
                    var data = new System.Windows.Forms.DataObject();
                    // PNG keeps transparency. CF_DIB is added as well so apps that only understand a bitmap can paste.
                    // Both formats go out in one clipboard update, so Win+V records a single image.
                    if (includePng)
                    {
                        pngStream = new MemoryStream(imageBytes, writable: false);
                        data.SetData("PNG", false, pngStream);
                    }

                    data.SetData(DataFormats.Bitmap, true, bitmap);
                    if (copyPath)
                    {
                        data.SetFileDropList(new StringCollection { path.Value });
                        data.SetData(DataFormats.Text, path.Value);
                    }

                    // autoConvert: false so the marker string is not also offered as CF_UNICODETEXT ("true").
                    data.SetData(ClipboardFormats.OptimisationStatus, false, "true");
                    return data;
                },
                afterWrite: () =>
                {
                    bitmap?.Dispose();
                    bitmapStream?.Dispose();
                    pngStream?.Dispose();
                }).ConfigureAwait(false);

            RememberOwnWrite(item, sequence);

            if (original is { } before && written is { } after)
            {
                _ = RemoveReplacedHistoryEntriesAsync(before, after, replaces!.CreatedAt - CopyLeadTime, writtenAt);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to copy optimised clipboard image {Path} to clipboard", path.Value);
        }
    }

    private static ImagePixels? HashPixels(byte[] imageBytes)
    {
        using var stream = new MemoryStream(imageBytes, writable: false);
        return ImagePixelHasher.TryHash(stream);
    }

    /// <summary>Win+V recorded the image the user copied as well as the optimised one that replaced it; keep only ours.</summary>
    private async Task RemoveReplacedHistoryEntriesAsync(ImagePixels original, ImagePixels written, DateTimeOffset since, DateTimeOffset writtenAt)
    {
        try
        {
            var removed = await ClipboardHistory.RemoveReplacedAsync(original, written, since, writtenAt).ConfigureAwait(false);
            _logger.LogDebug("Removed {Count} clipboard history entries replaced by the optimised image.", removed);
        }
        catch (Exception ex)
        {
            // Cosmetic: the worst case is the extra Win+V entry.
            _logger.LogDebug(ex, "Could not tidy the clipboard history.");
        }
    }

    private async Task CopyFilesToClipboardAsync(IReadOnlyList<FilePath> paths, ClipboardItem item)
    {
        try
        {
            var sequence = await _monitor.WriteAsync(() =>
            {
                var files = new StringCollection();
                foreach (var path in paths)
                {
                    files.Add(path.Value);
                }

                var data = new System.Windows.Forms.DataObject();
                data.SetFileDropList(files);
                data.SetData(DataFormats.Text, string.Join(Environment.NewLine, paths.Select(path => path.Value)));
                data.SetData(ClipboardFormats.OptimisationStatus, false, "true");
                // Win+V does not record copied files, but it would record the path text that goes with them.
                data.SetData(ClipboardFormats.CanIncludeInHistory, false, new byte[sizeof(int)]);
                return data;
            }).ConfigureAwait(false);

            RememberOwnWrite(item, sequence);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to copy {Count} optimised clipboard file(s) to clipboard", paths.Count);
        }
    }

    private void RememberOwnWrite(ClipboardItem? item, uint sequence)
    {
        if (item is null || item.OriginSequence == 0)
        {
            return;
        }

        if (_ownWrites.Count > 64)
        {
            _ownWrites.Clear();
        }

        _ownWrites[item.OriginSequence] = sequence;
    }

    private static FilePath EnsureUniquePath(FilePath desired)
    {
        if (!File.Exists(desired.Value))
        {
            return desired;
        }

        var directory = desired.Parent;
        var stem = desired.Stem;
        var extension = desired.Extension;
        var counter = 2;

        while (true)
        {
            var fileName = extension is null
                ? $"{stem}-{counter}"
                : $"{stem}-{counter}.{extension}";
            var candidate = directory.Append(fileName);
            if (!File.Exists(candidate.Value))
            {
                return candidate;
            }
            counter++;
        }
    }

    private static void TryDeleteFile(FilePath path)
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
            // Best effort cleanup
        }
    }

    private void RegisterOptimisedResult(FilePath path)
    {
        if (!path.Exists)
        {
            return;
        }

        if (_optimisedFiles.TryRegisterFingerprint(path))
        {
            return;
        }

        _optimisedFiles.RegisterPath(path);
    }

    private static bool PathsEqual(FilePath left, FilePath right) => string.Equals(left.Value, right.Value, StringComparison.OrdinalIgnoreCase);

    private void OnSettingChanged(object? sender, SettingChangedEventArgs e)
    {
        if (!IsClipboardSetting(e.Name))
        {
            return;
        }

        RefreshSettings(updateMonitor: true);
    }

    private bool IsClipboardSetting(string name)
    {
        return string.Equals(name, SettingsRegistry.EnableClipboardOptimiser.Name, StringComparison.Ordinal) ||
              string.Equals(name, SettingsRegistry.PauseAutomaticOptimisations.Name, StringComparison.Ordinal) ||
              string.Equals(name, SettingsRegistry.AutoCopyToClipboard.Name, StringComparison.Ordinal) ||
              string.Equals(name, SettingsRegistry.CopyImageFilePath.Name, StringComparison.Ordinal) ||
              string.Equals(name, SettingsRegistry.UseCustomNameTemplateForClipboardImages.Name, StringComparison.Ordinal) ||
              string.Equals(name, SettingsRegistry.CustomNameTemplateForClipboardImages.Name, StringComparison.Ordinal) ||
              string.Equals(name, SettingsRegistry.OptimiseVideoClipboard.Name, StringComparison.Ordinal) ||
            string.Equals(name, SettingsRegistry.OptimiseClipboardFileDrops.Name, StringComparison.Ordinal) ||
              string.Equals(name, SettingsRegistry.OptimiseDocumentClipboard.Name, StringComparison.Ordinal) ||
              string.Equals(name, SettingsRegistry.OptimiseImagePathClipboard.Name, StringComparison.Ordinal);
    }

    private void RefreshSettings(bool updateMonitor)
    {
        lock (_settingsGate)
        {
            _enableClipboard = SettingsHost.Get(SettingsRegistry.EnableClipboardOptimiser);
            _paused = SettingsHost.Get(SettingsRegistry.PauseAutomaticOptimisations);
            _autoCopy = SettingsHost.Get(SettingsRegistry.AutoCopyToClipboard);
            _copyImageFilePath = SettingsHost.Get(SettingsRegistry.CopyImageFilePath);
            _useCustomTemplate = SettingsHost.Get(SettingsRegistry.UseCustomNameTemplateForClipboardImages);
            _customTemplate = SettingsHost.Get(SettingsRegistry.CustomNameTemplateForClipboardImages) ?? string.Empty;
            _optimiseVideoClipboard = SettingsHost.Get(SettingsRegistry.OptimiseVideoClipboard);
            _optimiseClipboardFileDrops = SettingsHost.Get(SettingsRegistry.OptimiseClipboardFileDrops);
            _optimiseImagePathClipboard = SettingsHost.Get(SettingsRegistry.OptimiseImagePathClipboard);
            _optimiseDocumentClipboard = SettingsHost.Get(SettingsRegistry.OptimiseDocumentClipboard);

            // Only read what we will use: decoding a large text blob is wasted work otherwise.
            _monitor.CaptureOptions = new ClipboardCaptureOptions(
                Files: _optimiseClipboardFileDrops || _optimiseDocumentClipboard,
                Image: true,
                Text: _optimiseImagePathClipboard);
        }

        if (updateMonitor)
        {
            UpdateMonitorState();
        }
    }

    private void UpdateMonitorState()
    {
        lock (_stateGate)
        {
            var shouldRun = _enableClipboard && !_paused;
            if (shouldRun && !_monitorRunning)
            {
                _monitor.Start();
                _monitorRunning = true;
                _logger.LogInformation("Clipboard watcher started.");
            }
            else if (!shouldRun && _monitorRunning)
            {
                _monitor.Stop();
                _monitorRunning = false;
                _logger.LogInformation("Clipboard watcher stopped.");
            }
        }
    }

    private sealed class PendingClipboardWork(ClipboardItem item, CopyBatch batch)
    {
        public ClipboardItem Item { get; } = item;
        public CopyBatch Batch { get; } = batch;
    }

    /// <summary>
    /// Items that came from one clipboard copy. The clipboard is updated once, after the last of them finishes.
    /// </summary>
    private sealed class CopyBatch
    {
        private readonly object _gate = new();
        private readonly List<(ClipboardItem Item, FilePath Path)> _ready = new();
        private int _remaining;

        public CopyBatch(int remaining) => _remaining = remaining;

        public Task ContributeAsync(ClipboardOptimisationService owner, ClipboardItem? item, FilePath? path)
        {
            IReadOnlyList<(ClipboardItem Item, FilePath Path)>? flush = null;
            lock (_gate)
            {
                if (_remaining <= 0)
                {
                    return Task.CompletedTask;
                }

                if (item is not null && path is { } readyPath)
                {
                    _ready.Add((item, readyPath));
                }

                if (--_remaining == 0 && _ready.Count > 0)
                {
                    flush = _ready.ToArray();
                }
            }

            return flush is null ? Task.CompletedTask : owner.FlushBatchAsync(flush);
        }
    }
}
