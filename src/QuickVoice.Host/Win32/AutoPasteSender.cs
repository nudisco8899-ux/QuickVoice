using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace QuickVoice.Host.Win32;

public enum PasteFailureReason
{
    None,
    Cancelled,
    InvalidTarget,
    ForegroundFailed,
    ClipboardChanged,
    SendInputFailed
}

public readonly record struct PasteResult(bool Pasted, PasteFailureReason Reason, string? DisplayReason)
{
    public static PasteResult Ok() => new(true, PasteFailureReason.None, null);
    public static PasteResult Fail(PasteFailureReason reason) => new(false, reason, FormatReason(reason));

    public static string? FormatReason(PasteFailureReason reason) => reason switch
    {
        PasteFailureReason.InvalidTarget => "貼り付け先を確認できませんでした",
        PasteFailureReason.ForegroundFailed => "前面化できませんでした",
        PasteFailureReason.ClipboardChanged => "クリップボードが変わりました",
        PasteFailureReason.SendInputFailed => "貼り付け送信に失敗しました",
        _ => null
    };
}

/// <summary>
/// クリップボードコピー後に、記録済みの元フォアグラウンドウィンドウへ Ctrl+V を安全に送信する。
/// - オーバーレイが完全に非表示になるまで待機する。
/// - 対象ウィンドウを SetForegroundWindow（必要時は AttachThreadInput を併用）で前面化し、
///   GetForegroundWindow が対象と一致するまで最大 300ms 待機する（Windows 11 ストア版メモ帳対応）。
/// - 貼り付け先が存在しない・非表示・前面化失敗・クリップボード変更・送信失敗時は理由付きで false を返し、
///   エラー扱いにせず「コピーのみ」で正常終了させる。
/// </summary>
public static class AutoPasteSender
{
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MAPVK_VK_TO_VSC = 0;
    private const uint GA_ROOT = 2;
    private const uint PM_NOREMOVE = 0x0000;
    private const int SW_RESTORE = 9;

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

    public static async Task<PasteResult> TryPasteToWindowAsync(
        IntPtr targetHwnd,
        IntPtr selfHwnd,
        uint? expectedClipboardSequence = null,
        string? expectedClipboardText = null,
        int maxForegroundWaitMs = 300,
        bool waitUntilSelfHidden = false,
        CancellationToken ct = default)
    {
        try
        {
            if (ct.IsCancellationRequested)
                return PasteResult.Fail(PasteFailureReason.Cancelled);

            if (!IsValidPasteTarget(targetHwnd, selfHwnd))
                return PasteResult.Fail(PasteFailureReason.InvalidTarget);

            if (!IsClipboardStillExpected(expectedClipboardSequence, expectedClipboardText))
                return PasteResult.Fail(PasteFailureReason.ClipboardChanged);

            // 1. 明示要求時のみオーバーレイ非表示完了まで待機（WS_EX_NOACTIVATE オーバーレイは確定表示中もフォーカスを奪わない）
            if (waitUntilSelfHidden)
                await WaitUntilWindowHiddenAsync(selfHwnd, maxWaitMs: 600, ct).ConfigureAwait(false);

            // 2. ホットキーの修飾キー（Alt/Shift/Win）が離されるのを待機
            await WaitForModifierReleaseAsync(maxWaitMs: 250, ct).ConfigureAwait(false);

            // 3. 対象ウィンドウを確実に前面化（必要に応じて AttachThreadInput を併用）し、最大 300ms 一致待ち
            bool focused = await EnsureForegroundAsync(targetHwnd, maxForegroundWaitMs, ct).ConfigureAwait(false);
            if (!focused)
            {
                return !IsValidPasteTarget(targetHwnd, selfHwnd)
                    ? PasteResult.Fail(PasteFailureReason.InvalidTarget)
                    : PasteResult.Fail(PasteFailureReason.ForegroundFailed);
            }

            // WinUI 3（Windows 11 ストア版メモ帳）のフォーカス・クリップボード受領安定化待ち
            await Task.Delay(35, ct).ConfigureAwait(false);

            PasteFailureReason CheckPreconditions()
            {
                if (ct.IsCancellationRequested) return PasteFailureReason.Cancelled;
                if (!IsValidPasteTarget(targetHwnd, selfHwnd)) return PasteFailureReason.InvalidTarget;
                if (!IsClipboardStillExpected(expectedClipboardSequence, expectedClipboardText))
                    return PasteFailureReason.ClipboardChanged;
                IntPtr targetRoot = GetRootOrSelf(targetHwnd);
                if (!IsTargetForeground(targetHwnd, targetRoot)) return PasteFailureReason.ForegroundFailed;
                return PasteFailureReason.None;
            }

            PasteFailureReason preCheck = CheckPreconditions();
            if (preCheck == PasteFailureReason.ForegroundFailed)
            {
                // 前面不一致のみもう一度 EnsureForegroundAsync を試してから最終判定する
                bool refocused = await EnsureForegroundAsync(targetHwnd, maxWaitMs: 300, ct).ConfigureAwait(false);
                if (!refocused)
                {
                    return !IsValidPasteTarget(targetHwnd, selfHwnd)
                        ? PasteResult.Fail(PasteFailureReason.InvalidTarget)
                        : PasteResult.Fail(PasteFailureReason.ForegroundFailed);
                }

                preCheck = CheckPreconditions();
            }

            if (preCheck != PasteFailureReason.None)
                return PasteResult.Fail(preCheck);

            PasteFailureReason inFlightFailure = PasteFailureReason.None;
            bool PreSendCheck()
            {
                inFlightFailure = CheckPreconditions();
                return inFlightFailure == PasteFailureReason.None;
            }

            // 4. スキャンコード付きで Ctrl+V を段階送信（Ctrl 押下後の再確認で落ちても finally で Ctrl を必ず解放）
            bool sent = await SendCtrlVReliableAsync(PreSendCheck, ct).ConfigureAwait(false);
            if (sent)
                return PasteResult.Ok();

            return inFlightFailure != PasteFailureReason.None
                ? PasteResult.Fail(inFlightFailure)
                : PasteResult.Fail(PasteFailureReason.SendInputFailed);
        }
        catch (OperationCanceledException)
        {
            return PasteResult.Fail(PasteFailureReason.Cancelled);
        }
        catch
        {
            // 失敗時はエラー扱いにせずコピーのみで終了
            return PasteResult.Fail(PasteFailureReason.SendInputFailed);
        }
    }

    private static bool IsClipboardStillExpected(uint? expectedSeq, string? expectedText)
    {
        if (!expectedSeq.HasValue && expectedText == null)
            return true;

        if (expectedSeq.HasValue && NativeMethods.GetClipboardSequenceNumber() == expectedSeq.Value)
            return true;

        // シーケンス番号が他要因で進んでも、現在のテキストが自分が書いたものと一致していれば許可する
        if (expectedText != null && ClipboardWriter.TryReadUnicodeText(out string? currentText))
            return string.Equals(currentText, expectedText, StringComparison.Ordinal);

        return false;
    }

    private static async Task WaitUntilWindowHiddenAsync(IntPtr selfHwnd, int maxWaitMs, CancellationToken ct)
    {
        if (selfHwnd == IntPtr.Zero) return;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxWaitMs && IsWindowVisible(selfHwnd))
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(15, ct).ConfigureAwait(false);
        }
    }

    private static async Task<bool> EnsureForegroundAsync(IntPtr targetHwnd, int maxWaitMs, CancellationToken ct)
    {
        IntPtr targetRoot = GetRootOrSelf(targetHwnd);
        if (IsTargetForeground(targetHwnd, targetRoot))
            return true;

        // まずは通常の SetForegroundWindow を試行
        TryBringToForeground(targetHwnd, useAttachThreadInput: false);

        var sw = Stopwatch.StartNew();
        bool retriedWithAttach = false;

        while (sw.ElapsedMilliseconds < maxWaitMs)
        {
            ct.ThrowIfCancellationRequested();
            if (IsTargetForeground(targetHwnd, targetRoot))
                return true;

            // 45ms 経っても前面化が弾かれている場合は AttachThreadInput を併用して再試行
            if (!retriedWithAttach && sw.ElapsedMilliseconds >= 45)
            {
                retriedWithAttach = true;
                TryBringToForeground(targetHwnd, useAttachThreadInput: true);
            }

            await Task.Delay(15, ct).ConfigureAwait(false);
        }

        return IsTargetForeground(targetHwnd, targetRoot);
    }

    private static bool IsTargetForeground(IntPtr targetHwnd, IntPtr targetRoot)
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        if (fg == targetHwnd) return true;
        return targetRoot != IntPtr.Zero && GetRootOrSelf(fg) == targetRoot;
    }

    private static IntPtr GetRootOrSelf(IntPtr hwnd)
    {
        IntPtr root = GetAncestor(hwnd, GA_ROOT);
        return root != IntPtr.Zero ? root : hwnd;
    }

    private static void TryBringToForeground(IntPtr targetHwnd, bool useAttachThreadInput)
    {
        if (IsIconic(targetHwnd))
            ShowWindow(targetHwnd, SW_RESTORE);

        if (!useAttachThreadInput)
        {
            SetForegroundWindow(targetHwnd);
            return;
        }

        // ThreadPool スレッドには Win32 メッセージキューが無いため、AttachThreadInput 前にキューを確実に生成する
        PeekMessage(out _, IntPtr.Zero, 0, 0, PM_NOREMOVE);

        uint currentThreadId = GetCurrentThreadId();
        IntPtr currentFg = NativeMethods.GetForegroundWindow();
        uint fgThreadId = currentFg != IntPtr.Zero ? GetWindowThreadProcessId(currentFg, out _) : 0;
        uint targetThreadId = GetWindowThreadProcessId(targetHwnd, out _);

        bool attachedToFg = false;
        bool attachedToTarget = false;

        try
        {
            if (fgThreadId != 0 && fgThreadId != currentThreadId)
                attachedToFg = AttachThreadInput(currentThreadId, fgThreadId, true);

            if (targetThreadId != 0 && targetThreadId != currentThreadId && targetThreadId != fgThreadId)
                attachedToTarget = AttachThreadInput(currentThreadId, targetThreadId, true);

            BringWindowToTop(targetHwnd);
            SetForegroundWindow(targetHwnd);
        }
        finally
        {
            if (attachedToTarget)
                AttachThreadInput(currentThreadId, targetThreadId, false);
            if (attachedToFg)
                AttachThreadInput(currentThreadId, fgThreadId, false);
        }
    }

    public static async Task<bool> SendCtrlVReliableAsync(Func<bool>? preSendCheck = null, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || (preSendCheck != null && !preSendCheck()))
            return false;

        ushort ctrlScan = (ushort)MapVirtualKey(VK_CONTROL, MAPVK_VK_TO_VSC);
        ushort vScan = (ushort)MapVirtualKey(VK_V, MAPVK_VK_TO_VSC);

        int size = Marshal.SizeOf<INPUT>();

        if (SendInput(1, new[] { MakeKeyInput(VK_CONTROL, ctrlScan, keyUp: false) }, size) != 1)
            return false;

        bool vPressed = false;
        try
        {
            await Task.Delay(15, ct).ConfigureAwait(false);
            if (preSendCheck != null && !preSendCheck())
                return false;

            if (SendInput(1, new[] { MakeKeyInput(VK_V, vScan, keyUp: false) }, size) != 1)
                return false;
            vPressed = true;

            await Task.Delay(15).ConfigureAwait(false);
            if (SendInput(1, new[] { MakeKeyInput(VK_V, vScan, keyUp: true) }, size) != 1)
                return false;
            vPressed = false;

            await Task.Delay(15).ConfigureAwait(false);
            return true;
        }
        finally
        {
            if (vPressed)
                SendInput(1, new[] { MakeKeyInput(VK_V, vScan, keyUp: true) }, size);

            // Ctrl キーが押しっぱなしにならないよう必ず解放する
            SendInput(1, new[] { MakeKeyInput(VK_CONTROL, ctrlScan, keyUp: true) }, size);
        }
    }

    private static INPUT MakeKeyInput(ushort vk, ushort scan, bool keyUp) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = scan,
                dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                time = 0,
                dwExtraInfo = IntPtr.Zero
            }
        }
    };

    private static async Task WaitForModifierReleaseAsync(int maxWaitMs, CancellationToken ct)
    {
        int waited = 0;
        while (waited < maxWaitMs)
        {
            ct.ThrowIfCancellationRequested();
            bool altDown = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
            bool shiftDown = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
            bool winDown = ((GetAsyncKeyState(VK_LWIN) | GetAsyncKeyState(VK_RWIN)) & 0x8000) != 0;
            if (!altDown && !shiftDown && !winDown)
                return;

            await Task.Delay(15, ct).ConfigureAwait(false);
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
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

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
