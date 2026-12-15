using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Windows.Data;
using SnuWatcher.Core;

namespace SnuWatcher.Desktop.Presentation;

/// <summary>Binds a stable candidate row to the current selection without recreating its checkbox.</summary>
public sealed class SectionSelectionConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [SectionKey key, ImmutableHashSet<SectionKey> selected] && selected.Contains(key);

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
