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
public sealed class OpenAiSttEngine : ISttEngine
{
    private const string Endpoint = "https://api.openai.com/v1/audio/transcriptions";
    private readonly HttpClient _http;
    private readonly Func<string?> _apiKeyProvider;

    public SttProviderKind ProviderKind => SttProviderKind.OpenAi;
    public string DisplayName => $"OpenAI ({ModelName})";
    public bool IsCloud => true;
    public string ModelName { get; set; } = "gpt-4o-mini-transcribe";
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMilliseconds(3000);

    public OpenAiSttEngine(Func<string?> apiKeyProvider, HttpClient? httpClient = null)
    {
        _apiKeyProvider = apiKeyProvider;
        _http = httpClient ?? new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }

    public async Task<SttResult> TranscribeAsync(SttRequest request, CancellationToken ct)
    {
        string? apiKey = _apiKeyProvider();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("OpenAI API キーが未設定です。");

        var sw = Stopwatch.StartNew();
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

        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"OpenAI API HTTP {(int)resp.StatusCode}: {TruncateError(body)}");
            }

            sw.Stop();
            using var doc = JsonDocument.Parse(body);
            string text = doc.RootElement.TryGetProperty("text", out var t)
                ? (t.GetString() ?? string.Empty).Trim()
                : string.Empty;

            return new SttResult(text, SttProviderKind.OpenAi, ModelName, sw.Elapsed.TotalMilliseconds, request.DurationSeconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"OpenAI API がタイムアウトしました ({Timeout.TotalMilliseconds:F0}ms)。");
        }
    }

    private static string TruncateError(string body) =>
        body.Length <= 240 ? body : body[..240] + "...";
}
