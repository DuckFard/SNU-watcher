using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace SnuWatcher.Desktop.Runtime;

internal static partial class StudentUiValidation
{
    /// <summary>
    /// Every My watches column header is fully on screen, without scrolling sideways. A star-width column can keep a
    /// width from an earlier, wider layout and push the last column out of view.
    /// </summary>
    private static void RequireWatchColumnsVisible(Window window)
    {
        var grid = Named<DataGrid>(window, "WatchRows");
        grid.UpdateLayout();
        var headers = Visuals<DataGridColumnHeader>(grid).Where(header => header.Column is not null && header.IsVisible).ToArray();
        Require(headers.Length == grid.Columns.Count, "ui_watch_columns_missing");
        foreach (var header in headers)
        {
            var visible = VisibleBounds(header, window);
            Require(!visible.IsEmpty && visible.Width >= header.ActualWidth - 1, "ui_watch_columns_clipped");
        }
    }

    /// <summary>The empty date box shows its placeholder in the interface language, not WPF's English "Select a date".</summary>
    private static void RequireLocalizedDatePlaceholder(Window window, string name)
    {
        var expected = window.TryFindResource("Ui.SelectDate") as string ?? throw new InvalidOperationException("ui_date_placeholder_missing");
        var picker = Named<DatePicker>(window, name);
        picker.UpdateLayout();
        var texts = Visuals<DatePickerTextBox>(picker).SelectMany(box => Visuals<TextBlock>(box)).Select(block => block.Text ?? "").ToArray();
        Require(texts.Contains(expected) && !texts.Any(text => text.Contains("Select a date", StringComparison.Ordinal) && text != expected),
            "ui_date_placeholder_not_localized");
    }
}
