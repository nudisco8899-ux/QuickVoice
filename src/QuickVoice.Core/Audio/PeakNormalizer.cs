namespace QuickVoice.Core.Audio;

/// <summary>
/// 送信前のピーク正規化。
/// eval 35 発話の実測でピークが -26〜-21 dBFS と低く、+12 dB 持ち上げると
/// Groq の平均 CER が 14.7% → 10.7% に改善した。+16 dB では変わらなかったため、
/// 目標は -14 dBFS（実測から約 +12 dB 相当）に置いている。
/// VAD と誤爆ガードの判定を変えないよう、必ず判定の「後」に適用すること。
/// </summary>
public static class PeakNormalizer
{
    public const double DefaultTargetDbFs = -14.0;
    public const double MaxGainDb = 18.0;
    public const double MinPeakDbFs = -45.0; // これ以下は無音とみなし増幅しない（ノイズだけを持ち上げないため）

    /// <summary>pcm16 をその場で正規化し、実際に適用したゲイン(dB)を返す。0 なら未適用。</summary>
    public static double NormalizeInPlace(byte[] pcm16Mono16k, double targetDbFs = DefaultTargetDbFs)
    {
        if (pcm16Mono16k is null || pcm16Mono16k.Length < 2) return 0.0;

        int peak = 0;
        for (int i = 0; i + 1 < pcm16Mono16k.Length; i += 2)
        {
            short s = (short)(pcm16Mono16k[i] | (pcm16Mono16k[i + 1] << 8));
            int a = s == short.MinValue ? short.MaxValue : Math.Abs((int)s);
            if (a > peak) peak = a;
        }
        if (peak == 0) return 0.0;

        double peakDb = 20.0 * Math.Log10(peak / 32768.0);
        if (peakDb < MinPeakDbFs) return 0.0;

        double gainDb = targetDbFs - peakDb;
        if (gainDb <= 0.0) return 0.0; // 十分な音量なら触らない（絞らない）
        if (gainDb > MaxGainDb) gainDb = MaxGainDb;

        double factor = Math.Pow(10.0, gainDb / 20.0);
        for (int i = 0; i + 1 < pcm16Mono16k.Length; i += 2)
        {
            short s = (short)(pcm16Mono16k[i] | (pcm16Mono16k[i + 1] << 8));
            short c = (short)Math.Clamp(s * factor, -32768.0, 32767.0);
            pcm16Mono16k[i] = (byte)(c & 0xFF);
            pcm16Mono16k[i + 1] = (byte)((c >> 8) & 0xFF);
        }
        return gainDb;
    }
}
