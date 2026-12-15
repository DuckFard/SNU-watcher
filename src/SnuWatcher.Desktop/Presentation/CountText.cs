using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using SnuWatcher.Windows.Presentation.Watches;

namespace SnuWatcher.Desktop.Presentation;

/// <summary>
/// Shows a localized sentence with counts, such as "2 of 3 watches paused.", and follows live language changes. The
/// format comes only from a fixed Ui.* resource; the numbers are the only values placed into it.
/// </summary>
public static class CountText
{
    /// <summary>The sentence to show; null collapses the TextBlock.</summary>
    public static readonly DependencyProperty MessageProperty = DependencyProperty.RegisterAttached(
        "Message", typeof(WatchCountMessage), typeof(CountText), new FrameworkPropertyMetadata(null, OnMessageChanged));
    private static readonly DependencyProperty FormatProperty = DependencyProperty.RegisterAttached(
        "Format", typeof(object), typeof(CountText), new FrameworkPropertyMetadata(null, OnFormatChanged));

    /// <summary>Read the shown sentence.</summary>
    public static WatchCountMessage? GetMessage(DependencyObject target) => (WatchCountMessage?)target.GetValue(MessageProperty);

    /// <summary>Set the sentence to show.</summary>
    public static void SetMessage(DependencyObject target, WatchCountMessage? value) => target.SetValue(MessageProperty, value);

    private static void OnMessageChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not TextBlock text) throw new ArgumentException("CountText requires a TextBlock.");
        if (args.NewValue is not WatchCountMessage message)
        {
            text.ClearValue(FormatProperty);
            text.ClearValue(TextBlock.TextProperty);
            text.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Collapsed);
            return;
        }
        var key = message.Key;
        if (key.Length is < 4 or > 128 || !key.StartsWith("Ui.", StringComparison.Ordinal)
            || Array.Exists(key.ToCharArray(), value => !char.IsAsciiLetterOrDigit(value) && value != '.'))
            throw new ArgumentException("An explicit Ui.* resource key is required.");
        text.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Visible);
        text.SetResourceReference(FormatProperty, key);
        Render(text);
    }

    private static void OnFormatChanged(DependencyObject target, DependencyPropertyChangedEventArgs args) => Render((TextBlock)target);

    private static void Render(TextBlock text)
    {
        if (GetMessage(text) is not { } message || text.GetValue(FormatProperty) is not string format) return;
        string shown;
        try { shown = string.Format(CultureInfo.InvariantCulture, format, message.Count, message.Total); }
        catch (FormatException) { shown = format; }
        text.SetCurrentValue(TextBlock.TextProperty, shown);
    }
}
