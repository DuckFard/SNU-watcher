using System.Globalization;
using SnuWatcher.Core;

namespace SnuWatcher.Windows.Presentation;

internal static class StudentTimeFormatting
{
    internal static string Format(DateTimeOffset? value) =>
        value is { } time
            ? TimeZoneInfo.ConvertTime(time, WatchExpiry.DefaultZone).ToString("yyyy-MM-dd HH:mm:ss 'KST'", CultureInfo.InvariantCulture)
            : "";
}
