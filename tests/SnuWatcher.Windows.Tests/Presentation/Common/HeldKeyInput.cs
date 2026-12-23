using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using Xunit;

namespace SnuWatcher.Windows.Tests.Presentation.Common;

internal static class HeldKeyInput
{
    internal static void Down(Key key, bool repeat = false) =>
        Assert.Equal(repeat, Send(key, Keyboard.PreviewKeyDownEvent).IsRepeat);

    internal static void Up(Key key) => Send(key, Keyboard.PreviewKeyUpEvent);

    internal static void NativeEnterRepeat(UIElement target)
    {
        var source = Assert.IsType<HwndSource>(PresentationSource.FromVisual(target));
        var message = new MSG
        {
            hwnd = source.Handle,
            message = 0x0100,
            wParam = 0x0D,
            lParam = (1 << 30) | (0x1C << 16) | 1,
            time = Environment.TickCount
        };
        if (!ComponentDispatcher.RaiseThreadMessage(ref message))
            SendMessage(message.hwnd, message.message, message.wParam, message.lParam);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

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
