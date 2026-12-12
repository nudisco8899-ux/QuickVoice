using System.Text;
using QuickVoice.Core.Models;
using QuickVoice.Core.Stt;

namespace QuickVoice.Host.Services;

/// <summary>
/// %LocalAppData%\QuickVoice\diagnostic.log へ1行単位で診断ログを追記する。
/// 本文・APIキー全文・音声データは一切受け取らず書かない。
/// </summary>
internal static class DiagnosticLogger
{
    private static readonly object Sync = new();

    public static void LogSettings(string eventKind, AppSettings settings, string? settingsLoadStatus = null)
    {
        WriteLine(DiagnosticLineFormatter.FormatSettingsLine(eventKind, settings, settingsLoadStatus));
    }

    public static void LogConversion(
        AppSettings settings,
        string? configuredApiKey,
        string keySource,
        string settingsLoadStatus,
        SttOrchestratorDiagnostic diag)
    {
        WriteLine(DiagnosticLineFormatter.FormatConversionLine(
            settings,
            configuredApiKey,
            keySource,
            settingsLoadStatus,
            diag));
    }

    private static void WriteLine(string message)
    {
        try
        {
            string path = AppPaths.DiagnosticLogFilePath;
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string stamped = $"{DateTimeOffset.Now:yyyy-MM-ddTHH:mm:ss.fffzzz} {message}{Environment.NewLine}";
            lock (Sync)
            {
                File.AppendAllText(path, stamped, Encoding.UTF8);
            }
        }
        catch
        {
            // 診断ログの書込失敗で音声認識動作を妨げない
        }
    }
}
