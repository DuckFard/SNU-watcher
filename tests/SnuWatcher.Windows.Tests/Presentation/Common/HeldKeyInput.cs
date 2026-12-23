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

    internal static void NativeEnterRepeat(UIElement target) => NativeEnterDown(target, repeat: true);

    internal static void NativeEnterDown(UIElement target, bool repeat = false) =>
        SendNativeEnter(WindowHandle(target), keyUp: false, repeat);

    internal static void NativeEnterUp(UIElement target) =>
        SendNativeEnter(WindowHandle(target), keyUp: true, repeat: true);

    internal static void ReleaseEnterInNativeWindow(Window returnWindow)
    {
        const int popup = unchecked((int)0x80000000);
        const int toolWindow = 0x80;
        const int showWithoutActivation = 4;
        var other = CreateWindowEx(toolWindow, "STATIC", "", popup,
            (int)SystemParameters.VirtualScreenLeft - 1400, (int)SystemParameters.VirtualScreenTop - 900,
            1, 1, 0, 0, 0, 0);
        Assert.NotEqual(IntPtr.Zero, other);
        var returnHandle = WindowHandle(returnWindow);
        try
        {
            ShowWindow(other, showWithoutActivation);
            SetFocus(other);
            Assert.Equal(other, GetFocus());
            Assert.False(returnWindow.IsActive);
            // The native control receives the release without passing it to WPF's KeyboardDevice.
            SendNativeEnter(other, keyUp: true, repeat: true);
        }
        finally
        {
            SetFocus(returnHandle);
            DestroyWindow(other);
        }
        Assert.Equal(returnHandle, GetFocus());
    }

    private static IntPtr WindowHandle(UIElement target) =>
        Assert.IsType<HwndSource>(PresentationSource.FromVisual(target)).Handle;

    private static void SendNativeEnter(IntPtr window, bool keyUp, bool repeat)
    {
        var message = new MSG
        {
            hwnd = window,
            message = keyUp ? 0x0101 : 0x0100,
            wParam = 0x0D,
            lParam = (keyUp ? int.MinValue : 0) | (repeat ? 1 << 30 : 0) | (0x1C << 16) | 1,
            time = Environment.TickCount
        };
        if (!ComponentDispatcher.RaiseThreadMessage(ref message))
            SendMessage(message.hwnd, message.message, message.wParam, message.lParam);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(int extendedStyle, string className, string name, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetFocus();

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
