using System.Runtime.InteropServices;

namespace QuickVoice.Host.Win32;

/// <summary>
/// §3.3 / §3.6 クリップボード書き込み（Win32、他アプリ保持時のリトライ付き）。
/// - 20ms × 5 回リトライ。
/// - プライバシー設定が有効な場合、Windows クリップボード履歴 (Win+V) およびクラウド同期から除外するフォーマットを付与する。
/// </summary>
public static class ClipboardWriter
{
    private static readonly uint CfExcludeMonitor = NativeMethods.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint CfCanIncludeHistory = NativeMethods.RegisterClipboardFormat("CanIncludeInClipboardHistory");
    private static readonly uint CfCanUploadToCloud = NativeMethods.RegisterClipboardFormat("CanUploadToCloudClipboard");

    public static async Task<(bool Success, string? ErrorMessage)> TrySetTextWithRetryAsync(
        string text,
        bool excludeFromHistoryAndCloud,
        int maxAttempts = 5,
        int retryDelayMs = 20)
    {
        if (text == null) return (false, "コピー対象が空です");

        int lastErr = 0;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (TryWriteOnce(text, excludeFromHistoryAndCloud, out lastErr))
                return (true, null);

            if (attempt < maxAttempts)
                await Task.Delay(retryDelayMs).ConfigureAwait(false);
        }

        return (false, $"クリップボードへの書き込みに失敗しました (Win32 Error={lastErr}, {maxAttempts}回試行)");
    }

    private static bool TryWriteOnce(string text, bool excludeFromHistoryAndCloud, out int lastError)
    {
        lastError = 0;
        if (!NativeMethods.OpenClipboard(IntPtr.Zero))
        {
            lastError = Marshal.GetLastWin32Error();
            return false;
        }

        try
        {
            if (!NativeMethods.EmptyClipboard())
            {
                lastError = Marshal.GetLastWin32Error();
                return false;
            }

            if (!SetUnicodeTextUnsafe(text, out lastError))
                return false;

            if (excludeFromHistoryAndCloud)
            {
                // DWORD 0 を書くことで Windows 11 のクリップボード履歴・クラウド同期から除外
                SetDwordFormatUnsafe(CfExcludeMonitor, 0);
                SetDwordFormatUnsafe(CfCanIncludeHistory, 0);
                SetDwordFormatUnsafe(CfCanUploadToCloud, 0);
            }

            return true;
        }
        finally
        {
            NativeMethods.CloseClipboard();
        }
    }

    private static bool SetUnicodeTextUnsafe(string text, out int lastError)
    {
        lastError = 0;
        byte[] bytes = System.Text.Encoding.Unicode.GetBytes(text + "\0");
        IntPtr hGlobal = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE, (UIntPtr)bytes.Length);
        if (hGlobal == IntPtr.Zero)
        {
            lastError = Marshal.GetLastWin32Error();
            return false;
        }

        IntPtr locked = NativeMethods.GlobalLock(hGlobal);
        if (locked == IntPtr.Zero)
        {
            lastError = Marshal.GetLastWin32Error();
            NativeMethods.GlobalFree(hGlobal);
            return false;
        }

        try
        {
            Marshal.Copy(bytes, 0, locked, bytes.Length);
        }
        finally
        {
            NativeMethods.GlobalUnlock(hGlobal);
        }

        if (NativeMethods.SetClipboardData(NativeMethods.CF_UNICODETEXT, hGlobal) == IntPtr.Zero)
        {
            lastError = Marshal.GetLastWin32Error();
            NativeMethods.GlobalFree(hGlobal);
            return false;
        }

        // SetClipboardData 成功後は OS が所有権を持つため GlobalFree しない
        return true;
    }

    private static void SetDwordFormatUnsafe(uint format, int value)
    {
        if (format == 0) return;
        IntPtr hGlobal = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE, (UIntPtr)4);
        if (hGlobal == IntPtr.Zero) return;

        IntPtr locked = NativeMethods.GlobalLock(hGlobal);
        if (locked == IntPtr.Zero)
        {
            NativeMethods.GlobalFree(hGlobal);
            return;
        }

        try
        {
            Marshal.WriteInt32(locked, value);
        }
        finally
        {
            NativeMethods.GlobalUnlock(hGlobal);
        }

        if (NativeMethods.SetClipboardData(format, hGlobal) == IntPtr.Zero)
        {
            NativeMethods.GlobalFree(hGlobal);
        }
    }
}
