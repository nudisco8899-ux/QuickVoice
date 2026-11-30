using QuickVoice.Core.Models;

namespace QuickVoice.Core.Services;

/// <summary>
/// §3.4 空入力・誤爆ガード（多層）。
/// 1. 録音長下限（既定 0.4 秒）未満なら破棄
/// 2. VAD で発話区間ゼロなら破棄（クラウド送信もしない）
/// 3. 信頼度（no_speech_prob / avg_logprob）による低信頼破棄
/// 4. 空白除去後に空文字なら破棄（文字数の少なさだけでは落とさない）
/// 5. 既知の幻聴定型句は無音に近い・低信頼の場合に限る補助ガードとしてのみ適用
/// </summary>
public sealed class TranscriptGuard
{
    public double MinDurationSeconds { get; set; } = 0.4;
    public double MaxNoSpeechProb { get; set; } = 0.72;
    public double MinAvgLogProb { get; set; } = -1.25;
    public double LowConfidenceRmsThreshold { get; set; } = 0.028;

    private static readonly HashSet<string> HallucinationPhrases = new(StringComparer.OrdinalIgnoreCase)
    {
        "ご視聴ありがとうございました",
        "ご視聴ありがとうございます",
        "最後までご視聴ありがとうございました",
        "チャンネル登録よろしくお願いします",
        "高評価よろしくお願いします",
        "お疲れ様でした",
        "字幕",
        "Thank you for watching",
        "Thanks for watching",
        "Subtitles by"
    };

    public GuardDecision EvaluateBeforeStt(double originalDurationSeconds, VadAnalysisResult vad)
    {
        if (originalDurationSeconds < MinDurationSeconds)
            return new GuardDecision(false, $"録音時間が短すぎます ({originalDurationSeconds:F2}s < {MinDurationSeconds:F2}s)");

        if (!vad.HasSpeech || vad.TrimmedPcm16.Length == 0)
            return new GuardDecision(false, "発話が検出されませんでした（無音・ノイズ）");

        return new GuardDecision(true, null);
    }

    public GuardDecision EvaluateAfterStt(SttResult result, VadAnalysisResult vad, bool canFallbackToLocal)
    {
        string trimmed = (result.Text ?? string.Empty).Trim();

        // 4. 空白除去後に空文字なら破棄（クラウドが空応答かつ発話ありならローカル再認識を許可）
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            bool shouldFallback = canFallbackToLocal && result.Provider != SttProviderKind.LocalWhisper && vad.HasSpeech;
            return new GuardDecision(false, "認識結果が空でした", ShouldFallbackToLocal: shouldFallback);
        }

        // 3. 信頼度情報による低信頼破棄
        if (result.NoSpeechProb.HasValue && result.NoSpeechProb.Value >= MaxNoSpeechProb)
        {
            return new GuardDecision(false, $"無音確率が高いため破棄しました (no_speech_prob={result.NoSpeechProb.Value:F2})");
        }

        if (result.AvgLogProb.HasValue && result.AvgLogProb.Value <= MinAvgLogProb)
        {
            return new GuardDecision(false, $"認識信頼度が低いため破棄しました (avg_logprob={result.AvgLogProb.Value:F2})");
        }

        // 補助ガード: 既知の幻聴定型句は「無音に近い・低信頼」の場合に限り破棄（通常の正当な発話は落とさない）
        string normalized = trimmed.TrimEnd('。', '！', '!', '.', '、', ' ');
        bool isHallucinationPhrase = HallucinationPhrases.Contains(normalized);
        if (isHallucinationPhrase)
        {
            bool lowSignal = vad.PeakRms < LowConfidenceRmsThreshold || vad.SpeechDurationSeconds < 0.35;
            bool lowConfidence = (result.NoSpeechProb.HasValue && result.NoSpeechProb.Value >= 0.45)
                              || (result.AvgLogProb.HasValue && result.AvgLogProb.Value <= -0.80);
            if (lowSignal || lowConfidence)
            {
                return new GuardDecision(false, "低信頼な幻聴定型句を検出したため破棄しました");
            }
        }

        // 注意: 「はい」等の極短文は絶対に文字数だけで破棄しない
        return new GuardDecision(true, null);
    }
}
