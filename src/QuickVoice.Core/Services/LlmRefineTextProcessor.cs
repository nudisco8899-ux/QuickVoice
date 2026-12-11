using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QuickVoice.Core.Models;

namespace QuickVoice.Core.Services;

public sealed record LlmRefineOutcome(
    string FinalText,
    bool Refined,
    string? SkipOrRejectReason
);

/// <summary>
/// 低コスト小型 LLM による軽量整文プロセッサ（Groq / OpenAI 対応）。
/// - 整文範囲: 読み上げた文の中の「文脈から外れた変換（同音異義語など）」「最小限の句読点」「明白な言い直し」のみ。
/// - 言い回し・内容・語順の変更は行わない。入力先アプリの前後の文章は読まない。
/// - 予算ガードと連動し、月間予算の上限に近づいた（既定 80%）場合は整文だけ自動スキップする。
/// - 過剰な書き換え・数字/URL改変・タイムアウト・エラー時は原文をそのまま採用する。
/// </summary>
public sealed class LlmRefineTextProcessor : ITranscriptProcessor
{
    private const string GroqChatEndpoint = "https://api.groq.com/openai/v1/chat/completions";
    private const string OpenAiChatEndpoint = "https://api.openai.com/v1/chat/completions";
    private const string GeminiInteractionsEndpoint = "https://generativelanguage.googleapis.com/v1/interactions";

    private const string SystemPrompt =
        "あなたは日本語音声認識テキストの最小限の校正器です。\n" +
        "修正してよい範囲は、与えられた発話文の内部における以下の3点のみです:\n" +
        "1. 文脈から明らかに外れた同音異義語や誤変換を、文脈に合う正しい表記に直す\n" +
        "2. 読みやすさのための最小限の句読点（、。）の補完\n" +
        "3. 明白な言い直しや不自然な重複の整理\n\n" +
        "厳守事項:\n" +
        "- 言い回し、内容、文体（敬語/常体）、語順は変更しないこと\n" +
        "- 要約、補足、説明、前置き、引用符の追加は一切しないこと\n" +
        "- 数字・URL・英数字記号は変更しないこと\n" +
        "- 修正不要な場合は入力テキストをそのまま出力すること\n" +
        "- 出力は整文後の本文テキストのみを返すこと";

    private static readonly Regex DigitsRegex = new(@"\d+", RegexOptions.Compiled);
    private static readonly Regex UrlRegex = new(@"https?://[^\s、。]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex PunctSpaceRegex = new(@"[\s、。，．・,.\?!！？「」『』""'’”]", RegexOptions.Compiled);

    private static readonly string[] MetaPrefixIndicators =
    {
        "修正後:", "修正後：", "校正後:", "校正後：", "出力:", "出力：",
        "承知しました", "以下の通り", "以下が修正", "申し訳ありません", "すみませんが"
    };

    private readonly HttpClient _http;
    private readonly BudgetGuard _budgetGuard;
    private readonly Func<SttProviderKind, string?> _apiKeyProvider;

    public string Name => "LlmRefineTextProcessor";
    public bool Enabled { get; set; } = true;
    public bool LocalOnlyMode { get; set; }
    public bool CloudConsentGranted { get; set; }
    public SttProviderKind PreferredProvider { get; set; } = SttProviderKind.Groq;
    public string GroqModel { get; set; } = "openai/gpt-oss-20b";
    public string OpenAiModel { get; set; } = "gpt-4o-mini";
    public string GeminiModel { get; set; } = "gemini-3.5-flash-lite";
    public double BudgetCutoffRatio { get; set; } = 0.80;
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMilliseconds(2500);
    public string UserDictionary { get; set; } = string.Empty;

    public LlmRefineOutcome? LastOutcome { get; private set; }

    public LlmRefineTextProcessor(
        BudgetGuard budgetGuard,
        Func<SttProviderKind, string?> apiKeyProvider,
        HttpClient? httpClient = null)
    {
        _budgetGuard = budgetGuard;
        _apiKeyProvider = apiKeyProvider;
        _http = httpClient ?? new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
    }

    public async Task<string> ProcessAsync(string text, CancellationToken ct)
    {
        var outcome = await RefineWithOutcomeAsync(text, ct).ConfigureAwait(false);
        LastOutcome = outcome;
        return outcome.FinalText;
    }

    public async Task<LlmRefineOutcome> RefineWithOutcomeAsync(string text, CancellationToken ct)
    {
        string original = (text ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(original))
            return new LlmRefineOutcome(original, false, "空テキスト");

        if (!Enabled)
            return new LlmRefineOutcome(original, false, "LLM整文OFF");

        if (LocalOnlyMode || !CloudConsentGranted)
            return new LlmRefineOutcome(original, false, "ローカル専用または外部送信未同意");

        if (original.Length <= 2)
            return new LlmRefineOutcome(original, false, "極短文のため整文不要");

        if (!_budgetGuard.CanUseLlmRefine(BudgetCutoffRatio))
            return new LlmRefineOutcome(original, false, $"予算上限の {BudgetCutoffRatio:P0} に達したため整文を自動停止");

        var resolved = ResolveProviderAndKey();
        if (resolved == null)
            return new LlmRefineOutcome(original, false, "LLM用APIキー未設定");

        var (provider, apiKey, modelName, endpoint) = resolved.Value;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(Timeout);

            string sysPrompt = string.IsNullOrWhiteSpace(UserDictionary)
                ? SystemPrompt
                : $"{SystemPrompt}\n\n固有名詞・技術用語の表記参考: {UserDictionary}";

            var messages = new[]
            {
                new { role = "system", content = sysPrompt },
                new { role = "user", content = original }
            };

            object payload;
            if (provider == SttProviderKind.Gemini)
            {
                payload = new
                {
                    model = modelName,
                    system_instruction = sysPrompt,
                    input = original,
                    store = false,
                    generation_config = new
                    {
                        temperature = 0.0,
                        max_output_tokens = Math.Clamp(original.Length * 3 + 64, 96, 512)
                    }
                };
            }
            else if (provider == SttProviderKind.OpenAi)
            {
                payload = new
                {
                    model = modelName,
                    messages,
                    temperature = 0.0,
                    max_tokens = Math.Clamp(original.Length * 3 + 64, 96, 512),
                    store = false
                };
            }
            else if (modelName.Contains("gpt-oss", StringComparison.OrdinalIgnoreCase))
            {
                payload = new
                {
                    model = modelName,
                    messages,
                    temperature = 0.0,
                    max_completion_tokens = Math.Clamp(original.Length * 3 + 128, 128, 512),
                    reasoning_effort = "low"
                };
            }
            else
            {
                payload = new
                {
                    model = modelName,
                    messages,
                    temperature = 0.0,
                    max_tokens = Math.Clamp(original.Length * 3 + 64, 96, 512)
                };
            }

            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
            };
            if (provider == SttProviderKind.Gemini)
                req.Headers.Add("x-goog-api-key", apiKey.Trim());
            else
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseContentRead, timeoutCts.Token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new LlmRefineOutcome(original, false, $"LLM HTTP {(int)resp.StatusCode}");
            }

            var (candidate, promptTokens, completionTokens) = provider == SttProviderKind.Gemini
                ? ParseGeminiInteraction(body, sysPrompt.Length + original.Length)
                : ParseChatCompletion(body, sysPrompt.Length + original.Length);
            _budgetGuard.RecordLlmCall(provider, modelName, promptTokens, completionTokens);

            var (accepted, normalizedCandidate, rejectReason) = ValidateCandidate(original, candidate);
            if (!accepted)
            {
                return new LlmRefineOutcome(original, false, $"安全ガードで棄却: {rejectReason}");
            }

            bool changed = !string.Equals(original, normalizedCandidate, StringComparison.Ordinal);
            return new LlmRefineOutcome(normalizedCandidate, changed, changed ? null : "変更なし");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // ユーザーキャンセルは伝播
        }
        catch (OperationCanceledException)
        {
            return new LlmRefineOutcome(original, false, $"LLMタイムアウト ({Timeout.TotalMilliseconds:F0}ms)");
        }
        catch (Exception ex)
        {
            return new LlmRefineOutcome(original, false, $"LLMエラー: {ex.Message}");
        }
    }

    private (SttProviderKind Provider, string ApiKey, string Model, string Endpoint)? ResolveProviderAndKey()
    {
        // 現在のクラウドプロバイダーのキーを優先し、非LLMプロバイダー時は Groq → Gemini → OpenAI の順で探す
        SttProviderKind[] order = PreferredProvider switch
        {
            SttProviderKind.Gemini => new[] { SttProviderKind.Gemini, SttProviderKind.Groq, SttProviderKind.OpenAi },
            SttProviderKind.OpenAi => new[] { SttProviderKind.OpenAi, SttProviderKind.Groq, SttProviderKind.Gemini },
            _ => new[] { SttProviderKind.Groq, SttProviderKind.Gemini, SttProviderKind.OpenAi }
        };

        foreach (var p in order)
        {
            string? key = _apiKeyProvider(p);
            if (string.IsNullOrWhiteSpace(key)) continue;

            return p switch
            {
                SttProviderKind.Gemini => (p, key, string.IsNullOrWhiteSpace(GeminiModel) ? "gemini-3.5-flash-lite" : GeminiModel.Trim(), GeminiInteractionsEndpoint),
                SttProviderKind.OpenAi => (p, key, string.IsNullOrWhiteSpace(OpenAiModel) ? "gpt-4o-mini" : OpenAiModel.Trim(), OpenAiChatEndpoint),
                _ => (p, key, string.IsNullOrWhiteSpace(GroqModel) ? "openai/gpt-oss-20b" : GroqModel.Trim(), GroqChatEndpoint)
            };
        }

        return null;
    }

    private static (string Text, int PromptTokens, int CompletionTokens) ParseGeminiInteraction(string json, int fallbackInputChars)
    {
        string content = Stt.GeminiSttEngine.ExtractInteractionOutputText(json);
        int promptTokens = Math.Max(60, fallbackInputChars);
        int completionTokens = Math.Max(16, content.Length);

        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (usage.TryGetProperty("total_input_tokens", out var pt) && pt.TryGetInt32(out int ptVal))
                promptTokens = ptVal;
            int outTotal = 0;
            if (usage.TryGetProperty("total_output_tokens", out var ct) && ct.TryGetInt32(out int ctVal))
                outTotal += ctVal;
            if (usage.TryGetProperty("total_thought_tokens", out var tt) && tt.TryGetInt32(out int ttVal))
                outTotal += ttVal;
            if (outTotal > 0)
                completionTokens = outTotal;
        }

        return (content, promptTokens, completionTokens);
    }

    private static (string Text, int PromptTokens, int CompletionTokens) ParseChatCompletion(string json, int fallbackInputChars)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string content = string.Empty;
        if (root.TryGetProperty("choices", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("message", out var msg)
                && msg.TryGetProperty("content", out var c))
            {
                content = (c.GetString() ?? string.Empty).Trim();
            }
        }

        int promptTokens = Math.Max(60, fallbackInputChars);
        int completionTokens = Math.Max(16, content.Length);
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (usage.TryGetProperty("prompt_tokens", out var pt) && pt.TryGetInt32(out int ptVal))
                promptTokens = ptVal;
            if (usage.TryGetProperty("completion_tokens", out var ct) && ct.TryGetInt32(out int ctVal))
                completionTokens = ctVal;
        }

        return (content, promptTokens, completionTokens);
    }

    /// <summary>
    /// 過剰な書き換え・数字/URL改変・AIメタ発話の混入を防ぐ保護ガード。
    /// 違反時は false を返し、原文を採用する。
    /// </summary>
    public static (bool Accepted, string NormalizedCandidate, string? RejectReason) ValidateCandidate(string original, string? rawCandidate)
    {
        if (string.IsNullOrWhiteSpace(rawCandidate))
            return (false, original, "空応答");

        string candidate = rawCandidate.Trim();

        // モデルが全体を引用符だけで囲った場合は剥がす（原文に無い場合のみ）
        if (candidate.Length >= 2)
        {
            bool wrappedQuotes = (candidate.StartsWith('「') && candidate.EndsWith('」') && !original.StartsWith('「'))
                              || (candidate.StartsWith('"') && candidate.EndsWith('"') && !original.StartsWith('"'));
            if (wrappedQuotes)
                candidate = candidate[1..^1].Trim();
        }

        if (string.IsNullOrWhiteSpace(candidate))
            return (false, original, "整形後空文字");

        // 改行の勝手な増殖を禁止（原文が単一行なのに複数行になった場合は棄却）
        if (!original.Contains('\n') && (candidate.Contains('\n') || candidate.Contains('\r')))
            return (false, original, "不要な改行が追加されました");

        // AIのメタ説明・前置き混入チェック
        foreach (string indicator in MetaPrefixIndicators)
        {
            if (candidate.Contains(indicator, StringComparison.Ordinal) && !original.Contains(indicator, StringComparison.Ordinal))
                return (false, original, "AI説明文が混入しました");
        }

        // 数字トークンの保護（すべての数字列が保持されていること）
        var origDigits = DigitsRegex.Matches(original).Select(m => m.Value).ToList();
        if (origDigits.Count > 0)
        {
            var candDigits = DigitsRegex.Matches(candidate).Select(m => m.Value).ToList();
            if (!origDigits.SequenceEqual(candDigits))
                return (false, original, "数字が変更されました");
        }

        // URL の保護
        var origUrls = UrlRegex.Matches(original).Select(m => m.Value).ToList();
        if (origUrls.Count > 0)
        {
            var candUrls = UrlRegex.Matches(candidate).Select(m => m.Value).ToList();
            if (!origUrls.SequenceEqual(candUrls, StringComparer.OrdinalIgnoreCase))
                return (false, original, "URLが変更されました");
        }

        // 文字数変化の過剰書き換えガード（句読点・空白を除いた実質文字数で比較）
        string origCore = PunctSpaceRegex.Replace(original, string.Empty);
        string candCore = PunctSpaceRegex.Replace(candidate, string.Empty);
        if (origCore.Length > 0)
        {
            if (origCore.Length <= 6)
            {
                if (Math.Abs(candCore.Length - origCore.Length) > 4)
                    return (false, original, "短文の文字数変化が大きすぎます");
            }
            else
            {
                double ratio = (double)candCore.Length / origCore.Length;
                if (ratio < 0.55 || ratio > 1.45)
                    return (false, original, $"過剰な書き換えを検出 (文字数比 {ratio:F2})");
            }
        }

        return (true, candidate, null);
    }
}
