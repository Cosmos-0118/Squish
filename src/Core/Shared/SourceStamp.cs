using System;
using System.IO;

namespace Squish.Core.Shared;

/// <summary>
/// What a source file looked like when a job started reading it. Jobs start within milliseconds of a file appearing, so a
/// program that saves twice may still write to it while it is being optimised; replacing it then would throw that away.
/// </summary>
internal readonly record struct SourceStamp(long Length, DateTime LastWriteUtc)
{
    public const string ChangedMessage = "File changed while it was being optimised; left untouched";

    public static SourceStamp Take(FilePath path)
    {
        try
        {
            var info = new FileInfo(path.Value);
            return info.Exists ? new SourceStamp(info.Length, info.LastWriteTimeUtc) : default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    /// <summary>True when the file still is what this stamp was taken from.</summary>
    public bool Matches(FilePath path) => Take(path) == this;
}
