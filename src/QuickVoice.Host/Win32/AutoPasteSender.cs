using System.Runtime.InteropServices;
using System.Text;

namespace QuickVoice.Host.Win32;

/// <summary>
/// クリップボードコピー後に、記録済みの元フォアグラウンドウィンドウへ Ctrl+V を安全に送信する。
/// 貼り付け先が存在しない・非表示・切替不可・送信失敗などの場合は false を返し、
/// エラー扱いにせず「コピーのみ」で正常終了させる。
/// </summary>
public static class AutoPasteSender
{
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_V = 0x56;
    private const int VK_SHIFT = 0x10;
    private const int VK_MENU = 0x12; // Alt
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;

    private static readonly HashSet<string> NonPasteableShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "Progman",
        "WorkerW"
    };

    public static int InputStructSize => Marshal.SizeOf<INPUT>();

    public static bool IsValidPasteTarget(IntPtr targetHwnd, IntPtr selfHwnd)
    {
        if (targetHwnd == IntPtr.Zero || targetHwnd == selfHwnd)
            return false;

        if (!IsWindow(targetHwnd) || !IsWindowVisible(targetHwnd))
            return false;

        string cls = GetWindowClassName(targetHwnd);
        if (NonPasteableShellClasses.Contains(cls))
            return false;

        return true;
    }

    public static async Task<bool> TryPasteToWindowAsync(IntPtr targetHwnd, IntPtr selfHwnd)
    {
        try
        {
            if (!IsValidPasteTarget(targetHwnd, selfHwnd))
                return false;

            // クリップボード反映とホットキー解放待ち
            await WaitForModifierReleaseAsync(maxWaitMs: 250).ConfigureAwait(false);
            await Task.Delay(35).ConfigureAwait(false);

            IntPtr currentFg = NativeMethods.GetForegroundWindow();
            if (currentFg != targetHwnd)
            {
                if (!SetForegroundWindow(targetHwnd))
                    return false;

                await Task.Delay(35).ConfigureAwait(false);
                if (NativeMethods.GetForegroundWindow() != targetHwnd)
                    return false;
            }

            return SendCtrlV();
        }
        catch
        {
            // 失敗時はエラー扱いにせずコピーのみで終了
            return false;
        }
    }

    public static bool SendCtrlV()
    {
        var inputs = new INPUT[4];
        inputs[0] = MakeKeyInput(VK_CONTROL, keyUp: false);
        inputs[1] = MakeKeyInput(VK_V, keyUp: false);
        inputs[2] = MakeKeyInput(VK_V, keyUp: true);
        inputs[3] = MakeKeyInput(VK_CONTROL, keyUp: true);

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        return sent == inputs.Length;
    }

    private static INPUT MakeKeyInput(ushort vk, bool keyUp) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = 0,
                dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                time = 0,
                dwExtraInfo = IntPtr.Zero
            }
        }
    };

    private static async Task WaitForModifierReleaseAsync(int maxWaitMs)
    {
        int waited = 0;
        while (waited < maxWaitMs)
        {
            bool altDown = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
            bool shiftDown = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
            bool winDown = ((GetAsyncKeyState(VK_LWIN) | GetAsyncKeyState(VK_RWIN)) & 0x8000) != 0;
            if (!altDown && !shiftDown && !winDown)
                return;

            await Task.Delay(15).ConfigureAwait(false);
            waited += 15;
        }
    }

    private static string GetWindowClassName(IntPtr hWnd)
    {
        var sb = new StringBuilder(256);
        int len = GetClassName(hWnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : string.Empty;
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }
}
