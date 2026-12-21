using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SnuWatcher.Windows.Presentation.Common;

namespace SnuWatcher.Desktop.Runtime;

internal static partial class StudentUiValidation
{
    private const double CompactWatchWidth = 800;

    internal static async Task NarrowForWatchRemovalAsync(Window window, UiAsyncCommand command)
    {
        await RequireReachableAsync(BoundButton(window, command), window, "ui_second_watch_wide_remove_unreachable");
        window.Width = CompactWatchWidth;
        await PumpUiAsync(window);
    }

    private static IEnumerable<T> Visuals<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T item) yield return item;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
            foreach (var child in Visuals<T>(VisualTreeHelper.GetChild(parent, index))) yield return child;
    }

    private static Button BoundButton(Window window, UiAsyncCommand command) =>
        Visuals<Button>(window).FirstOrDefault(button => button.IsVisible && ReferenceEquals(button.Command, command))
        ?? throw new InvalidOperationException("ui_bound_button_missing");

    private static Task PumpUiAsync(Window window) => window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle).Task;

    private static void Require(bool condition, string code)
    { if (!condition) throw new InvalidOperationException(code); }

    private static Rect VisibleBounds(FrameworkElement element, Window window)
    {
        var visible = element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));
        for (DependencyObject? ancestor = element; ancestor is not null; ancestor = VisualTreeHelper.GetParent(ancestor))
        {
            if (ancestor is UIElement clip && (clip.ClipToBounds || clip is ScrollContentPresenter or ScrollViewer or DataGrid || clip.Clip is not null))
            {
                var local = clip.Clip?.Bounds ?? new Rect(clip.RenderSize);
                visible.Intersect(clip.TransformToAncestor(window).TransformBounds(local));
            }
            if (ReferenceEquals(ancestor, window)) break;
        }
        visible.Intersect(ClientBounds(window));
        return visible;
    }

    internal static bool IsRenderedTextVisible(TextBlock block, Window window, bool allowWrap = false)
    {
        if (!block.IsVisible || string.IsNullOrEmpty(block.Text)) return false;
        var visible = VisibleBounds(block, window);
        if (visible.IsEmpty || visible.Height < 12) return false;
        var dpi = VisualTreeHelper.GetDpi(block);
        var text = new FormattedText(block.Text, CultureInfo.CurrentUICulture, block.FlowDirection,
            new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch), block.FontSize,
            Brushes.Black, dpi.PixelsPerDip);
        var available = block.ActualWidth - block.Padding.Left - block.Padding.Right;
        if (available <= 0 || !allowWrap && available < text.WidthIncludingTrailingWhitespace) return false;
        text.MaxTextWidth = available;
        text.TextAlignment = block.TextAlignment;
        var glyphs = text.BuildGeometry(new Point(block.Padding.Left, block.Padding.Top)).Bounds;
        if (glyphs.IsEmpty) return false;
        var required = block.TransformToAncestor(window).TransformBounds(glyphs);
        // Font outlines can overhang their layout edge by a fraction of a device pixel.
        const double subpixel = 1d / 16;
        visible.Inflate(subpixel / dpi.DpiScaleX, subpixel / dpi.DpiScaleY);
        return visible.Contains(required);
    }

    private static Rect ClientBounds(Window window)
    {
        var painted = VisualTreeHelper.GetContentBounds(window);
        if (!painted.IsEmpty && painted.Width > 0 && painted.Height > 0) return painted;
        if (VisualTreeHelper.GetChildrenCount(window) > 0 && VisualTreeHelper.GetChild(window, 0) is FrameworkElement client)
            return client.TransformToAncestor(window).TransformBounds(new Rect(client.RenderSize));
        return new Rect(window.RenderSize);
    }

    private static async Task RequireReachableAsync(FrameworkElement control, Window window, string code)
    {
        Require(control.IsVisible && control.IsEnabled, code);
        control.BringIntoView(); await PumpUiAsync(window);
        var actual = control.TransformToAncestor(window).TransformBounds(new Rect(control.RenderSize));
        var visible = VisibleBounds(control, window);
        var tolerant = visible; tolerant.Inflate(1, 1);
        Require(!actual.IsEmpty && actual.Width > 0 && actual.Height >= 20 && tolerant.Contains(actual), code);
        Require(control.Focus(), code + "_focus");
    }
}
