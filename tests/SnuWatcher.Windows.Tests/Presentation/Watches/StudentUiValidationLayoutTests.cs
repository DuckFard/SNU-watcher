using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SnuWatcher.Desktop.Presentation;
using SnuWatcher.Desktop.Runtime;
using SnuWatcher.Desktop.Views;
using SnuWatcher.Windows.Presentation.Common;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Watches;

[Collection(WpfResourceCollection.Name)]
public sealed class StudentUiValidationLayoutTests
{
    [Theory]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public Task RemovalTextAllowsSubpixelOverhangButRejectsClipping(double scale) => WithWindowAsync(async window =>
    {
        var font = new FontFamily(new Uri("pack://application:,,,/SnuWatcher.Windows.Tests;component/"), "./Fonts/#Noto Sans KR");
        var text = new TextBlock
        {
            Text = (string)window.FindResource("Ui.WatchRemoved"),
            FontFamily = font,
            FontSize = 14,
            Width = 200,
            Height = 32,
            TextWrapping = TextWrapping.Wrap
        };
        var viewport = new Canvas { Width = 220, Height = 80, ClipToBounds = true, Background = Brushes.White };
        viewport.Children.Add(text);
        window.Content = viewport;
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);
        VisualTreeHelper.SetRootDpi(window, new DpiScale(scale, scale));
        window.UpdateLayout();

        Assert.Equal("Your watch was removed.", text.Text);
        Assert.Equal(scale, VisualTreeHelper.GetDpi(text).PixelsPerDip);
        var typeface = new Typeface(font, text.FontStyle, text.FontWeight, text.FontStretch);
        Assert.True(typeface.TryGetGlyphTypeface(out var glyphs));
        Assert.EndsWith("NotoSansKR-Regular.otf", glyphs.FontUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
        Assert.True(StudentUiValidation.IsRenderedTextVisible(text, window, allowWrap: true));

        Canvas.SetLeft(text, -1);
        window.UpdateLayout();
        Assert.False(StudentUiValidation.IsRenderedTextVisible(text, window, allowWrap: true));
    });

    [Theory]
    [InlineData(Visibility.Collapsed, true, "ui_bound_button_missing")]
    [InlineData(Visibility.Visible, false, "ui_second_watch_wide_remove_unreachable")]
    [InlineData(Visibility.Visible, true, null)]
    public Task CompactResizeRequiresReachableWideRemove(Visibility visibility, bool enabled, string? code) => WithWindowAsync(async window =>
    {
        await using var command = new UiAsyncCommand(_ => Task.CompletedTask, new WpfUiDispatcher(window.Dispatcher), _ => { });
        var remove = new Button { Width = 100, Height = 36, Command = command, Visibility = visibility, IsEnabled = enabled };
        window.Content = remove;
        window.UpdateLayout();

        var wideWidth = window.ActualWidth;
        Assert.True(wideWidth >= MyWatchesView.CompactWidth);

        if (code is null)
        {
            await StudentUiValidation.NarrowForWatchRemovalAsync(window, command);
            Assert.True(remove.IsKeyboardFocused);
            Assert.True(window.ActualWidth < MyWatchesView.CompactWidth);
            return;
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StudentUiValidation.NarrowForWatchRemovalAsync(window, command));
        Assert.Equal(code, error.Message);
        window.UpdateLayout();
        Assert.Equal(wideWidth, window.ActualWidth);
    });

    private static async Task WithWindowAsync(Func<Window, Task> exercise)
    {
        var ui = await WatchListViewTests.GetDispatcherAsync();
        await ui.InvokeAsync(async () =>
        {
            var window = new Window
            {
                Left = SystemParameters.VirtualScreenLeft - 1400,
                Top = SystemParameters.VirtualScreenTop - 900,
                Width = 960,
                Height = 430,
                ShowInTaskbar = false,
                ShowActivated = false,
                WindowStyle = WindowStyle.ToolWindow
            };
            try
            {
                window.Show();
                await exercise(window);
            }
            finally { window.Close(); }
        }).Task.Unwrap().WaitAsync(TimeSpan.FromSeconds(15));
    }
}
