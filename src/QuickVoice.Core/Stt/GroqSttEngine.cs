using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using QuickVoice.Core.Audio;
using QuickVoice.Core.Models;

namespace QuickVoice.Core.Stt;

/// <summary>
/// Groq Audio Transcriptions API (whisper-large-v3-turbo)。
/// - 送信前に Ogg/Opus 圧縮。
/// - タイムアウト厳守（初期値 3 秒）、リトライなし（失敗時は上位で即ローカルフォールバック）。
/// </summary>
public sealed class GroqSttEngine : IDiagnosticSttEngine
{
    private const string Endpoint = "https://api.groq.com/openai/v1/audio/transcriptions";
    private const string EndpointHostPath = "api.groq.com/openai/v1/audio/transcriptions";
    private readonly HttpClient _http;
    private readonly Func<string?> _apiKeyProvider;

    public SttProviderKind ProviderKind => SttProviderKind.Groq;
    public string DisplayName => $"Groq ({ModelName})";
    public bool IsCloud => true;
    public string ModelName { get; set; } = "whisper-large-v3-turbo";
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMilliseconds(3000);
    public SttCallDiagnostic? LastDiagnostic { get; private set; }

    public GroqSttEngine(Func<string?> apiKeyProvider, HttpClient? httpClient = null)
    {
        _apiKeyProvider = apiKeyProvider;
        _http = httpClient ?? new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }

    public async Task<SttResult> TranscribeAsync(SttRequest request, CancellationToken ct)
    {
        LastDiagnostic = null;
        string? apiKey = _apiKeyProvider();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            LastDiagnostic = new SttCallDiagnostic(EndpointHostPath, "pre_send", null, nameof(InvalidOperationException), 0, null, null);
            throw new InvalidOperationException("Groq API キーが未設定です。");
        }

        var sw = Stopwatch.StartNew();
        string stage = "pre_send";
        int? httpStatus = null;
        long? headersMs = null;
        long? bodyMs = null;

        try
        {
            byte[] opusBytes = OggOpusEncoder.EncodePcm16Mono16k(request.Pcm16Mono16k);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(Timeout);

            using var form = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(opusBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/ogg");
            form.Add(fileContent, "file", "audio.ogg");
            form.Add(new StringContent(ModelName), "model");
            form.Add(new StringContent(string.IsNullOrWhiteSpace(request.Language) ? "ja" : request.Language), "language");
            form.Add(new StringContent("0"), "temperature");
            form.Add(new StringContent("verbose_json"), "response_format");

            if (!string.IsNullOrWhiteSpace(request.PromptHint))
            {
                form.Add(new StringContent(request.PromptHint), "prompt");
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = form };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            stage = "sending";
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            headersMs = sw.ElapsedMilliseconds;
            httpStatus = (int)resp.StatusCode;

            stage = "reading_body";
            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            bodyMs = sw.ElapsedMilliseconds;

            if (!resp.IsSuccessStatusCode)
            {
                LastDiagnostic = new SttCallDiagnostic(EndpointHostPath, stage, httpStatus, nameof(HttpRequestException), sw.ElapsedMilliseconds, headersMs, bodyMs);
                throw new HttpRequestException($"Groq API HTTP {(int)resp.StatusCode}: {TruncateError(body)}");
            }

            stage = "parsing";
            sw.Stop();
            var result = ParseResponse(body, sw.Elapsed.TotalMilliseconds, request.DurationSeconds);
            LastDiagnostic = new SttCallDiagnostic(EndpointHostPath, "none", httpStatus, null, sw.ElapsedMilliseconds, headersMs, bodyMs);
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            LastDiagnostic = new SttCallDiagnostic(EndpointHostPath, stage, httpStatus, nameof(TimeoutException), sw.ElapsedMilliseconds, headersMs, bodyMs);
            throw new TimeoutException($"Groq API がタイムアウトしました ({Timeout.TotalMilliseconds:F0}ms)。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastDiagnostic ??= new SttCallDiagnostic(EndpointHostPath, stage, httpStatus, ex.GetType().Name, sw.ElapsedMilliseconds, headersMs, bodyMs);
            throw;
        }
    }

    private SttResult ParseResponse(string json, double elapsedMs, double audioDurationSeconds)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string text = root.TryGetProperty("text", out var t) ? (t.GetString() ?? string.Empty).Trim() : string.Empty;

        double? noSpeech = null;
        double? avgLogProb = null;
        if (root.TryGetProperty("segments", out var segs) && segs.ValueKind == JsonValueKind.Array)
        {
            var nspList = new List<double>();
            var lpList = new List<double>();
            foreach (var seg in segs.EnumerateArray())
            {
                if (seg.TryGetProperty("no_speech_prob", out var n) && n.TryGetDouble(out double nv))
                    nspList.Add(nv);
                if (seg.TryGetProperty("avg_logprob", out var l) && l.TryGetDouble(out double lv))
                    lpList.Add(lv);
            }
            if (nspList.Count > 0) noSpeech = nspList.Average();
            if (lpList.Count > 0) avgLogProb = lpList.Average();
        }

        return new SttResult(text, SttProviderKind.Groq, ModelName, elapsedMs, audioDurationSeconds, noSpeech, avgLogProb);
    }

    private static string TruncateError(string body) =>
        body.Length <= 240 ? body : body[..240] + "...";
}
