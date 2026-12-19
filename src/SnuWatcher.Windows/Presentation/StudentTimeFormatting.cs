using System.Globalization;

namespace SnuWatcher.Windows.Presentation;

internal static class StudentTimeFormatting
{
    internal static string Format(DateTimeOffset? value) =>
        value?.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) ?? "";
}
