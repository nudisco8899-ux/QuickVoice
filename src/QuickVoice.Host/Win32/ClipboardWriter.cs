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

    public static async Task<(bool Success, string? ErrorMessage, uint SequenceNumber)> TrySetTextWithRetryAsync(
        string text,
        bool excludeFromHistoryAndCloud,
        CancellationToken ct = default,
        int maxAttempts = 5,
        int retryDelayMs = 20)
    {
        if (text == null) return (false, "コピー対象が空です", 0);

        int lastErr = 0;
        bool exclusionFailed = false;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            if (TryWriteOnce(text, excludeFromHistoryAndCloud, out lastErr, out exclusionFailed, out uint seq))
                return (true, null, seq);

            if (attempt < maxAttempts)
                await Task.Delay(retryDelayMs, ct).ConfigureAwait(false);
        }

        string msg = exclusionFailed
            ? $"クリップボード履歴・クラウド同期の除外設定に失敗しました (Win32 Error={lastErr}, {maxAttempts}回試行)"
            : $"クリップボードへの書き込みに失敗しました (Win32 Error={lastErr}, {maxAttempts}回試行)";
        return (false, msg, 0);
    }

    private static bool TryWriteOnce(
        string text,
        bool excludeFromHistoryAndCloud,
        out int lastError,
        out bool exclusionFailed,
        out uint sequenceNumber)
    {
        lastError = 0;
        exclusionFailed = false;
        sequenceNumber = 0;

        if (!NativeMethods.OpenClipboard(IntPtr.Zero))
        {
            lastError = Marshal.GetLastWin32Error();
            return false;
        }

        bool wrote = false;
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
                if (!SetDwordFormatUnsafe(CfExcludeMonitor, 0, out lastError)
                    || !SetDwordFormatUnsafe(CfCanIncludeHistory, 0, out lastError)
                    || !SetDwordFormatUnsafe(CfCanUploadToCloud, 0, out lastError))
                {
                    exclusionFailed = true;
                    NativeMethods.EmptyClipboard();
                    return false;
                }
            }

            wrote = true;
            return true;
        }
        finally
        {
            NativeMethods.CloseClipboard();
            if (wrote)
            {
                // CloseClipboard 後の確定シーケンス番号を取得する
                sequenceNumber = NativeMethods.GetClipboardSequenceNumber();
            }
        }
    }

    /// <summary>
    /// 現在のクリップボード上の CF_UNICODETEXT を安全に読み取る（シーケンス番号不一致時の内容一致確認用）。
    /// </summary>
    public static bool TryReadUnicodeText(out string? text, int maxAttempts = 3, int retryDelayMs = 5)
    {
        text = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            if (NativeMethods.OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    IntPtr hData = NativeMethods.GetClipboardData(NativeMethods.CF_UNICODETEXT);
                    if (hData == IntPtr.Zero)
                        return false;

                    IntPtr locked = NativeMethods.GlobalLock(hData);
                    if (locked == IntPtr.Zero)
                        return false;

                    try
                    {
                        text = Marshal.PtrToStringUni(locked) ?? string.Empty;
                        return true;
                    }
                    finally
                    {
                        NativeMethods.GlobalUnlock(hData);
                    }
                }
                finally
                {
                    NativeMethods.CloseClipboard();
                }
            }

            if (attempt < maxAttempts && retryDelayMs > 0)
                Thread.Sleep(retryDelayMs);
        }

        return false;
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

    private static bool SetDwordFormatUnsafe(uint format, int value, out int lastError)
    {
        lastError = 0;
        if (format == 0)
        {
            lastError = Marshal.GetLastWin32Error();
            return false;
        }

        IntPtr hGlobal = NativeMethods.GlobalAlloc(NativeMethods.GMEM_MOVEABLE, (UIntPtr)4);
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
            Marshal.WriteInt32(locked, value);
        }
        finally
        {
            NativeMethods.GlobalUnlock(hGlobal);
        }

        if (NativeMethods.SetClipboardData(format, hGlobal) == IntPtr.Zero)
        {
            lastError = Marshal.GetLastWin32Error();
            NativeMethods.GlobalFree(hGlobal);
            return false;
        }

        return true;
    }
}
