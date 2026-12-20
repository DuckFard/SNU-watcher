using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace SnuWatcher.Desktop.Runtime;

internal static partial class StudentUiValidation
{
    private sealed record JourneyMouseSample(string Step, bool PhysicalLeftDown, bool ThreadLeftDown, int SwapButton,
        bool IsForegroundWindow, bool? CursorOverWindow, string WpfLeftButton, WatchFocusElement? WpfDirectlyOver);

    private static class JourneyMouseState
    {
        private const int VkLeftButton = 1;
        private const int SmSwapButton = 23;

        internal static bool PhysicalLeftDown => IsDown(GetAsyncKeyState(VkLeftButton));

        internal static JourneyMouseSample Capture(Window window, string step)
        {
            window.Dispatcher.VerifyAccess();
            var physicalDown = PhysicalLeftDown;
            var threadDown = IsDown(GetKeyState(VkLeftButton));
            var handle = new WindowInteropHelper(window).Handle;
            var foreground = GetForegroundWindow();
            bool? cursorOver = null;
            if (GetCursorPos(out var point) && handle != 0)
            {
                var cursorWindow = WindowFromPoint(point);
                cursorOver = cursorWindow == handle || (cursorWindow != 0 && IsChild(handle, cursorWindow));
            }

            return new(step, physicalDown, threadDown, GetSystemMetrics(SmSwapButton),
                handle != 0 && handle == foreground, cursorOver,
                InputManager.Current.PrimaryMouseDevice.LeftButton.ToString(),
                DescribeInputElement(Mouse.DirectlyOver, null, null));
        }

        private static bool IsDown(short state) => (state & 0x8000) != 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct ScreenPoint
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int virtualKey);

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int virtualKey);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int index);

        [DllImport("user32.dll")]
        private static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out ScreenPoint point);

        [DllImport("user32.dll")]
        private static extern nint WindowFromPoint(ScreenPoint point);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsChild(nint parent, nint child);
    }
}
