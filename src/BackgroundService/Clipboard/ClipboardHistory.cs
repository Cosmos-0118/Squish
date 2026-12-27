using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;

namespace Squish.BackgroundService.Clipboard;

/// <summary>One image in the Win+V clipboard history.</summary>
internal sealed record ClipboardHistoryImage(string Id, DateTimeOffset Timestamp, ImagePixels Pixels);

/// <summary>
/// Keeps Win+V to one entry per picture. Windows records the image the user copied and then, separately, the optimised
/// image Squish puts in its place, so every copy showed up twice. Once the optimised image is in the history, the
/// entry it replaces is removed.
/// </summary>
/// <remarks>
/// The history is only reachable through WinRT. It is called through the raw ABI here because the C# projection would add
/// a 25 MB assembly to the app and a Windows SDK target framework to every project, for five method calls.
/// </remarks>
[SupportedOSPlatform("windows")]
internal static class ClipboardHistory
{
    // Windows adds a clipboard change to the history asynchronously, usually within a few hundred milliseconds.
    private static readonly TimeSpan IngestTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan IngestPoll = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan AsyncTimeout = TimeSpan.FromSeconds(2);

    // DateTimeOffset tick count of the WinRT/FILETIME epoch, 1 January 1601.
    private const long WinRtEpochTicks = 504911232000000000;

    private static readonly Guid ClipboardStatics2 = new("D2AC1B6A-D29F-554B-B303-F0452345FE02");
    private static readonly Guid AsyncInfo = new("00000036-0000-0000-C000-000000000046");
    private static readonly Guid StreamInterface = new("0000000C-0000-0000-C000-000000000046");

    /// <summary>
    /// Waits for the image written at <paramref name="writtenAt"/> to reach the history, then removes the entries it
    /// replaces. Does nothing when the history is off or the written image never shows up in it (Windows skips items
    /// over 4 MB), so the user is never left without an entry for what they copied.
    /// </summary>
    /// <returns>The number of entries removed.</returns>
    public static Task<int> RemoveReplacedAsync(ImagePixels original, ImagePixels written, DateTimeOffset since, DateTimeOffset writtenAt) =>
        RunOnStaAsync(() =>
        {
            var deadline = Environment.TickCount64 + (long)IngestTimeout.TotalMilliseconds;
            while (true)
            {
                Pause(IngestPoll);
                if (Read(since) is not { } images)
                {
                    return 0;
                }

                if (SelectReplaced(images, original, written, writtenAt) is { } replaced)
                {
                    return replaced.Count == 0 ? 0 : Delete(replaced);
                }

                if (Environment.TickCount64 >= deadline)
                {
                    return 0;
                }
            }
        });

    /// <summary>
    /// The entries made redundant by the written image, or null while that image is not in the history yet. An entry
    /// counts when its pixels match exactly, so a different picture copied in the same moment is never touched. Windows
    /// stores images flattened, on a background that depends on the program they were copied from, so a transparent
    /// original cannot match; it is recognised as the entry right before ours with the same size. The clipboard had not
    /// changed since that copy, or nothing would have been written.
    /// </summary>
    internal static IReadOnlyList<string>? SelectReplaced(IReadOnlyList<ClipboardHistoryImage> images, ImagePixels original, ImagePixels written, DateTimeOffset writtenAt)
    {
        var ours = images
            .Where(image => image.Timestamp >= writtenAt && image.Pixels.Key == written.Key)
            .MaxBy(image => image.Timestamp);
        if (ours is null)
        {
            return null;
        }

        var flattened = original.HasTransparency
            ? images.Where(image => image.Timestamp < writtenAt).MaxBy(image => image.Timestamp)
            : null;
        if (flattened is not null && (flattened.Pixels.Width != original.Width || flattened.Pixels.Height != original.Height))
        {
            flattened = null;
        }

        // Entries newer than ours are the user copying the picture again; that copy has its own write to clean up after it.
        return images
            .Where(image => image.Timestamp <= ours.Timestamp &&
                            !string.Equals(image.Id, ours.Id, StringComparison.Ordinal) &&
                            (image.Pixels.Key == original.Key || image.Pixels.Key == written.Key || ReferenceEquals(image, flattened)))
            .Select(image => image.Id)
            .ToArray();
    }

    /// <summary>
    /// The clipboard history class can only be activated in a single-threaded apartment. It gets a short-lived thread of
    /// its own: waiting for the history on the monitor's thread would hold up the next copy.
    /// </summary>
    internal static Task<T> RunOnStaAsync<T>(Func<T> func)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.SetResult(func());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "SquishClipboardHistory"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    /// <summary>Waits while still pumping COM calls, which Thread.Sleep would not do on an STA thread.</summary>
    private static void Pause(TimeSpan time) => Thread.CurrentThread.Join(time);

    /// <summary>
    /// Images added to the history since the given time, or null when the history is off. Call on an STA thread.
    /// </summary>
    internal static IReadOnlyList<ClipboardHistoryImage>? Read(DateTimeOffset since)
    {
        List<ClipboardHistoryImage>? images = null;
        ForEachItem(item =>
        {
            images ??= [];
            if (item == IntPtr.Zero)
            {
                return;
            }

            var timestamp = GetTimestamp(item);
            if (timestamp >= since && TryHashImage(item) is { } pixels)
            {
                images.Add(new ClipboardHistoryImage(GetId(item), timestamp, pixels));
            }
        });
        return images;
    }

    private static unsafe int Delete(IReadOnlyCollection<string> ids)
    {
        var removed = 0;
        using var statics = GetStatics();
        ForEachItem(item =>
        {
            if (item == IntPtr.Zero || !ids.Contains(GetId(item)))
            {
                return;
            }

            byte deleted;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, byte*, int>)Slot(statics.Pointer, 8))(statics.Pointer, item, &deleted));
            removed += deleted;
        });
        return removed;
    }

    /// <summary>
    /// Calls <paramref name="visit"/> once with a null pointer when the history can be read, then once for each item.
    /// </summary>
    private static unsafe void ForEachItem(Action<IntPtr> visit)
    {
        using var statics = GetStatics();
        byte enabled;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)Slot(statics.Pointer, 10))(statics.Pointer, &enabled));
        if (enabled == 0)
        {
            return;
        }

        using var operation = new ComRef(GetPointer(statics.Pointer, 6));
        using var result = new ComRef(Await(operation.Pointer));
        int status;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(result.Pointer, 6))(result.Pointer, &status));
        if (status != 0)
        {
            return;
        }

        visit(IntPtr.Zero);
        using var items = new ComRef(GetPointer(result.Pointer, 7));
        uint count;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)Slot(items.Pointer, 7))(items.Pointer, &count));
        for (uint i = 0; i < count; i++)
        {
            IntPtr raw;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Slot(items.Pointer, 6))(items.Pointer, i, &raw));
            using var item = new ComRef(raw);
            visit(item.Pointer);
        }
    }

    private static unsafe string GetId(IntPtr item)
    {
        var text = GetPointer(item, 6);
        try
        {
            uint length;
            var buffer = WindowsGetStringRawBuffer(text, &length);
            return new string(buffer, 0, (int)length);
        }
        finally
        {
            _ = WindowsDeleteString(text);
        }
    }

    private static unsafe DateTimeOffset GetTimestamp(IntPtr item)
    {
        long ticks;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, long*, int>)Slot(item, 7))(item, &ticks));
        return new DateTimeOffset(ticks + WinRtEpochTicks, TimeSpan.Zero);
    }

    private static ImagePixels? TryHashImage(IntPtr item)
    {
        try
        {
            using var content = new ComRef(GetPointer(item, 8));
            using var bitmapOperation = new ComRef(GetPointer(content.Pointer, 18));
            using var reference = new ComRef(Await(bitmapOperation.Pointer));
            using var openOperation = new ComRef(GetPointer(reference.Pointer, 6));
            using var randomAccess = new ComRef(Await(openOperation.Pointer));
            Check(CreateStreamOverRandomAccessStream(randomAccess.Pointer, in StreamInterface, out var stream));
            try
            {
                using var bytes = new MemoryStream(ReadAll(stream), writable: false);
                return ImagePixelHasher.TryHash(bytes);
            }
            finally
            {
                Marshal.ReleaseComObject(stream);
            }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException or NotImplementedException or TimeoutException or IOException)
        {
            // Not an image, or its content is already gone.
            return null;
        }
    }

    private static unsafe byte[] ReadAll(IStream stream)
    {
        stream.Stat(out var stat, 1);
        if (stat.cbSize is <= 0 or > int.MaxValue)
        {
            return [];
        }

        var bytes = new byte[stat.cbSize];
        stream.Seek(0, 0, IntPtr.Zero);
        uint read;
        stream.Read(bytes, bytes.Length, (IntPtr)(&read));
        return read == bytes.Length ? bytes : throw new IOException("The clipboard history image could not be read completely.");
    }

    private static ComRef GetStatics()
    {
        const string className = "Windows.ApplicationModel.DataTransfer.Clipboard";
        Check(WindowsCreateString(className, className.Length, out var name));
        try
        {
            Check(RoGetActivationFactory(name, in ClipboardStatics2, out var factory));
            return new ComRef(factory);
        }
        finally
        {
            _ = WindowsDeleteString(name);
        }
    }

    /// <summary>Blocks until an <c>IAsyncOperation&lt;T&gt;</c> finishes and returns its (interface) result.</summary>
    private static unsafe IntPtr Await(IntPtr operation)
    {
        Check(Marshal.QueryInterface(operation, in AsyncInfo, out var infoPointer));
        using var info = new ComRef(infoPointer);
        var deadline = Environment.TickCount64 + (long)AsyncTimeout.TotalMilliseconds;
        while (true)
        {
            int status;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, int*, int>)Slot(info.Pointer, 7))(info.Pointer, &status));
            if (status != 0)
            {
                // Completed, cancelled or failed: GetResults returns the matching HRESULT.
                return GetPointer(operation, 8);
            }

            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("The clipboard history did not respond.");
            }

            Pause(TimeSpan.FromMilliseconds(2));
        }
    }

    // Slots 0-2 are IUnknown and 3-5 IInspectable, so an interface's own first method is slot 6.
    private static unsafe IntPtr Slot(IntPtr instance, int index) => (*(IntPtr**)instance)[index];

    /// <summary>Calls a method whose only parameter is an output pointer.</summary>
    private static unsafe IntPtr GetPointer(IntPtr instance, int slot)
    {
        IntPtr value;
        Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(instance, slot))(instance, &value));
        return value != IntPtr.Zero ? value : throw new InvalidOperationException("The clipboard history returned nothing.");
    }

    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);

    private readonly struct ComRef(IntPtr pointer) : IDisposable
    {
        public IntPtr Pointer { get; } = pointer;

        public void Dispose()
        {
            if (Pointer != IntPtr.Zero)
            {
                Marshal.Release(Pointer);
            }
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr className, in Guid interfaceId, out IntPtr factory);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("combase.dll", CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, int length, out IntPtr text);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr text);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("combase.dll")]
    private static extern unsafe char* WindowsGetStringRawBuffer(IntPtr text, uint* length);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("shcore.dll")]
    private static extern int CreateStreamOverRandomAccessStream(IntPtr randomAccessStream, in Guid interfaceId, out IStream stream);
}
