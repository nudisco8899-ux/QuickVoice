using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace QuickVoice.Core.Audio;

public sealed record RecordingStopResult(
    byte[] Pcm16Mono16k,
    double DurationSeconds,
    bool ReachedMaxDuration
);

/// <summary>
/// WASAPI 共有モード録音クラス。
/// - 待機中はマイクストリームを開かない（録音開始時のみオープン、停止時に即時クローズ）。
/// - デバイスのネイティブレートで取得し、録音完了時に 16kHz / 16-bit / Mono PCM へ高品質リサンプルする。
/// - 最大録音長 30 秒でハードキャップし、上限到達時に自動で停止イベントを発火する。
/// - 録音データはすべてメモリ保持し、ディスクには一切書かない。
/// </summary>
public sealed class WasapiRecorder : IDisposable
{
    private readonly object _sync = new();
    private WasapiCapture? _capture;
    private MemoryStream? _rawBuffer;
    private WaveFormat? _captureFormat;
    private System.Threading.Timer? _maxDurationTimer;
    private TaskCompletionSource<bool>? _recordingStoppedTcs;
    private int _captureGeneration;
    private volatile bool _isRecording;
    private volatile bool _acceptingData;
    private volatile bool _reachedMaxDuration;

    public int MaxDurationSeconds { get; set; } = 30;
    public string InputDeviceId { get; set; } = string.Empty;
    public string InputDeviceName { get; set; } = string.Empty;
    public bool IsRecording => _isRecording;

    public event Action<double>? LevelChanged;
    public event Action? MaxDurationReached;
    public event Action<string>? CaptureError;
    public event Action<string, string>? DeviceFallback;

    public void Start()
    {
        string? fallbackRequestedName = null;
        string fallbackActualName = string.Empty;

        lock (_sync)
        {
            if (_isRecording) return;

            CleanupCaptureUnsafe();
            _reachedMaxDuration = false;

            try
            {
                string preferredId = InputDeviceId ?? string.Empty;
                string preferredName = InputDeviceName ?? string.Empty;
                var activeDevices = AudioInputDevices.ListActive();
                var resolution = AudioInputDevices.Resolve(activeDevices, preferredId, preferredName);
                bool fellBack = resolution.FellBackToDefault;

                using var enumerator = new MMDeviceEnumerator();
                MMDevice? device = null;
                if (!string.IsNullOrEmpty(resolution.DeviceId))
                {
                    try
                    {
                        var candidate = enumerator.GetDevice(resolution.DeviceId);
                        if (candidate.State == DeviceState.Active)
                        {
                            device = candidate;
                        }
                        else
                        {
                            candidate.Dispose();
                            fellBack = true;
                        }
                    }
                    catch
                    {
                        fellBack = true;
                    }
                }

                if (device == null)
                {
                    device = GetDefaultCaptureDevice(enumerator);
                }

                var capture = new WasapiCapture(device, useEventSync: true, audioBufferMillisecondsLength: 40);
                _captureFormat = capture.WaveFormat;
                _rawBuffer = new MemoryStream(capacity: 256 * 1024);

                capture.DataAvailable += OnDataAvailable;
                capture.RecordingStopped += OnRecordingStopped;

                _capture = capture;
                _captureGeneration++;
                _recordingStoppedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _acceptingData = true;
                _isRecording = true;

                capture.StartRecording();

                if (fellBack)
                {
                    fallbackRequestedName = !string.IsNullOrWhiteSpace(preferredName) ? preferredName : preferredId;
                    try
                    {
                        fallbackActualName = device.FriendlyName ?? string.Empty;
                    }
                    catch
                    {
                        fallbackActualName = string.Empty;
                    }
                }

                int capMs = Math.Clamp(MaxDurationSeconds, 1, 30) * 1000;
                _maxDurationTimer = new System.Threading.Timer(_ =>
                {
                    if (_isRecording)
                    {
                        _reachedMaxDuration = true;
                        MaxDurationReached?.Invoke();
                    }
                }, null, capMs, Timeout.Infinite);
            }
            catch (UnauthorizedAccessException)
            {
                CleanupCaptureUnsafe();
                throw new InvalidOperationException(
                    "マイクへのアクセスが拒否されました。Windows の「設定 → プライバシーとセキュリティ → マイク」でデスクトップアプリのアクセスを許可してください。");
            }
            catch (System.Runtime.InteropServices.COMException ex) when ((uint)ex.HResult == 0x80070005)
            {
                CleanupCaptureUnsafe();
                throw new InvalidOperationException(
                    "マイクへのアクセス権限がありません（E_ACCESSDENIED）。Windows のマイクプライバシー設定を確認してください。");
            }
            catch (System.Runtime.InteropServices.COMException ex) when ((uint)ex.HResult == 0x80070490)
            {
                CleanupCaptureUnsafe();
                throw new InvalidOperationException(
                    "利用可能なマイクが見つかりませんでした。マイクが接続・有効化されているか確認してください。");
            }
            catch
            {
                CleanupCaptureUnsafe();
                throw;
            }
        }

        if (fallbackRequestedName != null)
        {
            DeviceFallback?.Invoke(fallbackRequestedName, fallbackActualName);
        }
    }

    private static MMDevice GetDefaultCaptureDevice(MMDeviceEnumerator enumerator)
    {
        try
        {
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
        }
        catch
        {
            return enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console);
        }
    }

    public RecordingStopResult StopAndGetPcm16Mono16k()
    {
        byte[] rawBytes;
        WaveFormat? format;
        bool reachedMax;
        WasapiCapture? capture;
        TaskCompletionSource<bool>? stoppedTcs;
        int gen;

        lock (_sync)
        {
            if (!_isRecording && _rawBuffer == null)
            {
                return new RecordingStopResult(Array.Empty<byte>(), 0, false);
            }

            _isRecording = false;
            reachedMax = _reachedMaxDuration;
            _maxDurationTimer?.Dispose();
            _maxDurationTimer = null;

            capture = _capture;
            stoppedTcs = _recordingStoppedTcs;
            gen = _captureGeneration;
        }

        // RecordingStopped 完了まで最終バッファの取り込みを継続してから確定する
        try { capture?.StopRecording(); } catch { }
        if (stoppedTcs != null)
        {
            try { stoppedTcs.Task.Wait(500); } catch { }
        }

        lock (_sync)
        {
            if (_captureGeneration != gen || _rawBuffer == null)
            {
                return new RecordingStopResult(Array.Empty<byte>(), 0, reachedMax);
            }

            _acceptingData = false;
            rawBytes = _rawBuffer.ToArray();
            format = _captureFormat;
            CleanupCaptureUnsafe();
        }

        if (rawBytes.Length == 0 || format == null)
            return new RecordingStopResult(Array.Empty<byte>(), 0, reachedMax);

        using var rawStream = new RawSourceWaveStream(new MemoryStream(rawBytes, writable: false), format);
        byte[] pcm16 = WavEncoder.ResampleToPcm16Mono16k(rawStream.ToSampleProvider());

        int maxBytes = Math.Clamp(MaxDurationSeconds, 1, 30) * WavEncoder.BytesPerSecond;
        if (pcm16.Length > maxBytes)
        {
            var capped = new byte[maxBytes];
            Buffer.BlockCopy(pcm16, 0, capped, 0, maxBytes);
            pcm16 = capped;
            reachedMax = true;
        }

        return new RecordingStopResult(pcm16, WavEncoder.GetDurationSeconds(pcm16.Length), reachedMax);
    }

    public void CancelAndDiscard()
    {
        lock (_sync)
        {
            _isRecording = false;
            _acceptingData = false;
            _reachedMaxDuration = false;
            _maxDurationTimer?.Dispose();
            _maxDurationTimer = null;

            try { _capture?.StopRecording(); } catch { }
            CleanupCaptureUnsafe();
        }
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;
        double level = 0;
        bool emitLevel;

        lock (_sync)
        {
            if (!_acceptingData || _rawBuffer == null || _captureFormat == null) return;
            _rawBuffer.Write(e.Buffer, 0, e.BytesRecorded);
            emitLevel = _isRecording;
            if (emitLevel)
                level = ComputeLevelFromNative(e.Buffer, e.BytesRecorded, _captureFormat);
        }

        if (emitLevel)
            LevelChanged?.Invoke(level);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        bool shouldReportError;
        lock (_sync)
        {
            if (ReferenceEquals(sender, _capture))
                _recordingStoppedTcs?.TrySetResult(true);
            shouldReportError = e.Exception != null && _isRecording;
        }

        if (shouldReportError && e.Exception != null)
        {
            CaptureError?.Invoke($"録音デバイスが中断されました: {e.Exception.Message}");
        }
    }

    private static double ComputeLevelFromNative(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        double sumSq = 0;
        int sampleCount = 0;

        if (format.Encoding == WaveFormatEncoding.IeeeFloat && format.BitsPerSample == 32)
        {
            sampleCount = bytesRecorded / 4;
            for (int i = 0; i < sampleCount; i++)
            {
                float s = BitConverter.ToSingle(buffer, i * 4);
                sumSq += s * s;
            }
        }
        else if (format.BitsPerSample == 16)
        {
            sampleCount = bytesRecorded / 2;
            for (int i = 0; i < sampleCount; i++)
            {
                double s = BitConverter.ToInt16(buffer, i * 2) / 32768.0;
                sumSq += s * s;
            }
        }

        if (sampleCount == 0) return 0;
        double rms = Math.Sqrt(sumSq / sampleCount);
        if (rms <= 1e-6) return 0;
        double db = 20.0 * Math.Log10(rms);
        return Math.Clamp((db + 50.0) / 44.0, 0.0, 1.0);
    }

    private void CleanupCaptureUnsafe()
    {
        _acceptingData = false;
        _recordingStoppedTcs?.TrySetResult(false);
        _recordingStoppedTcs = null;

        if (_capture != null)
        {
            _capture.DataAvailable -= OnDataAvailable;
            _capture.RecordingStopped -= OnRecordingStopped;
            try { _capture.Dispose(); } catch { }
            _capture = null;
        }
        if (_rawBuffer != null)
        {
            try
            {
                if (_rawBuffer.TryGetBuffer(out var seg) && seg.Array != null)
                    Array.Clear(seg.Array, seg.Offset, seg.Count);
                _rawBuffer.Dispose();
            }
            catch { }
            _rawBuffer = null;
        }
        _captureFormat = null;
    }

    public void Dispose()
    {
        CancelAndDiscard();
    }
}

public sealed class AudioDeviceWatcher : IMMNotificationClient, IDisposable
{
    private MMDeviceEnumerator? _enumerator;
    public event Action<string>? DeviceTopologyChanged;

    public void Start()
    {
        try
        {
            _enumerator = new MMDeviceEnumerator();
            _enumerator.RegisterEndpointNotificationCallback(this);
        }
        catch { }
    }

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Capture)
            DeviceTopologyChanged?.Invoke($"既定のマイクが変更されました ({role})");
    }

    public void OnDeviceAdded(string pwstrDeviceId) { }

    public void OnDeviceRemoved(string deviceId)
    {
        DeviceTopologyChanged?.Invoke("オーディオデバイスが取り外されました");
    }

    public void OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (newState != DeviceState.Active)
            DeviceTopologyChanged?.Invoke($"オーディオデバイスの状態が変化しました ({newState})");
    }

    public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) { }

    public void Dispose()
    {
        if (_enumerator != null)
        {
            try { _enumerator.UnregisterEndpointNotificationCallback(this); } catch { }
            try { _enumerator.Dispose(); } catch { }
            _enumerator = null;
        }
    }
}
