using System;
using System.IO;

namespace SnuWatcher.Desktop;

/// <summary>
/// The name and icon Windows shows in the header of every SNU Watcher notification. Without them, Windows App SDK
/// derives the name from the notification identity and shows "SnuWatcher".
/// </summary>
internal static class NativeNotificationRegistration
{
    /// <summary>The product name, as in the Start menu and the window title.</summary>
    internal const string DisplayName = "SNU Watcher";

    /// <summary>The icon file published beside the executable.</summary>
    internal const string IconRelativePath = @"Assets\SnuWatcher.png";

    /// <summary>The icon beside the executable as a file URI, or null when it is missing (a development build).</summary>
    internal static Uri? IconUri(string applicationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationDirectory);
        var path = Path.GetFullPath(Path.Combine(applicationDirectory, IconRelativePath));
        return File.Exists(path) ? new Uri(path) : null;
    }
}
