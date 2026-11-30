using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using QuickVoice.Core.Audio;
using QuickVoice.Core.Models;

namespace QuickVoice.Core.Stt;

public sealed class WhisperServerSttEngine : ISttEngine
{
    private readonly WhisperWorkerManager _workerManager;
    private readonly HttpClient _http;
    private readonly string _modelLabel;

    public SttProviderKind ProviderKind => SttProviderKind.LocalWhisper;
    public string DisplayName => $"ローカル whisper.cpp ({_modelLabel})";
    public bool IsCloud => false;
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(25);

    public WhisperServerSttEngine(WhisperWorkerManager workerManager, HttpClient? httpClient = null)
    {
        _workerManager = workerManager;
        _http = httpClient ?? new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        _modelLabel = Path.GetFileNameWithoutExtension(workerManager.ModelPath);
    }

    public async Task<SttResult> TranscribeAsync(SttRequest request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        linkedCts.CancelAfter(Timeout);

        Uri endpoint = await _workerManager.EnsureRunningAsync(linkedCts.Token).ConfigureAwait(false);
        byte[] wavBytes = WavEncoder.EncodePcm16Mono16k(request.Pcm16Mono16k);

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(wavBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        form.Add(fileContent, "file", "audio.wav");
        form.Add(new StringContent(string.IsNullOrWhiteSpace(request.Language) ? "ja" : request.Language), "language");
        form.Add(new StringContent("0.0"), "temperature");
        form.Add(new StringContent("verbose_json"), "response_format");

        if (!string.IsNullOrWhiteSpace(request.PromptHint))
        {
            form.Add(new StringContent(request.PromptHint), "prompt");
        }

        try
        {
            using var resp = await _http.PostAsync(endpoint, form, linkedCts.Token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(linkedCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"whisper-server HTTP {(int)resp.StatusCode}: {body}");
            }

            _workerManager.Touch();
            sw.Stop();

            return ParseVerboseJson(body, sw.Elapsed.TotalMilliseconds, request.DurationSeconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _workerManager.ReleaseNow("ローカル推論タイムアウト");
            throw new TimeoutException($"ローカル whisper.cpp の認識がタイムアウトしました ({Timeout.TotalSeconds:F0}s)。");
        }
    }

    private SttResult ParseVerboseJson(string json, double elapsedMs, double audioDurationSeconds)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string text = root.TryGetProperty("text", out var textProp)
            ? (textProp.GetString() ?? string.Empty).Trim()
            : string.Empty;

        double? avgNoSpeech = null;
        double? avgLogProb = null;

        if (root.TryGetProperty("segments", out var segments) && segments.ValueKind == JsonValueKind.Array)
        {
            var noSpeechList = new List<double>();
            var logProbList = new List<double>();
            foreach (var seg in segments.EnumerateArray())
            {
                if (seg.TryGetProperty("no_speech_prob", out var nsp) && nsp.TryGetDouble(out double nspVal))
                    noSpeechList.Add(nspVal);
                if (seg.TryGetProperty("avg_logprob", out var alp) && alp.TryGetDouble(out double alpVal))
                    logProbList.Add(alpVal);
            }
            if (noSpeechList.Count > 0) avgNoSpeech = noSpeechList.Average();
            if (logProbList.Count > 0) avgLogProb = logProbList.Average();
        }

        return new SttResult(
            Text: text,
            Provider: SttProviderKind.LocalWhisper,
            ModelName: _modelLabel,
            ElapsedMs: elapsedMs,
            AudioDurationSeconds: audioDurationSeconds,
            NoSpeechProb: avgNoSpeech,
            AvgLogProb: avgLogProb);
    }
}
