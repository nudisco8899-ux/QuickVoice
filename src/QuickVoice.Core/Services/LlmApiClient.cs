using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QuickVoice.Core.Models;

namespace QuickVoice.Core.Services;

internal readonly record struct ResolvedLlmEndpoint(
    SttProviderKind Provider,
    string ApiKey,
    string ModelName,
    string EndpointUrl
);

internal readonly record struct LlmCallResponse(
    bool IsSuccess,
    int StatusCode,
    string Text,
    int PromptTokens,
    int CompletionTokens,
    string? FinishReason
);

/// <summary>
/// LLM 整形・翻訳で共通利用する内部 HTTP クライアント補助。
/// プロバイダー解決・リクエスト構築・応答パースを担当し、プロンプト・トークン上限・検証は呼び出し側で保持する。
/// </summary>
internal static class LlmApiClient
{
    public const string GroqChatEndpoint = "https://api.groq.com/openai/v1/chat/completions";
    public const string OpenAiChatEndpoint = "https://api.openai.com/v1/chat/completions";
    public const string GeminiInteractionsEndpoint = "https://generativelanguage.googleapis.com/v1/interactions";

    public static ResolvedLlmEndpoint? ResolveProviderAndKey(
        SttProviderKind preferredProvider,
        Func<SttProviderKind, string?> apiKeyProvider,
        string groqModel,
        string openAiModel,
        string geminiModel)
    {
        SttProviderKind[] order = preferredProvider switch
        {
            SttProviderKind.Gemini => new[] { SttProviderKind.Gemini, SttProviderKind.Groq, SttProviderKind.OpenAi },
            SttProviderKind.OpenAi => new[] { SttProviderKind.OpenAi, SttProviderKind.Groq, SttProviderKind.Gemini },
            _ => new[] { SttProviderKind.Groq, SttProviderKind.Gemini, SttProviderKind.OpenAi }
        };

        foreach (var p in order)
        {
            string? key = apiKeyProvider(p);
            if (string.IsNullOrWhiteSpace(key)) continue;

            return p switch
            {
                SttProviderKind.Gemini => new ResolvedLlmEndpoint(
                    p,
                    key,
                    string.IsNullOrWhiteSpace(geminiModel) ? "gemini-3.5-flash-lite" : geminiModel.Trim(),
                    GeminiInteractionsEndpoint),
                SttProviderKind.OpenAi => new ResolvedLlmEndpoint(
                    p,
                    key,
                    string.IsNullOrWhiteSpace(openAiModel) ? "gpt-4o-mini" : openAiModel.Trim(),
                    OpenAiChatEndpoint),
                _ => new ResolvedLlmEndpoint(
                    p,
                    key,
                    string.IsNullOrWhiteSpace(groqModel) ? "openai/gpt-oss-20b" : groqModel.Trim(),
                    GroqChatEndpoint)
            };
        }

        return null;
    }

    public static object BuildPayload(
        SttProviderKind provider,
        string modelName,
        string systemPrompt,
        string userInput,
        int maxTokens,
        int gptOssMaxCompletionTokens)
    {
        if (provider == SttProviderKind.Gemini)
        {
            return new
            {
                model = modelName,
                system_instruction = systemPrompt,
                input = userInput,
                store = false,
                generation_config = new
                {
                    temperature = 0.0,
                    max_output_tokens = maxTokens
                }
            };
        }

        var messages = new[]
        {
            new { role = "system", content = systemPrompt },
            new { role = "user", content = userInput }
        };

        if (provider == SttProviderKind.OpenAi)
        {
            return new
            {
                model = modelName,
                messages,
                temperature = 0.0,
                max_tokens = maxTokens,
                store = false
            };
        }

        if (modelName.Contains("gpt-oss", StringComparison.OrdinalIgnoreCase))
        {
            return new
            {
                model = modelName,
                messages,
                temperature = 0.0,
                max_completion_tokens = gptOssMaxCompletionTokens,
                reasoning_effort = "low"
            };
        }

        return new
        {
            model = modelName,
            messages,
            temperature = 0.0,
            max_tokens = maxTokens
        };
    }

    public static async Task<LlmCallResponse> SendAsync(
        HttpClient http,
        ResolvedLlmEndpoint resolved,
        object payload,
        int fallbackInputChars,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, resolved.EndpointUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };

        if (resolved.Provider == SttProviderKind.Gemini)
            req.Headers.Add("x-goog-api-key", resolved.ApiKey.Trim());
        else
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", resolved.ApiKey.Trim());

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return new LlmCallResponse(false, (int)resp.StatusCode, string.Empty, 0, 0, null);
        }

        return resolved.Provider == SttProviderKind.Gemini
            ? ParseGeminiInteraction(body, fallbackInputChars)
            : ParseChatCompletion(body, fallbackInputChars);
    }

    private static LlmCallResponse ParseGeminiInteraction(string json, int fallbackInputChars)
    {
        string content = Stt.GeminiSttEngine.ExtractInteractionOutputText(json);
        int promptTokens = Math.Max(60, fallbackInputChars);
        int completionTokens = Math.Max(16, content.Length);
        string? finishReason = null;

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (root.TryGetProperty("status", out var statusEl) && statusEl.ValueKind == JsonValueKind.String)
        {
            string? status = statusEl.GetString();
            if (string.Equals(status, "incomplete", StringComparison.OrdinalIgnoreCase))
                finishReason = "length";
        }

        if (finishReason == null && root.TryGetProperty("finish_reason", out var frEl) && frEl.ValueKind == JsonValueKind.String)
        {
            finishReason = frEl.GetString();
        }

        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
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

        return new LlmCallResponse(true, 200, content, promptTokens, completionTokens, finishReason);
    }

    private static LlmCallResponse ParseChatCompletion(string json, int fallbackInputChars)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        string content = string.Empty;
        string? finishReason = null;
        if (root.TryGetProperty("choices", out var choices)
            && choices.ValueKind == JsonValueKind.Array
            && choices.GetArrayLength() > 0)
        {
            var first = choices[0];
            if (first.TryGetProperty("finish_reason", out var frEl) && frEl.ValueKind == JsonValueKind.String)
                finishReason = frEl.GetString();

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

        return new LlmCallResponse(true, 200, content, promptTokens, completionTokens, finishReason);
    }
}
