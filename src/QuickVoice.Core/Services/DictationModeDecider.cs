using QuickVoice.Core.Models;

namespace QuickVoice.Core.Services;

public enum TapAction
{
    StartNormal,
    StopRecording,
    UpgradeToTranslation,
    ConfirmPending,
    Ignore
}

/// <summary>
/// 同一ショートカットのタップ回数・経過時間から次の動作を決定する純粋ロジック。
/// </summary>
public static class DictationModeDecider
{
    public const int MinWindowMs = 250;
    public const int MaxWindowMs = 1000;

    public static int ClampWindowMs(int windowMs) => Math.Clamp(windowMs, MinWindowMs, MaxWindowMs);

    public static TapAction Decide(
        AppState state,
        DictationMode currentMode,
        double elapsedMs,
        bool doubleTapEnabled,
        int windowMs)
    {
        return state switch
        {
            AppState.Idle => TapAction.StartNormal,
            AppState.Recording => ShouldUpgrade(currentMode, elapsedMs, doubleTapEnabled, windowMs)
                ? TapAction.UpgradeToTranslation
                : TapAction.StopRecording,
            AppState.Confirming => TapAction.ConfirmPending,
            AppState.Transcribing => TapAction.Ignore,
            AppState.Commit => TapAction.Ignore,
            _ => TapAction.Ignore
        };
    }

    private static bool ShouldUpgrade(
        DictationMode currentMode,
        double elapsedMs,
        bool doubleTapEnabled,
        int windowMs)
    {
        if (!doubleTapEnabled || currentMode != DictationMode.Normal)
            return false;

        if (double.IsNaN(elapsedMs) || double.IsInfinity(elapsedMs) || elapsedMs < 0)
            return false;

        int clampedWindow = ClampWindowMs(windowMs);
        return elapsedMs <= clampedWindow;
    }
}
