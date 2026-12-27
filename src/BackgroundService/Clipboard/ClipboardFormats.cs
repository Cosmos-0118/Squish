namespace Squish.BackgroundService.Clipboard;

internal static class ClipboardFormats
{
    /// <summary>
    /// Custom clipboard marker added to prevent re-processing items created by Squish itself.
    /// Matches the macOS pasteboard type for parity.
    /// </summary>
    public const string OptimisationStatus = "squish.optimisation.status";

    /// <summary>
    /// Set by Windows when the user picks an entry in Win+V: it puts that entry back on the clipboard to paste it. None of
    /// the custom formats survive the history, so our own marker is gone and the image would look like a new copy.
    /// </summary>
    public const string HistoryItemId = "ClipboardHistoryItemId";

    /// <summary>Documented opt-out for clipboard listeners; password managers and the Win+V paste both set it.</summary>
    public const string ExcludeFromMonitors = "ExcludeClipboardContentFromMonitorProcessing";

    /// <summary>A DWORD of 0 keeps the clipboard contents out of the Win+V history.</summary>
    public const string CanIncludeInHistory = "CanIncludeInClipboardHistory";
}
