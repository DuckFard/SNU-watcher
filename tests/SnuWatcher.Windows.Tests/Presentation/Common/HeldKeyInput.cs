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

    internal static void Up(Key key, UIElement? target = null) => Send(key, Keyboard.PreviewKeyUpEvent, target);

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

    internal static void Press(UIElement target, Key key, Action? afterDown = null)
    {
        var savedState = new byte[256];
        Assert.True(GetKeyboardState(savedState));
        // WPF reads Win32 Shift for Tab direction and mouse-button state for Space.
        // A synthetic press should use neither held modifiers nor held mouse buttons.
        Assert.True(SetKeyboardState(Array.ConvertAll(savedState, state => (byte)(state & 1))));
        try
        {
            try
            {
                Send(key, Keyboard.PreviewKeyDownEvent, target);
                afterDown?.Invoke();
            }
            finally
            {
                Send(key, Keyboard.PreviewKeyUpEvent, target);
            }
        }
        finally
        {
            Assert.True(SetKeyboardState(savedState));
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardState([Out] byte[] state);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKeyboardState(byte[] state);

    private static KeyEventArgs Send(Key key, RoutedEvent routedEvent, UIElement? target = null)
    {
        target ??= Assert.IsAssignableFrom<UIElement>(Keyboard.FocusedElement);
        var source = Assert.IsAssignableFrom<PresentationSource>(PresentationSource.FromVisual(target));
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
            { RoutedEvent = routedEvent, Source = target };
        // WPF marks the second preview down and promotes unhandled input to KeyDown.
        InputManager.Current.ProcessInput(args);
        return args;
    }
}
