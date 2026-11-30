using Concentus.Enums;
using Concentus.Oggfile;
using Concentus.Structs;

namespace QuickVoice.Core.Audio;

/// <summary>
/// 16kHz / 16-bit / Mono PCM を Ogg/Opus (.ogg) へメモリ上で圧縮する。
/// 5 秒の音声（生 WAV 約 160 KB）を約 15〜22 KB へ圧縮し、クラウド送信遅延を抑える。
/// </summary>
public static class OggOpusEncoder
{
    public static byte[] EncodePcm16Mono16k(byte[] pcm16Bytes, int bitrate = 24000)
    {
        if (pcm16Bytes.Length == 0)
            return Array.Empty<byte>();

        int sampleCount = pcm16Bytes.Length / 2;
        var samples = new short[sampleCount];
        Buffer.BlockCopy(pcm16Bytes, 0, samples, 0, sampleCount * 2);

        using var ms = new MemoryStream();
#pragma warning disable CS0618
        var encoder = new OpusEncoder(WavEncoder.TargetSampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
#pragma warning restore CS0618
        encoder.Bitrate = bitrate;
        encoder.Complexity = 5;
        encoder.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;

        var tags = new OpusTags();
        var oggStream = new OpusOggWriteStream(encoder, ms, tags, WavEncoder.TargetSampleRate);
        oggStream.WriteSamples(samples, 0, samples.Length);
        oggStream.Finish();

        return ms.ToArray();
    }
}
