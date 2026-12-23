using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Input;
using RatEye;

namespace RatScanner;

internal static class UserActivityHelper
{
    [DllImport("user32.dll")]
    private static extern int GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(ref Win32Point pt);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string name);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    public static bool IsVKeyDown(int vKey)
    {
        // GetAsyncKeyState still reports the key as down while the low-level
        // hook dispatches its key-up event, which ActiveHotkey.IsPressed relies on.
        return (GetAsyncKeyState(vKey) & 0x8000) != 0;
    }

    public static bool IsKeyDown(Key key)
    {
        int vKey = KeyInterop.VirtualKeyFromKey(key);
        return IsVKeyDown(vKey);
    }

    public static bool IsMouseButtonDown(MouseButton mouseButton)
    {
        int vKey = MouseButtonToVKey(mouseButton);
        return IsVKeyDown(vKey);
    }

    public static Vector2 GetMousePosition()
    {
        Win32Point w32Mouse = new();
        GetCursorPos(ref w32Mouse);
        return new Vector2(w32Mouse.X, w32Mouse.Y);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorInfo(ref CursorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorInfo
    {
        public int Size;
        public int Flags;
        public nint Cursor;
        public Win32Point ScreenPosition;
    }

    private const int CursorShowing = 0x00000001;
    private const int CursorSuppressed = 0x00000002;

    /// <summary>
    /// Whether the system cursor is currently shown; null when Windows cannot say.
    /// Games hide it while the player is aiming (in raid) and show it in menus and
    /// the inventory.
    /// </summary>
    internal static bool? IsCursorShowing()
    {
        CursorInfo info = new() { Size = Marshal.SizeOf<CursorInfo>() };
        if (!GetCursorInfo(ref info))
            return null;
        // Suppressed means touch/pen input is driving the screen, not that the game
        // hid the cursor; report it as unknown so it never blocks a scan.
        if ((info.Flags & CursorSuppressed) != 0)
            return null;
        return (info.Flags & CursorShowing) != 0;
    }

    public static int MouseButtonToVKey(MouseButton mouseButton)
    {
        return mouseButton switch
        {
            MouseButton.Left => 0x01,
            MouseButton.Right => 0x02,
            MouseButton.Middle => 0x04,
            MouseButton.XButton1 => 0x05,
            MouseButton.XButton2 => 0x06,
            _ => throw new ArgumentOutOfRangeException(nameof(mouseButton), mouseButton, null),
        };
    }

    public static MouseButton VKeyToMouseButton(int vKey)
    {
        return vKey switch
        {
            0x01 => MouseButton.Left,
            0x02 => MouseButton.Right,
            0x04 => MouseButton.Middle,
            0x05 => MouseButton.XButton1,
            0x06 => MouseButton.XButton2,
            _ => throw new ArgumentOutOfRangeException(nameof(vKey), vKey, null),
        };
    }

    #region User activity hooks

    internal delegate void KeyUpEventHandler(object? sender, KeyUpEventArgs e);

    internal delegate void KeyDownEventHandler(object? sender, KeyDownEventArgs e);

    /// <summary>
    /// Occurs when the user releases any keyboard key
    /// </summary>
    internal static event KeyUpEventHandler? OnKeyboardKeyUp;

    /// <summary>
    /// Occurs when the user releases any keyboard key
    /// </summary>
    internal static event KeyDownEventHandler? OnKeyboardKeyDown;

    /// <summary>
    /// Occurs when the user releases any mouse button
    /// </summary>
    internal static event KeyUpEventHandler? OnMouseButtonUp;

    /// <summary>
    /// Occurs when the user releases any mouse button
    /// </summary>
    internal static event KeyDownEventHandler? OnMouseButtonDown;

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;

    /// <summary>
    /// Stores the handle to the mouse hook procedure.
    /// </summary>
    private static nint hMouseHook;

    /// <summary>
    /// Stores the handle to the keyboard hook procedure.
    /// </summary>
    private static nint hKeyboardHook;

    private static HookProc? MouseHookProcedure;
    private static HookProc? KeyboardHookProcedure;

    private delegate nint HookProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseLLHookStruct
    {
        internal Win32Point pt;
        internal uint mouseData;
        internal uint flags;
        internal uint time;
        internal nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public KBDLLHOOKSTRUCTFlags flags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [Flags]
    public enum KBDLLHOOKSTRUCTFlags : uint
    {
        LLKHF_EXTENDED = 0x01,
        LLKHF_INJECTED = 0x10,
        LLKHF_ALTDOWN = 0x20,
        LLKHF_UP = 0x80,
    }

    [DllImport(
        "user32.dll",
        CharSet = CharSet.Auto,
        CallingConvention = CallingConvention.StdCall,
        SetLastError = true
    )]
    private static extern nint SetWindowsHookEx(int idHook, HookProc lpfn, nint hMod, uint dwThreadId);

    [DllImport(
        "user32.dll",
        CharSet = CharSet.Auto,
        CallingConvention = CallingConvention.StdCall,
        SetLastError = true
    )]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint idHook);

    [DllImport("user32.dll", CharSet = CharSet.Auto, CallingConvention = CallingConvention.StdCall)]
    private static extern nint CallNextHookEx(nint idHook, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out NativeMessage message, nint window, uint filterMin, uint filterMax);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint threadId, uint message, nint wParam, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(
        out NativeMessage message,
        nint window,
        uint filterMin,
        uint filterMax,
        uint removeMessage
    );

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMessage
    {
        public nint Window;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public Win32Point Point;
        public uint Private;
    }

    private static readonly object HookThreadLock = new();
    private static Thread? _hookThread;
    private static uint _hookThreadId;

    /// <summary>
    /// Installs the low-level hooks on a dedicated thread with its own message loop.
    /// </summary>
    /// <remarks>
    /// Low-level hooks are called on the thread that installed them, and every mouse
    /// event on the whole system (including in-game movement) waits for that thread.
    /// Installing them on the WPF UI thread made input everywhere wait behind UI work
    /// such as WebView layout or a synchronous engine rebuild; Windows can also silently
    /// remove a hook that misses LowLevelHooksTimeout. Subscribers therefore run on the
    /// hook thread and must marshal UI work themselves.
    /// </remarks>
    internal static void Start(bool installMouseHook, bool installKeyboardHook)
    {
        lock (HookThreadLock)
        {
            if (_hookThread is not null)
                return;

            ExceptionDispatchInfo? startupFailure = null;
            using ManualResetEventSlim started = new();
            Thread thread = new(() =>
            {
                try
                {
                    StartOnCurrentThread(installMouseHook, installKeyboardHook);
                    // Create the message queue now so Stop can always post WM_QUIT.
                    _ = PeekMessage(out _, 0, (uint)WM.USER, (uint)WM.USER, 0);
                    _hookThreadId = GetCurrentThreadId();
                }
                catch (Exception exception)
                {
                    startupFailure = ExceptionDispatchInfo.Capture(exception);
                    return;
                }
                finally
                {
                    started.Set();
                }

                try
                {
                    // Pump until Stop posts WM_QUIT (0) or GetMessage fails (-1).
                    while (GetMessage(out _, 0, 0, 0) > 0) { }
                }
                finally
                {
                    StopOnCurrentThread(true, true, false);
                }
            })
            {
                IsBackground = true,
                Name = "RatScanner input hooks",
                // Every system-wide mouse event waits for this thread.
                Priority = ThreadPriority.AboveNormal,
            };
            thread.Start();
            started.Wait();
            startupFailure?.Throw();
            _hookThread = thread;
        }
    }

    private static void StartOnCurrentThread(bool installMouseHook, bool installKeyboardHook)
    {
        bool mouseHookInstalledHere = false;

        // Install Mouse hook only if it is not installed and must be installed
        if (hMouseHook == 0 && installMouseHook)
        {
            // Create an instance of HookProc
            MouseHookProcedure = MouseHookProc;
            // Install hook
            hMouseHook = SetWindowsHookEx(
                WH_MOUSE_LL,
                MouseHookProcedure,
                GetModuleHandle(Process.GetCurrentProcess().MainModule?.ModuleName ?? ""),
                0
            );
            // If SetWindowsHookEx fails
            if (hMouseHook == 0)
            {
                int errorCode = Marshal.GetLastWin32Error();
                // Do cleanup
                StopOnCurrentThread(true, false, false);
                ThrowLastWin32Error(errorCode);
            }

            mouseHookInstalledHere = true;
        }

        // Install Keyboard hook only if it is not installed and must be installed
        if (hKeyboardHook == 0 && installKeyboardHook)
        {
            // Create an instance of HookProc
            KeyboardHookProcedure = KeyboardHookProc;
            // Install hook
            hKeyboardHook = SetWindowsHookEx(
                WH_KEYBOARD_LL,
                KeyboardHookProcedure,
                GetModuleHandle(Process.GetCurrentProcess().MainModule?.ModuleName ?? ""),
                0
            );
            // If SetWindowsHookEx fails
            if (hKeyboardHook == 0)
            {
                int errorCode = Marshal.GetLastWin32Error();
                // Roll back the mouse hook if this call installed it, so a partial failure
                // leaves the hook state as it was before Start was called.
                StopOnCurrentThread(mouseHookInstalledHere, true, false);
                ThrowLastWin32Error(errorCode);
            }
        }
    }

    /// <summary>
    /// Stops the hook thread, which uninstalls both hooks before it exits.
    /// </summary>
    internal static void Stop()
    {
        Thread? thread;
        lock (HookThreadLock)
        {
            thread = _hookThread;
            if (thread is null)
                return;
            _hookThread = null;
            if (!PostThreadMessage(_hookThreadId, (uint)WM.QUIT, 0, 0))
                Logger.LogWarning($"Unable to stop the input hook thread (error {Marshal.GetLastWin32Error()}).");
        }

        if (thread != Thread.CurrentThread && !thread.Join(TimeSpan.FromSeconds(2)))
            Logger.LogWarning("The input hook thread did not exit within 2 s.");
    }

    /// <summary>
    /// Stops monitoring both or one of mouse and/or keyboard events and raising events.
    /// </summary>
    /// <param name="uninstallMouseHook"><b>true</b> if mouse hook must be uninstalled</param>
    /// <param name="uninstallKeyboardHook"><b>true</b> if keyboard hook must be uninstalled</param>
    /// <param name="throwExceptions"><b>true</b> if exceptions which occurred during uninstalling must be thrown</param>
    /// <exception cref="Win32Exception">Any windows problem.</exception>
    private static void StopOnCurrentThread(bool uninstallMouseHook, bool uninstallKeyboardHook, bool throwExceptions)
    {
        // If mouse hook set and must be uninstalled
        if (hMouseHook != 0 && uninstallMouseHook)
        {
            // Uninstall hook
            bool retMouse = UnhookWindowsHookEx(hMouseHook);
            // Only clear the handle once the OS confirmed removal, so a failed uninstall
            // can be retried on a later Stop call instead of leaking the hook.
            if (retMouse)
                hMouseHook = 0;
            // If failed and exception must be thrown
            if (!retMouse && throwExceptions)
            {
                ThrowLastWin32Error();
            }
        }

        // If keyboard hook set and must be uninstalled
        if (hKeyboardHook != 0 && uninstallKeyboardHook)
        {
            // Uninstall hook
            bool retKeyboard = UnhookWindowsHookEx(hKeyboardHook);
            // Only clear the handle once the OS confirmed removal, so a failed uninstall
            // can be retried on a later Stop call instead of leaking the hook.
            if (retKeyboard)
                hKeyboardHook = 0;
            // If failed and exception must be thrown
            if (!retKeyboard && throwExceptions)
            {
                ThrowLastWin32Error();
            }
        }
    }

    private static void ThrowLastWin32Error(int? errorCode = null) =>
        throw new Win32Exception(errorCode ?? Marshal.GetLastWin32Error());

    private static nint KeyboardHookProc(int nCode, nint wParam, nint lParam)
    {
        if (nCode < 0 || (OnKeyboardKeyUp == null && OnKeyboardKeyDown == null))
        {
            return CallNextHookEx(hKeyboardHook, nCode, wParam, lParam);
        }

        // Indicates if any of underlying events set the Handled flag
        bool handled = false;

        // Read structure KeyboardHookStruct at lParam
        KBDLLHOOKSTRUCT keyboardHookStruct = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam)!;

        // Debug: log Shift/Ctrl/Alt key events (VK_SHIFT=0x10, VK_LSHIFT=0xA0, VK_RSHIFT=0xA1,
        // VK_CONTROL=0x11, VK_LCONTROL=0xA2, VK_RCONTROL=0xA3, VK_MENU=0x12, VK_LMENU=0xA4, VK_RMENU=0xA5)
        // These are the modifier keys used by scan hotkeys; tracking their up/down state is
        // critical for understanding why IsPressed returns false during mouse button-up events.
        // Gate the interpolation: this runs inside the low-level hook callback for every
        // keypress, where Release builds must not pay for debug strings they never write.
        if (RatConfig.LogDebug)
        {
            uint vk = keyboardHookStruct.vkCode;
            if (vk is 0x10 or 0xA0 or 0xA1 or 0x11 or 0xA2 or 0xA3 or 0x12 or 0xA4 or 0xA5)
            {
                Logger.LogDebug($"KeyboardHook: WM={((WM)wParam)} VK=0x{vk:X2} flags={keyboardHookStruct.flags}");
            }
        }

        // Raise OnKeyboardKeyUp or OnKeyboardKeyDown event
        if (OnKeyboardKeyUp != null && ((WM)wParam == WM.KEYUP || (WM)wParam == WM.SYSKEYUP))
        {
            KeyUpEventArgs eventArgs = new((int)keyboardHookStruct.vkCode, Device.Keyboard, GetMousePosition());
            try
            {
                OnKeyboardKeyUp(null, eventArgs);
            }
            catch (Exception ex)
            {
                Logger.LogWarning("A keyboard hook subscriber threw during key-up dispatch.", ex);
            }
            handled |= eventArgs.Handled;
        }
        else if (OnKeyboardKeyDown != null && ((WM)wParam == WM.KEYDOWN || (WM)wParam == WM.SYSKEYDOWN))
        {
            KeyDownEventArgs eventArgs = new((int)keyboardHookStruct.vkCode, Device.Keyboard, GetMousePosition());
            try
            {
                OnKeyboardKeyDown(null, eventArgs);
            }
            catch (Exception ex)
            {
                Logger.LogWarning("A keyboard hook subscriber threw during key-down dispatch.", ex);
            }
            handled |= eventArgs.Handled;
        }

        // If event is marked as handled, do not forward to other listeners
        return handled ? 1 : CallNextHookEx(hKeyboardHook, nCode, wParam, lParam);
    }

    private static nint MouseHookProc(int nCode, nint wParam, nint lParam)
    {
        if (nCode < 0 || (OnMouseButtonUp == null && OnMouseButtonDown == null))
        {
            return CallNextHookEx(hMouseHook, nCode, wParam, lParam);
        }

        // Movement and wheel events do not need a payload read on this hot path.
        if (
            (WM)wParam
            is not (
                WM.LBUTTONUP
                or WM.LBUTTONDOWN
                or WM.RBUTTONUP
                or WM.RBUTTONDOWN
                or WM.MBUTTONUP
                or WM.MBUTTONDOWN
                or WM.XBUTTONUP
                or WM.XBUTTONDOWN
            )
        )
            return CallNextHookEx(hMouseHook, nCode, wParam, lParam);

        // Indicates if any of underlying events set the Handled flag
        bool handled = false;

        // Read structure MouseLLHookStruct at lParam
        int virtualKeycode = 0;
        MouseLLHookStruct mouseHookStruct = Marshal.PtrToStructure<MouseLLHookStruct>(lParam)!;
        // Physical screen position of this click, captured now: handlers run later on
        // the thread pool, by which time the cursor may have moved.
        Vector2 cursorPosition = new(mouseHookStruct.pt.X, mouseHookStruct.pt.Y);

        bool up = (WM)wParam switch
        {
            WM.LBUTTONUP => true,
            WM.RBUTTONUP => true,
            WM.MBUTTONUP => true,
            WM.XBUTTONUP => true,
            _ => false,
        };

        switch ((WM)wParam)
        {
            case WM.LBUTTONUP:
            case WM.LBUTTONDOWN:
                virtualKeycode = 0x01;
                break;
            case WM.RBUTTONUP:
            case WM.RBUTTONDOWN:
                virtualKeycode = 0x02;
                break;
            case WM.MBUTTONUP:
            case WM.MBUTTONDOWN:
                virtualKeycode = 0x04;
                break;
            case WM.XBUTTONUP:
            case WM.XBUTTONDOWN:
                if (mouseHookStruct.mouseData == 0x10000)
                    virtualKeycode = 0x05;
                else if (mouseHookStruct.mouseData == 0x20000)
                    virtualKeycode = 0x06;
                break;
            default:
                return CallNextHookEx(hMouseHook, nCode, wParam, lParam);
        }

        // Debug: log every button up/down event with its WM code and keycode so
        // we can trace whether LBUTTONUP is reaching the hook and whether it is
        // being swallowed (handled=true → return 1) or passed through.
        // Gate the interpolation: this runs inside the low-level hook callback for
        // every click, where Release builds must not pay for debug strings they never write.
        if (RatConfig.LogDebug)
        {
            Logger.LogDebug(
                $"MouseHook: WM={((WM)wParam)} VK=0x{virtualKeycode:X2} up={up} upSubs={(OnMouseButtonUp?.GetInvocationList().Length ?? 0)} downSubs={(OnMouseButtonDown?.GetInvocationList().Length ?? 0)}"
            );
        }

        if (up && OnMouseButtonUp != null)
        {
            KeyUpEventArgs eventArgs = new(virtualKeycode, Device.Mouse, cursorPosition);
            try
            {
                OnMouseButtonUp(null, eventArgs);
            }
            catch (Exception ex)
            {
                Logger.LogWarning("A mouse hook subscriber threw during button-up dispatch.", ex);
            }
            handled |= eventArgs.Handled;

            if (eventArgs.Handled && RatConfig.LogDebug)
                Logger.LogDebug($"MouseHook: LBUTTON UP was SWALLOWED (Handled=true) for VK=0x{virtualKeycode:X2}");
        }
        else if (!up && OnMouseButtonDown != null)
        {
            KeyDownEventArgs eventArgs = new(virtualKeycode, Device.Mouse, cursorPosition);
            try
            {
                OnMouseButtonDown(null, eventArgs);
            }
            catch (Exception ex)
            {
                Logger.LogWarning("A mouse hook subscriber threw during button-down dispatch.", ex);
            }
            handled |= eventArgs.Handled;

            if (eventArgs.Handled && RatConfig.LogDebug)
                Logger.LogDebug($"MouseHook: LBUTTON DOWN was SWALLOWED (Handled=true) for VK=0x{virtualKeycode:X2}");
        }

        // If event is marked as handled, do not forward to other listeners
        nint result = handled ? 1 : CallNextHookEx(hMouseHook, nCode, wParam, lParam);
        if (up && RatConfig.LogDebug)
            Logger.LogDebug($"MouseHook: {((WM)wParam)} → {(handled ? "SWALLOWED(1)" : "PASSTHROUGH")}");
        return result;
    }

    #endregion
}

#region WM
public enum WM : uint
{
    NULL = 0x0000,
    CREATE = 0x0001,
    DESTROY = 0x0002,
    MOVE = 0x0003,
    SIZE = 0x0005,
    ACTIVATE = 0x0006,
    SETFOCUS = 0x0007,
    KILLFOCUS = 0x0008,
    ENABLE = 0x000A,
    SETREDRAW = 0x000B,
    SETTEXT = 0x000C,
    GETTEXT = 0x000D,
    GETTEXTLENGTH = 0x000E,
    PAINT = 0x000F,
    CLOSE = 0x0010,
    QUERYENDSESSION = 0x0011,
    QUERYOPEN = 0x0013,
    ENDSESSION = 0x0016,
    QUIT = 0x0012,
    ERASEBKGND = 0x0014,
    SYSCOLORCHANGE = 0x0015,
    SHOWWINDOW = 0x0018,
    WININICHANGE = 0x001A,
    SETTINGCHANGE = WININICHANGE,
    DEVMODECHANGE = 0x001B,
    ACTIVATEAPP = 0x001C,
    FONTCHANGE = 0x001D,
    TIMECHANGE = 0x001E,
    CANCELMODE = 0x001F,
    SETCURSOR = 0x0020,
    MOUSEACTIVATE = 0x0021,
    CHILDACTIVATE = 0x0022,
    QUEUESYNC = 0x0023,
    GETMINMAXINFO = 0x0024,
    PAINTICON = 0x0026,
    ICONERASEBKGND = 0x0027,
    NEXTDLGCTL = 0x0028,
    SPOOLERSTATUS = 0x002A,
    DRAWITEM = 0x002B,
    MEASUREITEM = 0x002C,
    DELETEITEM = 0x002D,
    VKEYTOITEM = 0x002E,
    CHARTOITEM = 0x002F,
    SETFONT = 0x0030,
    GETFONT = 0x0031,
    SETHOTKEY = 0x0032,
    GETHOTKEY = 0x0033,
    QUERYDRAGICON = 0x0037,
    COMPAREITEM = 0x0039,
    GETOBJECT = 0x003D,
    COMPACTING = 0x0041,
    COMMNOTIFY = 0x0044,
    WINDOWPOSCHANGING = 0x0046,
    WINDOWPOSCHANGED = 0x0047,
    POWER = 0x0048,
    COPYDATA = 0x004A,
    CANCELJOURNAL = 0x004B,
    NOTIFY = 0x004E,
    INPUTLANGCHANGEREQUEST = 0x0050,
    INPUTLANGCHANGE = 0x0051,
    TCARD = 0x0052,
    HELP = 0x0053,
    USERCHANGED = 0x0054,
    NOTIFYFORMAT = 0x0055,
    CONTEXTMENU = 0x007B,
    STYLECHANGING = 0x007C,
    STYLECHANGED = 0x007D,
    DISPLAYCHANGE = 0x007E,
    GETICON = 0x007F,
    SETICON = 0x0080,
    NCCREATE = 0x0081,
    NCDESTROY = 0x0082,
    NCCALCSIZE = 0x0083,
    NCHITTEST = 0x0084,
    NCPAINT = 0x0085,
    NCACTIVATE = 0x0086,
    GETDLGCODE = 0x0087,
    SYNCPAINT = 0x0088,
    NCMOUSEMOVE = 0x00A0,
    NCLBUTTONDOWN = 0x00A1,
    NCLBUTTONUP = 0x00A2,
    NCLBUTTONDBLCLK = 0x00A3,
    NCRBUTTONDOWN = 0x00A4,
    NCRBUTTONUP = 0x00A5,
    NCRBUTTONDBLCLK = 0x00A6,
    NCMBUTTONDOWN = 0x00A7,
    NCMBUTTONUP = 0x00A8,
    NCMBUTTONDBLCLK = 0x00A9,
    NCXBUTTONDOWN = 0x00AB,
    NCXBUTTONUP = 0x00AC,
    NCXBUTTONDBLCLK = 0x00AD,
    INPUT_DEVICE_CHANGE = 0x00FE,
    INPUT = 0x00FF,
    KEYFIRST = 0x0100,
    KEYDOWN = 0x0100,
    KEYUP = 0x0101,
#pragma warning disable CA1720 // Mirrors the Win32 WM_CHAR message name.
    CHAR = 0x0102,
#pragma warning restore CA1720
    DEADCHAR = 0x0103,
    SYSKEYDOWN = 0x0104,
    SYSKEYUP = 0x0105,
    SYSCHAR = 0x0106,
    SYSDEADCHAR = 0x0107,
    UNICHAR = 0x0109,
    KEYLAST = 0x0108,
    IME_STARTCOMPOSITION = 0x010D,
    IME_ENDCOMPOSITION = 0x010E,
    IME_COMPOSITION = 0x010F,
    IME_KEYLAST = 0x010F,
    INITDIALOG = 0x0110,
    COMMAND = 0x0111,
    SYSCOMMAND = 0x0112,
    TIMER = 0x0113,
    HSCROLL = 0x0114,
    VSCROLL = 0x0115,
    INITMENU = 0x0116,
    INITMENUPOPUP = 0x0117,
    MENUSELECT = 0x011F,
    MENUCHAR = 0x0120,
    ENTERIDLE = 0x0121,
    MENURBUTTONUP = 0x0122,
    MENUDRAG = 0x0123,
    MENUGETOBJECT = 0x0124,
    UNINITMENUPOPUP = 0x0125,
    MENUCOMMAND = 0x0126,
    CHANGEUISTATE = 0x0127,
    UPDATEUISTATE = 0x0128,
    QUERYUISTATE = 0x0129,
    CTLCOLORMSGBOX = 0x0132,
    CTLCOLOREDIT = 0x0133,
    CTLCOLORLISTBOX = 0x0134,
    CTLCOLORBTN = 0x0135,
    CTLCOLORDLG = 0x0136,
    CTLCOLORSCROLLBAR = 0x0137,
    CTLCOLORSTATIC = 0x0138,
    MOUSEFIRST = 0x0200,
    MOUSEMOVE = 0x0200,
    LBUTTONDOWN = 0x0201,
    LBUTTONUP = 0x0202,
    LBUTTONDBLCLK = 0x0203,
    RBUTTONDOWN = 0x0204,
    RBUTTONUP = 0x0205,
    RBUTTONDBLCLK = 0x0206,
    MBUTTONDOWN = 0x0207,
    MBUTTONUP = 0x0208,
    MBUTTONDBLCLK = 0x0209,
    MOUSEWHEEL = 0x020A,
    XBUTTONDOWN = 0x020B,
    XBUTTONUP = 0x020C,
    XBUTTONDBLCLK = 0x020D,
    MOUSEHWHEEL = 0x020E,
    MOUSELAST = 0x020E,
    PARENTNOTIFY = 0x0210,
    ENTERMENULOOP = 0x0211,
    EXITMENULOOP = 0x0212,
    NEXTMENU = 0x0213,
    SIZING = 0x0214,
    CAPTURECHANGED = 0x0215,
    MOVING = 0x0216,
    POWERBROADCAST = 0x0218,
    DEVICECHANGE = 0x0219,
    MDICREATE = 0x0220,
    MDIDESTROY = 0x0221,
    MDIACTIVATE = 0x0222,
    MDIRESTORE = 0x0223,
    MDINEXT = 0x0224,
    MDIMAXIMIZE = 0x0225,
    MDITILE = 0x0226,
    MDICASCADE = 0x0227,
    MDIICONARRANGE = 0x0228,
    MDIGETACTIVE = 0x0229,
    MDISETMENU = 0x0230,
    ENTERSIZEMOVE = 0x0231,
    EXITSIZEMOVE = 0x0232,
    DROPFILES = 0x0233,
    MDIREFRESHMENU = 0x0234,
    IME_SETCONTEXT = 0x0281,
    IME_NOTIFY = 0x0282,
    IME_CONTROL = 0x0283,
    IME_COMPOSITIONFULL = 0x0284,
    IME_SELECT = 0x0285,
    IME_CHAR = 0x0286,
    IME_REQUEST = 0x0288,
    IME_KEYDOWN = 0x0290,
    IME_KEYUP = 0x0291,
    MOUSEHOVER = 0x02A1,
    MOUSELEAVE = 0x02A3,
    NCMOUSEHOVER = 0x02A0,
    NCMOUSELEAVE = 0x02A2,
    WTSSESSION_CHANGE = 0x02B1,
    TABLET_FIRST = 0x02c0,
    TABLET_LAST = 0x02df,
    CUT = 0x0300,
    COPY = 0x0301,
    PASTE = 0x0302,
    CLEAR = 0x0303,
    UNDO = 0x0304,
    RENDERFORMAT = 0x0305,
    RENDERALLFORMATS = 0x0306,
    DESTROYCLIPBOARD = 0x0307,
    DRAWCLIPBOARD = 0x0308,
    PAINTCLIPBOARD = 0x0309,
    VSCROLLCLIPBOARD = 0x030A,
    SIZECLIPBOARD = 0x030B,
    ASKCBFORMATNAME = 0x030C,
    CHANGECBCHAIN = 0x030D,
    HSCROLLCLIPBOARD = 0x030E,
    QUERYNEWPALETTE = 0x030F,
    PALETTEISCHANGING = 0x0310,
    PALETTECHANGED = 0x0311,
    HOTKEY = 0x0312,
    PRINT = 0x0317,
    PRINTCLIENT = 0x0318,
    APPCOMMAND = 0x0319,
    THEMECHANGED = 0x031A,
    CLIPBOARDUPDATE = 0x031D,
    DWMCOMPOSITIONCHANGED = 0x031E,
    DWMNCRENDERINGCHANGED = 0x031F,
    DWMCOLORIZATIONCOLORCHANGED = 0x0320,
    DWMWINDOWMAXIMIZEDCHANGE = 0x0321,
    GETTITLEBARINFOEX = 0x033F,
    HANDHELDFIRST = 0x0358,
    HANDHELDLAST = 0x035F,
    AFXFIRST = 0x0360,
    AFXLAST = 0x037F,
    PENWINFIRST = 0x0380,
    PENWINLAST = 0x038F,
    APP = 0x8000,
    USER = 0x0400,

    CPL_LAUNCH = USER + 0x1000,
    CPL_LAUNCHED = USER + 0x1001,
    SYSTIMER = 0x118,

    HSHELL_ACCESSIBILITYSTATE = 11,
    HSHELL_ACTIVATESHELLWINDOW = 3,
    HSHELL_APPCOMMAND = 12,
    HSHELL_GETMINRECT = 5,
    HSHELL_LANGUAGE = 8,
    HSHELL_REDRAW = 6,
    HSHELL_TASKMAN = 7,
    HSHELL_WINDOWCREATED = 1,
    HSHELL_WINDOWDESTROYED = 2,
    HSHELL_WINDOWACTIVATED = 4,
    HSHELL_WINDOWREPLACED = 13,
}
#endregion

internal class KeyUpEventArgs : EventArgs
{
    private static long _nextInputOrder;

    // Captured before dispatch, so ThreadPool scheduling cannot reorder scan inputs.
    internal readonly long InputOrder = Interlocked.Increment(ref _nextInputOrder);

    internal bool Handled;

    internal int VKCode;

    internal Key Key
    {
        get
        {
            string message = "Trying to access Key of non keyboard event. Check device property first.";
            if (Device != Device.Keyboard)
                throw new InvalidOperationException(message);
            return KeyInterop.KeyFromVirtualKey(VKCode);
        }
    }

    internal MouseButton MouseButton
    {
        get
        {
            string message = "Trying to access MouseButton of non mouse event. Check device property first.";
            if (Device != Device.Mouse)
                throw new InvalidOperationException(message);
            return UserActivityHelper.VKeyToMouseButton(VKCode);
        }
    }

    internal readonly Device Device;

    /// <summary>
    /// Monotonic timestamp taken inside the low-level input hook. Handlers run on
    /// the thread pool, so this is the only way to measure how long a click waited
    /// before scan work actually started.
    /// </summary>
    internal readonly double HookObservedAtMs = Diagnostics.PerfTrace.MonotonicMs();

    /// <summary>
    /// Physical cursor position when the hook observed the event. Scans must use this
    /// rather than reading the cursor when the handler finally runs.
    /// </summary>
    internal readonly Vector2 CursorPosition;

    internal KeyUpEventArgs(int vkCode, Device device, Vector2 cursorPosition)
    {
        VKCode = vkCode;
        Device = device;
        CursorPosition = cursorPosition;
    }
}

internal class KeyDownEventArgs : EventArgs
{
    internal bool Handled;

    internal int VKCode;

    internal Key Key => KeyInterop.KeyFromVirtualKey(VKCode);

    internal MouseButton MouseButton => UserActivityHelper.VKeyToMouseButton(VKCode);

    internal Device Device;

    internal readonly Vector2 CursorPosition;

    internal KeyDownEventArgs(int vkCode, Device device, Vector2 cursorPosition)
    {
        VKCode = vkCode;
        Device = device;
        CursorPosition = cursorPosition;
    }
}

internal enum Device
{
    Keyboard,
    Mouse,
}
