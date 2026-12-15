using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SnuWatcher.Application.Watches.Backup;

namespace SnuWatcher.Windows.Presentation.Settings;

/// <summary>
/// Bounded file work for student-chosen watch backups, off the UI thread. Reading refuses anything over
/// <see cref="WatchBackupLimits.MaximumBytes"/> before parsing.
/// </summary>
public static class WatchBackupFiles
{
    /// <summary>Flushes a temporary file before moving it over the destination. Once writing begins it is retained despite late cancellation.</summary>
    public static Task<WatchBackupSaveOutcome> SaveAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default)
    {
        RequireFilePath(path);
        if (content.Length is 0 or > WatchBackupLimits.MaximumBytes) throw new ArgumentOutOfRangeException(nameof(content));
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var temporary = Path.Combine(Path.GetDirectoryName(path)!, Path.GetRandomFileName());
            var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
            try
            {
                using (file)
                {
                    file.Write(content.Span);
                    file.Flush(flushToDisk: true);
                }
                File.Move(temporary, path, overwrite: true);
                return WatchBackupSaveOutcome.Saved;
            }
            catch
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                throw;
            }
        }, cancellationToken);
    }

    /// <summary>Reads one whole file of at most the backup bound; a larger file is refused without reading it all.</summary>
    public static Task<ReadOnlyMemory<byte>> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        RequireFilePath(path);
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan);
            if (file.Length > WatchBackupLimits.MaximumBytes) throw new WatchBackupFormatException(WatchBackupRejection.TooLarge);
            // The length can change while reading; never accept more than the bound.
            var buffer = new byte[WatchBackupLimits.MaximumBytes + 1];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = file.Read(buffer, total, buffer.Length - total)) > 0)
            {
                total += read;
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (total > WatchBackupLimits.MaximumBytes) throw new WatchBackupFormatException(WatchBackupRejection.TooLarge);
            return (ReadOnlyMemory<byte>)buffer.AsMemory(0, total);
        }, cancellationToken);
    }

    private static void RequireFilePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Path.IsPathFullyQualified(path) || string.IsNullOrEmpty(Path.GetFileName(path)))
            throw new ArgumentException("Select an absolute file.", nameof(path));
    }
}
