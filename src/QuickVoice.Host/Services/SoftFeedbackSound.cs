using System.Media;

namespace QuickVoice.Host.Services;

/// <summary>
/// 録音開始時の任意フィードバック音。
/// Windows のシステム警告音（SystemSounds.Asterisk / Beep 等）は一切使わず、
/// 設定で明示的に有効化された場合のみ、メモリ上で生成した短く柔らかいソフトチャイムを鳴らす。
/// </summary>
internal static class SoftFeedbackSound
{
    private static byte[]? _cachedWav;

    public static void PlaySoftStartChime()
    {
        try
        {
            byte[] wav = _cachedWav ??= BuildSoftChimeWav();
            using var ms = new MemoryStream(wav, writable: false);
            using var player = new SoundPlayer(ms);
            player.Play();
        }
        catch
        {
            // 再生失敗しても絶対に Windows 警告音へフォールバックしない
        }
    }

    private static byte[] BuildSoftChimeWav()
    {
        const int sampleRate = 22050;
        const double durationSec = 0.055; // 55ms のごく短いソフト音
        int sampleCount = (int)(sampleRate * durationSec);
        int dataBytes = sampleCount * 2;

        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);

        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);

        for (int i = 0; i < sampleCount; i++)
        {
            double t = (double)i / sampleRate;
            double p = (double)i / sampleCount;
            // ハン窓エンベロープでクリックノイズなし・控えめな音量（0.12）
            double env = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * p));
            double freq = 660.0 + 180.0 * p;
            short sample = (short)(Math.Sin(2.0 * Math.PI * freq * t) * env * 0.12 * short.MaxValue);
            bw.Write(sample);
        }

        return ms.ToArray();
    }
}
