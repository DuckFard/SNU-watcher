using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace SnuWatcher.Desktop.Presentation;

/// <summary>
/// Shows a date box's empty placeholder in the interface language. WPF's own placeholder ("Select a date") follows the
/// Windows display language, not the app's KR | EN choice, so the Korean interface showed English.
/// </summary>
public static class DatePickerPlaceholder
{
    /// <summary>The placeholder text; bind it to a Ui.* string resource so it follows language changes.</summary>
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(DatePickerPlaceholder), new FrameworkPropertyMetadata(null, OnTextChanged));

    /// <summary>Reads the placeholder text.</summary>
    public static string? GetText(DependencyObject target) => (string?)target.GetValue(TextProperty);

    /// <summary>Sets the placeholder text.</summary>
    public static void SetText(DependencyObject target, string? value) => target.SetValue(TextProperty, value);

    private static void OnTextChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not DatePicker picker) throw new ArgumentException("DatePickerPlaceholder requires a DatePicker.");
        // The template can be applied again (for example after a theme change), so apply on every load as well.
        picker.Loaded -= OnLoaded;
        picker.Loaded += OnLoaded;
        Apply(picker);
    }

    private static void OnLoaded(object sender, RoutedEventArgs args) => Apply((DatePicker)sender);

    private static void Apply(DatePicker picker)
    {
        picker.ApplyTemplate();
        if (picker.Template?.FindName("PART_TextBox", picker) is not DatePickerTextBox box) return;
        box.ApplyTemplate();
        // The text box binds this part to its own English watermark; a local value replaces that binding.
        if (box.Template?.FindName("PART_Watermark", box) is ContentControl watermark)
            watermark.Content = GetText(picker);
    }
}
