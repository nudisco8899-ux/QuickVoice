using System.Text;

namespace QuickVoice.Core.Audio;

/// <summary>
/// 16kHz / 16-bit / Mono PCM に対する WAV エンコーダ &amp; ユーティリティ。
/// 音声データはメモリ上のみ（byte[] / MemoryStream）で扱い、既定ではディスクに書き出さない。
/// </summary>
public static class WavEncoder
{
    public const int TargetSampleRate = 16000;
    public const int TargetChannels = 1;
    public const int BitsPerSample = 16;
    public const int BytesPerSecond = TargetSampleRate * TargetChannels * (BitsPerSample / 8);

    public static byte[] EncodePcm16Mono16k(ReadOnlySpan<byte> pcmBytes)
    {
        int dataLength = pcmBytes.Length;
        byte[] wav = new byte[44 + dataLength];
        using var ms = new MemoryStream(wav, writable: true);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);

        bw.Write("RIFF"u8);
        bw.Write(36 + dataLength);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16); // PCM chunk size
        bw.Write((short)1); // PCM format
        bw.Write((short)TargetChannels);
        bw.Write(TargetSampleRate);
        bw.Write(BytesPerSecond);
        bw.Write((short)(TargetChannels * (BitsPerSample / 8)));
        bw.Write((short)BitsPerSample);
        bw.Write("data"u8);
        bw.Write(dataLength);
        bw.Write(pcmBytes);

        return wav;
    }

    public static byte[] ReadPcm16Mono16kFromWavFile(string wavFilePath)
    {
        using var reader = new NAudio.Wave.AudioFileReader(wavFilePath);
        return ResampleToPcm16Mono16k(reader);
    }

    public static byte[] ResampleToPcm16Mono16k(NAudio.Wave.ISampleProvider source)
    {
        NAudio.Wave.ISampleProvider mono = source.WaveFormat.Channels switch
        {
            1 => source,
            2 => new NAudio.Wave.SampleProviders.StereoToMonoSampleProvider(source)
            {
                LeftVolume = 0.5f,
                RightVolume = 0.5f
            },
            _ => new MultiChannelToMonoSampleProvider(source)
        };

        NAudio.Wave.ISampleProvider resampled = mono.WaveFormat.SampleRate == TargetSampleRate
            ? mono
            : new NAudio.Wave.SampleProviders.WdlResamplingSampleProvider(mono, TargetSampleRate);

        var outStream = new MemoryStream();
        var floatBuffer = new float[TargetSampleRate];
        var pcmBuffer = new byte[TargetSampleRate * 2];

        int read;
        while ((read = resampled.Read(floatBuffer, 0, floatBuffer.Length)) > 0)
        {
            for (int i = 0; i < read; i++)
            {
                float clamped = Math.Clamp(floatBuffer[i], -1.0f, 1.0f);
                short sample = (short)Math.Round(clamped * short.MaxValue);
                pcmBuffer[i * 2] = (byte)(sample & 0xFF);
                pcmBuffer[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
            }
            outStream.Write(pcmBuffer, 0, read * 2);
        }

        return outStream.ToArray();
    }

    public static double GetDurationSeconds(int pcm16ByteLength) =>
        pcm16ByteLength <= 0 ? 0.0 : (double)pcm16ByteLength / BytesPerSecond;
}

internal sealed class MultiChannelToMonoSampleProvider : NAudio.Wave.ISampleProvider
{
    private readonly NAudio.Wave.ISampleProvider _source;
    private readonly int _channels;
    private float[] _sourceBuffer = Array.Empty<float>();

    public NAudio.Wave.WaveFormat WaveFormat { get; }

    public MultiChannelToMonoSampleProvider(NAudio.Wave.ISampleProvider source)
    {
        _source = source;
        _channels = source.WaveFormat.Channels;
        WaveFormat = NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int needed = count * _channels;
        if (_sourceBuffer.Length < needed)
            _sourceBuffer = new float[needed];

        int read = _source.Read(_sourceBuffer, 0, needed);
        int frames = read / _channels;
        for (int f = 0; f < frames; f++)
        {
            float sum = 0f;
            int baseIdx = f * _channels;
            for (int c = 0; c < _channels; c++)
                sum += _sourceBuffer[baseIdx + c];
            buffer[offset + f] = sum / _channels;
        }
        return frames;
    }
}
