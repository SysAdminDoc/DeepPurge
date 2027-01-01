using System.Runtime.InteropServices;

namespace DeepPurge.Core.App;

public enum TrayAction
{
    None,
    AddIconAgain,
    OpenMainWindow,
    ShowMenu,
}

/// <summary>
/// Decides what a window message means for the notification-area icon. It lives in Core so the
/// Explorer-restart handling can be tested without a WPF window.
/// </summary>
/// <remarks>
/// When Explorer starts again it broadcasts the registered <c>TaskbarCreated</c> message and every
/// app has to repeat <c>NIM_ADD</c>. DeepPurge runs elevated, and UIPI drops that broadcast from the
/// medium-integrity shell unless the window allows the message with <see cref="AllowFromShell"/>.
/// </remarks>
public sealed class TrayMessageRouter
{
    public const int CallbackMessage = 0x800 + 42;
    private const int WmLButtonDblClk = 0x0203;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;
    private const uint MsgfltAllow = 1;

    private readonly int _iconId;

    public TrayMessageRouter(int iconId, int taskbarCreatedMessage)
    {
        _iconId = iconId;
        TaskbarCreatedMessage = taskbarCreatedMessage;
    }

    /// <summary>The registered TaskbarCreated id, or 0 when registration failed.</summary>
    public int TaskbarCreatedMessage { get; }

    public static int RegisterTaskbarCreated() => unchecked((int)RegisterWindowMessage("TaskbarCreated"));

    /// <summary>Lets the TaskbarCreated broadcast through UIPI to an elevated window.</summary>
    public bool AllowFromShell(IntPtr hwnd)
        => TaskbarCreatedMessage != 0
           && ChangeWindowMessageFilterEx(hwnd, unchecked((uint)TaskbarCreatedMessage), MsgfltAllow, IntPtr.Zero);

    public TrayAction Route(int message, IntPtr wParam, IntPtr lParam)
    {
        if (TaskbarCreatedMessage != 0 && message == TaskbarCreatedMessage)
            return TrayAction.AddIconAgain;
        if (message != CallbackMessage || wParam.ToInt64() != _iconId)
            return TrayAction.None;

        // Without NOTIFYICON_VERSION_4 the low word of lParam carries the mouse message.
        return (lParam.ToInt64() & 0xFFFF) switch
        {
            WmLButtonDblClk => TrayAction.OpenMainWindow,
            WmRButtonUp or WmContextMenu => TrayAction.ShowMenu,
            _ => TrayAction.None,
        };
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint message, uint action, IntPtr changeFilterStruct);
}
