using QuickVoice.Core.Models;

namespace QuickVoice.Core.Audio;

/// <summary>
/// 短文音声入力向けエネルギー＋ゼロ交差率ベースの軽量 VAD。
/// 用途（§2-10）: 空入力・無音判定、前後無音のトリム、レベルメーター計算。
/// 自動停止には使わない。
/// </summary>
public sealed class SimpleVad
{
    public const int FrameDurationMs = 20;
    public const int SamplesPerFrame = WavEncoder.TargetSampleRate * FrameDurationMs / 1000; // 320
    public const int BytesPerFrame = SamplesPerFrame * 2; // 640

    public double RmsThreshold { get; set; } = 0.008; // 約 -42 dBFS（小声マイクでも語頭・語尾を落としにくくする）
    public double MaxNoiseFloorRms { get; set; } = 0.025; // 発話自体をノイズフロアと誤認しないための上限
    public double AdaptiveNoiseMultiplier { get; set; } = 2.6;
    public int MinSpeechFrames { get; set; } = 4; // 80ms 以上の発話
    public int PaddingFramesBefore { get; set; } = 20; // 400ms
    public int PaddingFramesAfter { get; set; } = 25;  // 500ms

    public VadAnalysisResult AnalyzeAndTrim(byte[] pcm16Mono16k)
    {
        double origDuration = WavEncoder.GetDurationSeconds(pcm16Mono16k.Length);
        int totalFrames = pcm16Mono16k.Length / BytesPerFrame;
        if (totalFrames == 0)
        {
            return new VadAnalysisResult(Array.Empty<byte>(), origDuration, 0, 0, 0, 0, false);
        }

        var frameRms = new double[totalFrames];
        var frameZcr = new double[totalFrames];
        double peakRms = 0;

        for (int f = 0; f < totalFrames; f++)
        {
            int byteOffset = f * BytesPerFrame;
            double sumSq = 0;
            int zeroCrossings = 0;
            short prev = 0;

            for (int s = 0; s < SamplesPerFrame; s++)
            {
                short sample = BitConverter.ToInt16(pcm16Mono16k, byteOffset + s * 2);
                double norm = sample / 32768.0;
                sumSq += norm * norm;
                if (s > 0 && ((sample >= 0 && prev < 0) || (sample < 0 && prev >= 0)))
                    zeroCrossings++;
                prev = sample;
            }

            double rms = Math.Sqrt(sumSq / SamplesPerFrame);
            frameRms[f] = rms;
            frameZcr[f] = (double)zeroCrossings / SamplesPerFrame;
            if (rms > peakRms) peakRms = rms;
        }

        // ノイズフロア推定（下位 10% パーセンタイルの RMS。ただし全体が発話で埋まっている短文で
        // 発話自体をノイズフロアと誤認しないよう MaxNoiseFloorRms で上限を掛ける）
        var sortedRms = (double[])frameRms.Clone();
        Array.Sort(sortedRms);
        double noiseFloor = sortedRms[(int)(totalFrames * 0.10)];
        double cappedNoiseFloor = Math.Min(noiseFloor, MaxNoiseFloorRms);
        double effectiveThreshold = Math.Max(RmsThreshold, cappedNoiseFloor * AdaptiveNoiseMultiplier);

        // 発話フレーム判定（音声帯域の ZCR は通常 0.01〜0.45 程度。極端なクリック/定常ハムを抑制）
        var isSpeech = new bool[totalFrames];
        int speechFrames = 0;
        for (int f = 0; f < totalFrames; f++)
        {
            bool voiceLike = frameRms[f] >= effectiveThreshold && frameZcr[f] >= 0.005 && frameZcr[f] <= 0.65;
            isSpeech[f] = voiceLike;
            if (voiceLike) speechFrames++;
        }

        // 孤立した 1 フレームだけのクリックノイズを除去
        int cleanedSpeechFrames = 0;
        int firstSpeech = -1;
        int lastSpeech = -1;
        for (int f = 0; f < totalFrames; f++)
        {
            if (!isSpeech[f]) continue;
            bool hasNeighbor = (f > 0 && isSpeech[f - 1]) || (f + 1 < totalFrames && isSpeech[f + 1]);
            if (hasNeighbor || frameRms[f] >= effectiveThreshold * 2.0)
            {
                cleanedSpeechFrames++;
                if (firstSpeech < 0) firstSpeech = f;
                lastSpeech = f;
            }
        }

        bool hasSpeech = cleanedSpeechFrames >= MinSpeechFrames && firstSpeech >= 0;
        if (!hasSpeech)
        {
            return new VadAnalysisResult(
                Array.Empty<byte>(),
                origDuration,
                0,
                cleanedSpeechFrames * (FrameDurationMs / 1000.0),
                cleanedSpeechFrames,
                peakRms,
                false);
        }

        // ヒステリシス拡張: 発話が確定した後は、より低い閾値で語頭・語尾の弱い子音や末尾数字まで残す
        double boundaryThreshold = Math.Max(0.0025, Math.Max(cappedNoiseFloor * 1.5, effectiveThreshold * 0.25));
        int expandedStart = firstSpeech;
        while (expandedStart > 0 && frameRms[expandedStart - 1] >= boundaryThreshold)
            expandedStart--;
        int expandedEnd = lastSpeech;
        while (expandedEnd + 1 < totalFrames && frameRms[expandedEnd + 1] >= boundaryThreshold)
            expandedEnd++;

        int trimStartFrame = Math.Max(0, expandedStart - PaddingFramesBefore);
        int trimEndFrame = Math.Min(totalFrames - 1, expandedEnd + PaddingFramesAfter);
        int trimStartByte = trimStartFrame * BytesPerFrame;
        int trimLengthBytes = (trimEndFrame - trimStartFrame + 1) * BytesPerFrame;
        if (trimStartByte + trimLengthBytes > pcm16Mono16k.Length)
            trimLengthBytes = pcm16Mono16k.Length - trimStartByte;

        var trimmed = new byte[trimLengthBytes];
        Buffer.BlockCopy(pcm16Mono16k, trimStartByte, trimmed, 0, trimLengthBytes);

        return new VadAnalysisResult(
            trimmed,
            origDuration,
            WavEncoder.GetDurationSeconds(trimmed.Length),
            cleanedSpeechFrames * (FrameDurationMs / 1000.0),
            cleanedSpeechFrames,
            peakRms,
            true);
    }

    /// <summary>リアルタイムのレベルメーター表示用（0.0〜1.0）。</summary>
    public static double ComputeNormalizedLevel(ReadOnlySpan<byte> pcm16Bytes)
    {
        int samples = pcm16Bytes.Length / 2;
        if (samples == 0) return 0;
        double sumSq = 0;
        for (int i = 0; i < samples; i++)
        {
            short s = BitConverter.ToInt16(pcm16Bytes.Slice(i * 2, 2));
            double n = s / 32768.0;
            sumSq += n * n;
        }
        double rms = Math.Sqrt(sumSq / samples);
        // -50 dB 〜 -6 dB を 0.0 〜 1.0 に対数マップ
        if (rms <= 1e-6) return 0;
        double db = 20.0 * Math.Log10(rms);
        return Math.Clamp((db + 50.0) / 44.0, 0.0, 1.0);
    }
}
