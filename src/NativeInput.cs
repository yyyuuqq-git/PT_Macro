using System.Runtime.InteropServices;

namespace PT_Macro;

public static class NativeInput
{
    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;
    private const uint MAPVK_VK_TO_VSC = 0x00;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int X, int Y);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT Point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);

    public const int WM_HOTKEY = 0x0312;
    public const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const uint GA_ROOT = 2;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    public static int InputStructSize => Marshal.SizeOf<INPUT>();

    /// <summary>
    /// Returns true ONLY if our own PT_Macro window is actually the top visible window at screenPt.
    /// Prevents excluding 90% of a 1024x768 screen when PT_Macro sits behind the game window!
    /// </summary>
    public static bool IsPointCoveredByOwnWindow(IntPtr ownHandle, Point screenPt)
    {
        if (ownHandle == IntPtr.Zero || !IsWindowVisible(ownHandle) || IsIconic(ownHandle))
            return false;

        IntPtr hit = WindowFromPoint(new POINT { X = screenPt.X, Y = screenPt.Y });
        if (hit == IntPtr.Zero)
            return false;

        if (hit == ownHandle)
            return true;

        IntPtr root = GetAncestor(hit, GA_ROOT);
        return root == ownHandle;
    }

    public static bool TryFindGameWindowBounds(IntPtr ownHandle, out Rectangle bounds, out string matchedTitle)
    {
        return TryFindGameWindow(ownHandle, out _, out bounds, out matchedTitle);
    }

    public static bool TryFindGameWindow(IntPtr ownHandle, out IntPtr gameHwnd, out Rectangle bounds, out string matchedTitle)
    {
        IntPtr foundHwnd = IntPtr.Zero;
        Rectangle foundBounds = Rectangle.Empty;
        string foundTitle = string.Empty;

        EnumWindows((hWnd, _) =>
        {
            if (hWnd == ownHandle || !IsWindowVisible(hWnd) || IsIconic(hWnd))
                return true;

            var sb = new System.Text.StringBuilder(256);
            int len = GetWindowText(hWnd, sb, sb.Capacity);
            if (len <= 0)
                return true;

            string title = sb.ToString();
            if (title.Contains("매크로", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("PT_Macro", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (title.Contains("프리스톤", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("Priston", StringComparison.OrdinalIgnoreCase))
            {
                // Prefer exact inner game client area (excludes Windows titlebar & shadow borders!)
                if (GetClientRect(hWnd, out RECT clientRect) &&
                    (clientRect.Right - clientRect.Left) >= 400 &&
                    (clientRect.Bottom - clientRect.Top) >= 300)
                {
                    POINT topLeft = new() { X = clientRect.Left, Y = clientRect.Top };
                    POINT botRight = new() { X = clientRect.Right, Y = clientRect.Bottom };
                    if (ClientToScreen(hWnd, ref topLeft) && ClientToScreen(hWnd, ref botRight))
                    {
                        int cw = botRight.X - topLeft.X;
                        int ch = botRight.Y - topLeft.Y;
                        if (cw >= 400 && ch >= 300)
                        {
                            foundHwnd = hWnd;
                            foundBounds = new Rectangle(topLeft.X, topLeft.Y, cw, ch);
                            foundTitle = title;
                            return false;
                        }
                    }
                }

                if (DwmGetWindowAttribute(hWnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT dwmRect, Marshal.SizeOf<RECT>()) != 0)
                {
                    GetWindowRect(hWnd, out dwmRect);
                }

                int w = dwmRect.Right - dwmRect.Left;
                int h = dwmRect.Bottom - dwmRect.Top;
                if (w >= 400 && h >= 300)
                {
                    foundHwnd = hWnd;
                    foundBounds = new Rectangle(dwmRect.Left, dwmRect.Top, w, h);
                    foundTitle = title;
                    return false;
                }
            }

            return true;
        }, IntPtr.Zero);

        gameHwnd = foundHwnd;
        bounds = foundBounds;
        matchedTitle = foundTitle;
        return foundBounds.Width > 0 && foundBounds.Height > 0;
    }

    public static bool IsKeyPhysicallyDown(Keys key)
    {
        if (key == Keys.None) return false;
        return (GetAsyncKeyState((int)key) & 0x8000) != 0;
    }

    public static Point GetCurrentCursorPosition()
    {
        if (GetCursorPos(out POINT pt))
            return new Point(pt.X, pt.Y);
        return Cursor.Position;
    }

    private static bool IsExtendedKey(Keys key)
    {
        return key is Keys.Up or Keys.Down or Keys.Left or Keys.Right
            or Keys.Home or Keys.End or Keys.PageUp or Keys.PageDown
            or Keys.Insert or Keys.Delete or Keys.RControlKey or Keys.RMenu
            or Keys.NumLock or Keys.Divide;
    }

    /// <summary>
    /// Sends hardware scan-code KEYEVENTF_SCANCODE (works with DirectInput, RawInput, AND Win32 WM_KEYDOWN,
    /// completely unaffected by Korean/English IME state on laptops and desktops).
    /// </summary>
    public static bool SendKeyDown(Keys key)
    {
        if (key == Keys.None) return false;
        ushort vk = (ushort)key;
        ushort scan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);
        uint ext = IsExtendedKey(key) ? KEYEVENTF_EXTENDEDKEY : 0;

        if (scan != 0)
        {
            var scInput = new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = 0,
                        wScan = scan,
                        dwFlags = KEYEVENTF_SCANCODE | ext,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
            return SendInput(1, new[] { scInput }, Marshal.SizeOf<INPUT>()) == 1;
        }

        var vkInput = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = 0,
                    dwFlags = ext,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
        return SendInput(1, new[] { vkInput }, Marshal.SizeOf<INPUT>()) == 1;
    }

    public static bool SendKeyUp(Keys key)
    {
        if (key == Keys.None) return false;
        ushort vk = (ushort)key;
        ushort scan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);
        uint ext = IsExtendedKey(key) ? KEYEVENTF_EXTENDEDKEY : 0;

        if (scan != 0)
        {
            var scInput = new INPUT
            {
                type = INPUT_KEYBOARD,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = 0,
                        wScan = scan,
                        dwFlags = KEYEVENTF_SCANCODE | KEYEVENTF_KEYUP | ext,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
            return SendInput(1, new[] { scInput }, Marshal.SizeOf<INPUT>()) == 1;
        }

        var vkInput = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = vk,
                    wScan = 0,
                    dwFlags = KEYEVENTF_KEYUP | ext,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
        SendInput(1, new[] { vkInput }, Marshal.SizeOf<INPUT>()) ;
        return true;
    }

    /// <summary>
    /// Taps a skill/buff hotkey cleanly via hardware scan code (DirectInput & IME safe), ensuring KeyUp always fires.
    /// </summary>
    public static async Task TapKeyAsync(Keys key, int holdMs, CancellationToken ct)
    {
        if (key == Keys.None) return;
        SendKeyDown(key);
        try
        {
            await Task.Delay(Math.Clamp(holdMs, 35, 250), ct);
        }
        finally
        {
            SendKeyUp(key);
        }
    }

    /// <summary>
    /// Moves cursor to a safe playfield point and right-clicks to cast the currently selected buff skill.
    /// </summary>
    public static async Task MoveAndRightClickAtAsync(
        int screenX,
        int screenY,
        int holdMs,
        CancellationToken ct)
    {
        MoveMouseTo(screenX - 2, screenY);
        await Task.Delay(15, ct);
        MoveMouseTo(screenX, screenY);
        await Task.Delay(45, ct);
        await RightClickAsync(holdMs, ct);
    }

    public static void MoveMouseTo(int screenX, int screenY)
    {
        SetCursorPos(screenX, screenY);

        int vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vWidth = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vHeight = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        int normX = (int)Math.Clamp(((screenX - vLeft) * 65535L) / Math.Max(1, vWidth - 1), 0, 65535);
        int normY = (int)Math.Clamp(((screenY - vTop) * 65535L) / Math.Max(1, vHeight - 1), 0, 65535);

        var moveInput = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion
            {
                mi = new MOUSEINPUT
                {
                    dx = normX,
                    dy = normY,
                    mouseData = 0,
                    dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };

        SendInput(1, new[] { moveInput }, Marshal.SizeOf<INPUT>());
    }

    public static async Task RightClickAsync(int holdMs, CancellationToken ct)
    {
        var down = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_RIGHTDOWN } }
        };
        var up = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_RIGHTUP } }
        };

        SendInput(1, new[] { down }, Marshal.SizeOf<INPUT>());
        try
        {
            await Task.Delay(Math.Clamp(holdMs, 25, 500), ct);
        }
        finally
        {
            SendInput(1, new[] { up }, Marshal.SizeOf<INPUT>());
        }
    }

    /// <summary>
    /// Step 1 of Two-Stage Verified Pickup: Moves cursor onto the item nameplate with a 2px micro-move
    /// + 80ms hover settle delay so Priston Tale highlights the hovered nameplate (RGB 107 -> 181) and brings it to front.
    /// </summary>
    public static async Task HoverMouseAtAsync(
        int screenX,
        int screenY,
        CancellationToken ct)
    {
        MoveMouseTo(screenX - 2, screenY);
        await Task.Delay(15, ct);
        MoveMouseTo(screenX, screenY);
        await Task.Delay(80, ct);
    }

    /// <summary>
    /// Step 2 of Two-Stage Verified Pickup: Presses LeftDown -> LeftUp at the already-hovered cursor position
    /// AFTER Stage 2 re-verification confirms the hovered item matches an enabled target.
    /// </summary>
    public static async Task LeftClickAtCurrentCursorAsync(
        int holdMs,
        bool returnCursor,
        Point previousCursorPos,
        CancellationToken ct)
    {
        var down = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTDOWN } }
        };
        var up = new INPUT
        {
            type = INPUT_MOUSE,
            U = new InputUnion { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTUP } }
        };

        SendInput(1, new[] { down }, Marshal.SizeOf<INPUT>());
        try
        {
            await Task.Delay(Math.Clamp(Math.Max(60, holdMs), 25, 500), ct);
        }
        finally
        {
            SendInput(1, new[] { up }, Marshal.SizeOf<INPUT>());
        }

        if (returnCursor && !ct.IsCancellationRequested)
        {
            await Task.Delay(20, ct);
            MoveMouseTo(previousCursorPos.X, previousCursorPos.Y);
        }
    }

    public static async Task MoveAndLeftClickAsync(
        int screenX,
        int screenY,
        int holdMs,
        bool returnCursor,
        CancellationToken ct)
    {
        Point prevPos = GetCurrentCursorPosition();
        await HoverMouseAtAsync(screenX, screenY, ct);
        await LeftClickAtCurrentCursorAsync(holdMs, returnCursor, prevPos, ct);
    }
}
