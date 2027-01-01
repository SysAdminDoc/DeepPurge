using System.Runtime.InteropServices;
using DeepPurge.Core.App;
using Xunit;

namespace DeepPurge.Tests;

public class TrayMessageRouterTests
{
    private const int IconId = 1;

    [Fact]
    public void TaskbarCreated_sent_to_a_hidden_window_adds_the_icon_again()
    {
        var taskbarCreated = TrayMessageRouter.RegisterTaskbarCreated();
        Assert.NotEqual(0, taskbarCreated);
        Assert.Equal(taskbarCreated, TrayMessageRouter.RegisterTaskbarCreated());

        var router = new TrayMessageRouter(IconId, taskbarCreated);
        var adds = 1; // the add the service makes at startup
        WndProc proc = (hwnd, msg, wParam, lParam) =>
        {
            if (router.Route((int)msg, wParam, lParam) == TrayAction.AddIconAgain) adds++;
            return DefWindowProc(hwnd, msg, wParam, lParam);
        };

        var className = "DeepPurgeTrayTest" + Guid.NewGuid().ToString("N");
        var wc = new WndClass { lpfnWndProc = Marshal.GetFunctionPointerForDelegate(proc), lpszClassName = className };
        Assert.NotEqual(0, RegisterClass(ref wc));
        var hwnd = CreateWindowEx(0, className, string.Empty, 0, 0, 0, 0, 0, new IntPtr(-3), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        try
        {
            Assert.NotEqual(IntPtr.Zero, hwnd);
            Assert.True(router.AllowFromShell(hwnd));

            SendMessage(hwnd, (uint)taskbarCreated, IntPtr.Zero, IntPtr.Zero);

            Assert.Equal(2, adds);
        }
        finally
        {
            if (hwnd != IntPtr.Zero) DestroyWindow(hwnd);
            UnregisterClass(className, IntPtr.Zero);
            GC.KeepAlive(proc);
        }
    }

    [Theory]
    [InlineData(0x0203, TrayAction.OpenMainWindow)]
    [InlineData(0x0205, TrayAction.ShowMenu)]
    [InlineData(0x007B, TrayAction.ShowMenu)]
    [InlineData(0x0200, TrayAction.None)]
    public void Tray_callbacks_map_mouse_messages(int mouseMessage, TrayAction expected)
    {
        var router = new TrayMessageRouter(IconId, taskbarCreatedMessage: 0);

        Assert.Equal(expected, router.Route(TrayMessageRouter.CallbackMessage, new IntPtr(IconId), new IntPtr(mouseMessage)));
        Assert.Equal(TrayAction.None, router.Route(TrayMessageRouter.CallbackMessage, new IntPtr(IconId + 1), new IntPtr(mouseMessage)));
        Assert.Equal(TrayAction.None, router.Route(0, IntPtr.Zero, IntPtr.Zero));
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClass
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClass(ref WndClass wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string className, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
