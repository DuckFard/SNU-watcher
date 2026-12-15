using System.Security.Cryptography;

namespace SnuWatcher.Windows;

internal static class ReplacingFile
{
    internal static void Write(string path, ReadOnlySpan<byte> content)
    {
        var temporary = GetTemporaryPath(path);
        // A failed CreateNew does not give this save ownership of the temporary path.
        var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        try
        {
            using (file)
            {
                file.Write(content);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    internal static string GetTemporaryPath(string path)
    {
        const string alphabet = "abcdefghijklmnopqrstuvwxyz0123456789";
        var directory = Path.GetDirectoryName(path)!;
        var name = Path.GetFileName(path);
        var suffix = RandomNumberGenerator.GetString(alphabet, 8) + ".tmp";
        var temporaryName = name + "." + suffix;
        var temporary = Path.Combine(directory, temporaryName);
        if (temporaryName.Length <= 255 && temporary.Length <= 259) return temporary;

        while (string.Equals(name, suffix, StringComparison.OrdinalIgnoreCase))
            suffix = RandomNumberGenerator.GetString(alphabet, 8) + ".tmp";
        return Path.Combine(directory, suffix);
    }
}
