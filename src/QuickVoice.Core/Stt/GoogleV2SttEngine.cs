using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QuickVoice.Core.Audio;
using QuickVoice.Core.Models;

namespace QuickVoice.Core.Stt;

/// <summary>
/// Google Cloud Speech-to-Text V2 REST API (short / chirp_2)。
/// </summary>
public sealed class GoogleV2SttEngine : IDiagnosticSttEngine
{
    private readonly HttpClient _http;
    private readonly Func<string?> _accessTokenProvider;

    public SttProviderKind ProviderKind => SttProviderKind.GoogleV2;
    public string DisplayName => $"Google STT V2 ({ModelName})";
    public bool IsCloud => true;
    public string ProjectId { get; set; } = string.Empty;
    public string Location { get; set; } = "global";
    public string ModelName { get; set; } = "short";
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMilliseconds(3000);
    public SttCallDiagnostic? LastDiagnostic { get; private set; }

    public GoogleV2SttEngine(Func<string?> accessTokenProvider, HttpClient? httpClient = null)
    {
        _accessTokenProvider = accessTokenProvider;
        _http = httpClient ?? new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }

    public async Task<SttResult> TranscribeAsync(SttRequest request, CancellationToken ct)
    {
        LastDiagnostic = null;
        string host = Location == "global" ? "speech.googleapis.com" : $"{Location}-speech.googleapis.com";
        string endpointHostPath = $"{host}/v2/projects/{Uri.EscapeDataString(ProjectId)}/locations/{Uri.EscapeDataString(Location)}/recognizers/_:recognize";

        string? token = _accessTokenProvider();
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ProjectId))
        {
            LastDiagnostic = new SttCallDiagnostic(endpointHostPath, "pre_send", null, nameof(InvalidOperationException), 0, null, null);
            throw new InvalidOperationException("Google Cloud Speech-to-Text V2 のプロジェクト ID またはアクセストークンが未設定です。");
        }

        var sw = Stopwatch.StartNew();
        string stage = "pre_send";
        int? httpStatus = null;
        long? headersMs = null;
        long? bodyMs = null;

        try
        {
            byte[] opusBytes = OggOpusEncoder.EncodePcm16Mono16k(request.Pcm16Mono16k);
            string audioBase64 = Convert.ToBase64String(opusBytes);

            string langCode = string.Equals(request.Language, "ja", StringComparison.OrdinalIgnoreCase)
                ? "ja-JP"
                : request.Language;

            var phrases = SplitPromptToPhrases(request.PromptHint);
            object config = phrases.Count > 0
                ? new
                {
                    autoDecodingConfig = new { },
                    languageCodes = new[] { langCode },
                    model = ModelName,
                    features = new { enableAutomaticPunctuation = true },
                    adaptation = new
                    {
                        phraseSets = new[]
                        {
                            new
                            {
                                inlinePhraseSet = new
                                {
                                    phrases = phrases.Select(p => new { value = p, boost = 10 }).ToArray()
                                }
                            }
                        }
                    }
                }
                : new
                {
                    autoDecodingConfig = new { },
                    languageCodes = new[] { langCode },
                    model = ModelName,
                    features = new { enableAutomaticPunctuation = true }
                };

            var payload = new { config, content = audioBase64 };
            string url = $"https://{endpointHostPath}";

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(Timeout);

            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());

            stage = "sending";
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
            headersMs = sw.ElapsedMilliseconds;
            httpStatus = (int)resp.StatusCode;

            stage = "reading_body";
            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            bodyMs = sw.ElapsedMilliseconds;

            if (!resp.IsSuccessStatusCode)
            {
                LastDiagnostic = new SttCallDiagnostic(endpointHostPath, stage, httpStatus, nameof(HttpRequestException), sw.ElapsedMilliseconds, headersMs, bodyMs);
                throw new HttpRequestException($"Google STT V2 HTTP {(int)resp.StatusCode}: {(body.Length <= 240 ? body : body[..240])}");
            }

            stage = "parsing";
            sw.Stop();
            using var doc = JsonDocument.Parse(body);
            var sb = new StringBuilder();
            if (doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in results.EnumerateArray())
                {
                    if (r.TryGetProperty("alternatives", out var alts) && alts.ValueKind == JsonValueKind.Array && alts.GetArrayLength() > 0)
                    {
                        if (alts[0].TryGetProperty("transcript", out var tr))
                            sb.Append(tr.GetString());
                    }
                }
            }

            LastDiagnostic = new SttCallDiagnostic(endpointHostPath, "none", httpStatus, null, sw.ElapsedMilliseconds, headersMs, bodyMs);
            return new SttResult(sb.ToString().Trim(), SttProviderKind.GoogleV2, ModelName, sw.Elapsed.TotalMilliseconds, request.DurationSeconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            LastDiagnostic = new SttCallDiagnostic(endpointHostPath, stage, httpStatus, nameof(TimeoutException), sw.ElapsedMilliseconds, headersMs, bodyMs);
            throw new TimeoutException($"Google STT V2 がタイムアウトしました ({Timeout.TotalMilliseconds:F0}ms)。");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastDiagnostic ??= new SttCallDiagnostic(endpointHostPath, stage, httpStatus, ex.GetType().Name, sw.ElapsedMilliseconds, headersMs, bodyMs);
            throw;
        }
    }

    private static List<string> SplitPromptToPhrases(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return new();
        return prompt
            .Split(new[] { ',', '、', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct()
            .Take(50)
            .ToList();
    }
}
