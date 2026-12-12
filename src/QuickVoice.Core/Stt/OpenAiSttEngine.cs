using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using QuickVoice.Core.Audio;
using QuickVoice.Core.Models;

namespace QuickVoice.Core.Stt;

/// <summary>
/// OpenAI Audio Transcriptions API (gpt-4o-mini-transcribe / gpt-4o-transcribe / gpt-transcribe)。
/// - 送信前に Ogg/Opus 圧縮。
/// - タイムアウト厳守、リトライなし。
/// </summary>
public sealed class OpenAiSttEngine : IDiagnosticSttEngine
{
    private const string Endpoint = "https://api.openai.com/v1/audio/transcriptions";
    private const string EndpointHostPath = "api.openai.com/v1/audio/transcriptions";
    private readonly HttpClient _http;
    private readonly Func<string?> _apiKeyProvider;

    public SttProviderKind ProviderKind => SttProviderKind.OpenAi;
    public string DisplayName => $"OpenAI ({ModelName})";
    public bool IsCloud => true;
    public string ModelName { get; set; } = "gpt-4o-mini-transcribe";
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMilliseconds(3000);
    public SttCallDiagnostic? LastDiagnostic { get; private set; }

    public OpenAiSttEngine(Func<string?> apiKeyProvider, HttpClient? httpClient = null)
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
            throw new InvalidOperationException("OpenAI API キーが未設定です。");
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
            form.Add(new StringContent("json"), "response_format");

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
                throw new HttpRequestException($"OpenAI API HTTP {(int)resp.StatusCode}: {TruncateError(body)}");
            }

            stage = "parsing";
            sw.Stop();
            using var doc = JsonDocument.Parse(body);
            string text = doc.RootElement.TryGetProperty("text", out var t)
                ? (t.GetString() ?? string.Empty).Trim()
                : string.Empty;

            LastDiagnostic = new SttCallDiagnostic(EndpointHostPath, "none", httpStatus, null, sw.ElapsedMilliseconds, headersMs, bodyMs);
            return new SttResult(text, SttProviderKind.OpenAi, ModelName, sw.Elapsed.TotalMilliseconds, request.DurationSeconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            LastDiagnostic = new SttCallDiagnostic(EndpointHostPath, stage, httpStatus, nameof(TimeoutException), sw.ElapsedMilliseconds, headersMs, bodyMs);
            throw new TimeoutException($"OpenAI API がタイムアウトしました ({Timeout.TotalMilliseconds:F0}ms)。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastDiagnostic ??= new SttCallDiagnostic(EndpointHostPath, stage, httpStatus, ex.GetType().Name, sw.ElapsedMilliseconds, headersMs, bodyMs);
            throw;
        }
    }

    private static string TruncateError(string body) =>
        body.Length <= 240 ? body : body[..240] + "...";
}
