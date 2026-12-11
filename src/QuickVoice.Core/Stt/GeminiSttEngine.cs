using System.Diagnostics;
using System.Text;
using System.Text.Json;
using QuickVoice.Core.Audio;
using QuickVoice.Core.Models;

namespace QuickVoice.Core.Stt;

/// <summary>
/// Gemini API 音声認識エンジン（Interactions API 経由）。
/// - 既定モデル: gemini-transcribe-1（v1beta/interactions、audio/wav インライン、custom_vocabulary、language_codes、store=false）。
/// - 汎用マルチモーダルモデル（gemini-3.5-flash-lite / gemini-4-hydrogen 等）が指定された場合は
///   自動的に文字起こしプロンプト付きインライン音声入力へ切り替える。
/// - タイムアウト厳守、リトライなし（失敗時は上位で即ローカルフォールバック）。
/// </summary>
public sealed class GeminiSttEngine : ISttEngine
{
    private const string InteractionsV1BetaEndpoint = "https://generativelanguage.googleapis.com/v1beta/interactions";
    private const string InteractionsV1Endpoint = "https://generativelanguage.googleapis.com/v1/interactions";

    private readonly HttpClient _http;
    private readonly Func<string?> _apiKeyProvider;

    public SttProviderKind ProviderKind => SttProviderKind.Gemini;
    public string DisplayName => string.Equals(TranscriptionMode, "smart", StringComparison.OrdinalIgnoreCase)
        ? $"Gemini ({ModelName}, smart)"
        : $"Gemini ({ModelName})";
    public bool IsCloud => true;
    public string ModelName { get; set; } = "gemini-transcribe-1";
    /// <summary>transcribe モデル専用: null または "verbatim"（既定）/ "smart"</summary>
    public string? TranscriptionMode { get; set; }
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMilliseconds(3500);
    public int? LastInputTokens { get; private set; }
    public int? LastOutputTokens { get; private set; }

    public GeminiSttEngine(Func<string?> apiKeyProvider, HttpClient? httpClient = null)
    {
        _apiKeyProvider = apiKeyProvider;
        _http = httpClient ?? new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }

    public async Task<SttResult> TranscribeAsync(SttRequest request, CancellationToken ct)
    {
        string? apiKey = _apiKeyProvider();
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Gemini API キーが未設定です。");

        var sw = Stopwatch.StartNew();
        byte[] wavBytes = WavEncoder.EncodePcm16Mono16k(request.Pcm16Mono16k);
        string audioBase64 = Convert.ToBase64String(wavBytes);

        string model = string.IsNullOrWhiteSpace(ModelName) ? "gemini-transcribe-1" : ModelName.Trim();
        bool isTranscribeModel = model.Contains("transcribe", StringComparison.OrdinalIgnoreCase);
        string endpoint = isTranscribeModel ? InteractionsV1BetaEndpoint : InteractionsV1Endpoint;

        string bcp47 = NormalizeBcp47(request.Language);
        var vocab = SplitVocabulary(request.PromptHint);

        object payload = isTranscribeModel
            ? BuildTranscribePayload(model, audioBase64, bcp47, vocab, TranscriptionMode)
            : BuildMultimodalPromptPayload(model, audioBase64, bcp47, request.PromptHint);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(Timeout);

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        req.Headers.Add("x-goog-api-key", apiKey.Trim());

        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"Gemini API HTTP {(int)resp.StatusCode}: {TruncateError(body)}");
            }

            sw.Stop();
            var (text, inTok, outTok) = ExtractInteractionOutputAndUsage(body);
            LastInputTokens = inTok;
            LastOutputTokens = outTok;
            return new SttResult(text, SttProviderKind.Gemini, model, sw.Elapsed.TotalMilliseconds, request.DurationSeconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Gemini API がタイムアウトしました ({Timeout.TotalMilliseconds:F0}ms)。");
        }
    }

    private static object BuildTranscribePayload(string model, string audioBase64, string bcp47, List<string> vocab, string? transcriptionMode)
    {
        var transcriptionConfig = new Dictionary<string, object>
        {
            ["language_codes"] = new[] { bcp47 }
        };
        if (vocab.Count > 0)
        {
            transcriptionConfig["custom_vocabulary"] = vocab;
        }
        if (string.Equals(transcriptionMode, "smart", StringComparison.OrdinalIgnoreCase))
        {
            transcriptionConfig["mode"] = "smart";
        }

        return new
        {
            model,
            store = false,
            input = new object[]
            {
                new
                {
                    type = "audio",
                    data = audioBase64,
                    mime_type = "audio/wav"
                }
            },
            generation_config = new
            {
                transcription_config = transcriptionConfig
            }
        };
    }

    private static object BuildMultimodalPromptPayload(string model, string audioBase64, string bcp47, string? promptHint)
    {
        string instruction = $"この音声（言語: {bcp47}）をそのまま正確に文字起こししてください。文字起こし本文のみを出力し、説明や前置きや引用符は一切付けないでください。無音または発話がない場合は空文字のみを返してください。";
        if (!string.IsNullOrWhiteSpace(promptHint))
        {
            instruction += $"\n固有名詞・用語ヒント: {promptHint}";
        }

        return new
        {
            model,
            store = false,
            input = new object[]
            {
                new { type = "text", text = instruction },
                new
                {
                    type = "audio",
                    data = audioBase64,
                    mime_type = "audio/wav"
                }
            },
            generation_config = new
            {
                temperature = 0.0
            }
        };
    }

    internal static (string Text, int? InputTokens, int? OutputTokens) ExtractInteractionOutputAndUsage(string json)
    {
        string text = ExtractInteractionOutputText(json);
        int? inTok = null;
        int? outTok = null;

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (usage.TryGetProperty("total_input_tokens", out var pt) && pt.TryGetInt32(out int ptVal))
                inTok = ptVal;
            if (usage.TryGetProperty("total_output_tokens", out var ct) && ct.TryGetInt32(out int ctVal))
                outTok = ctVal;
        }

        return (text, inTok, outTok);
    }

    internal static string ExtractInteractionOutputText(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("output_text", out var directText) && directText.ValueKind == JsonValueKind.String)
        {
            return (directText.GetString() ?? string.Empty).Trim();
        }

        var sb = new StringBuilder();

        // Interactions API v1/v1beta steps スキーマ: steps[].type == "model_output" -> content[].text
        if (root.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
        {
            foreach (var step in steps.EnumerateArray())
            {
                if (step.TryGetProperty("type", out var st) && !string.Equals(st.GetString(), "model_output", StringComparison.OrdinalIgnoreCase))
                    continue;

                AppendContentTexts(step, sb);
            }
            if (sb.Length > 0)
                return sb.ToString().Trim();
        }

        // フォールバック: outputs[] 配列形式
        if (root.TryGetProperty("outputs", out var outputs) && outputs.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in outputs.EnumerateArray())
            {
                if (item.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    sb.Append(t.GetString());
                else
                    AppendContentTexts(item, sb);
            }
        }

        return sb.ToString().Trim();
    }

    private static void AppendContentTexts(JsonElement container, StringBuilder sb)
    {
        if (!container.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return;

        foreach (var part in content.EnumerateArray())
        {
            if (part.TryGetProperty("type", out var pt) && !string.Equals(pt.GetString(), "text", StringComparison.OrdinalIgnoreCase))
                continue;
            if (part.TryGetProperty("text", out var txt) && txt.ValueKind == JsonValueKind.String)
                sb.Append(txt.GetString());
        }
    }

    private static string NormalizeBcp47(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return "ja-JP";
        string trimmed = language.Trim();
        return trimmed.Equals("ja", StringComparison.OrdinalIgnoreCase) ? "ja-JP" : trimmed;
    }

    private static List<string> SplitVocabulary(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return new();
        return prompt
            .Split(new[] { ',', '、', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct()
            .Take(1000)
            .ToList();
    }

    private static string TruncateError(string body) =>
        body.Length <= 240 ? body : body[..240] + "...";
}
