using System.Windows;
using System.Windows.Input;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Common;

internal static class HeldKeyInput
{
    internal static void Down(Key key, bool repeat = false) =>
        Assert.Equal(repeat, Send(key, Keyboard.PreviewKeyDownEvent).IsRepeat);

    internal static void Up(Key key) => Send(key, Keyboard.PreviewKeyUpEvent);

    private static KeyEventArgs Send(Key key, RoutedEvent routedEvent)
    {
        var target = Assert.IsAssignableFrom<UIElement>(Keyboard.FocusedElement);
        var source = Assert.IsAssignableFrom<PresentationSource>(PresentationSource.FromVisual(target));
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
            { RoutedEvent = routedEvent, Source = target };
        // WPF marks the second preview down and promotes unhandled input to KeyDown.
        InputManager.Current.ProcessInput(args);
        return args;
    }
}
