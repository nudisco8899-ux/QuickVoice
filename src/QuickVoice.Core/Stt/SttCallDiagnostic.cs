namespace QuickVoice.Core.Stt;

/// <summary>
/// 1回のクラウドSTT呼び出しに関する診断メタデータ（本文・APIキー・音声は一切保持しない）。
/// </summary>
public sealed record SttCallDiagnostic(
    string EndpointHostPath,
    string Stage,
    int? HttpStatusCode,
    string? ExceptionType,
    long ElapsedMs,
    long? HeadersMs,
    long? BodyMs,
    string? ResponseStatus = null,
    bool? HasOutputText = null,
    int? StepsCount = null,
    string? StepTypes = null,
    string? TopLevelKeys = null
);

public interface IDiagnosticSttEngine : ISttEngine
{
    SttCallDiagnostic? LastDiagnostic { get; }
}

/// <summary>
/// HybridSttOrchestrator から上位へ通知する1変換分の診断イベント。
/// </summary>
public sealed record SttOrchestratorDiagnostic(
    string ReasonCode,
    string? FallbackReasonCode,
    SttCallDiagnostic? CloudDiagnostic
);

/// <summary>
/// 診断ログの1行フォーマット（本文・APIキー全文・音声データは一切含めない）。
/// </summary>
public static class DiagnosticLineFormatter
{
    public static string MaskApiKey(string? rawKey)
    {
        if (string.IsNullOrWhiteSpace(rawKey))
            return "none";
        string trimmed = rawKey.Trim();
        return trimmed.Length > 4 ? $"present(***{trimmed[^4..]})" : "present(***)";
    }

    public static string FormatSettingsLine(
        string eventKind,
        Models.AppSettings settings,
        string? settingsLoadStatus = null)
    {
        string model = ResolveConfiguredModel(settings);
        string mode = settings.CloudProvider == Models.SttProviderKind.Gemini
            ? (string.IsNullOrWhiteSpace(settings.GeminiTranscriptionMode) ? "verbatim" : settings.GeminiTranscriptionMode)
            : "-";
        int effectiveTimeoutMs = Math.Clamp(settings.CloudTimeoutMs, 1000, 15000);
        string statusPart = string.IsNullOrEmpty(settingsLoadStatus) ? string.Empty : $" settingsStatus={settingsLoadStatus}";

        return $"[{eventKind}]{statusPart} provider={settings.CloudProvider} model={model} mode={mode} " +
               $"timeoutMs={effectiveTimeoutMs} rawTimeoutMs={settings.CloudTimeoutMs} " +
               $"localOnly={settings.LocalOnlyMode} consent={settings.CloudConsentGranted}";
    }

    public static string FormatConversionLine(
        Models.AppSettings settings,
        string? configuredApiKey,
        string keySource,
        string settingsLoadStatus,
        SttOrchestratorDiagnostic diag)
    {
        string model = ResolveConfiguredModel(settings);
        string mode = settings.CloudProvider == Models.SttProviderKind.Gemini
            ? (string.IsNullOrWhiteSpace(settings.GeminiTranscriptionMode) ? "verbatim" : settings.GeminiTranscriptionMode)
            : "-";
        int effectiveTimeoutMs = Math.Clamp(settings.CloudTimeoutMs, 1000, 15000);
        string maskedKey = MaskApiKey(configuredApiKey);

        string reason = diag.ReasonCode;
        string? fallback = diag.FallbackReasonCode;
        if (string.Equals(settingsLoadStatus, "error", StringComparison.Ordinal)
            && diag.CloudDiagnostic == null
            && reason is "no_key" or "no_consent" or "local_only")
        {
            reason = "settings_not_loaded";
            if (fallback != null)
                fallback = "settings_not_loaded";
        }

        var c = diag.CloudDiagnostic;
        string endpoint = c?.EndpointHostPath ?? ResolveExpectedEndpointHostPath(settings, model);
        string stage = c?.Stage ?? (reason == "ok" ? "none" : "pre_send");
        string httpStatus = c?.HttpStatusCode?.ToString() ?? "-";
        string exType = string.IsNullOrWhiteSpace(c?.ExceptionType) ? "-" : c.ExceptionType;
        long elapsedMs = c?.ElapsedMs ?? 0;
        string headersMs = c?.HeadersMs?.ToString() ?? "-";
        string bodyMs = c?.BodyMs?.ToString() ?? "-";
        string fallbackText = string.IsNullOrWhiteSpace(fallback) ? "none" : fallback;

        string line =
            $"[stt] provider={settings.CloudProvider} model={model} mode={mode} " +
            $"timeoutMs={effectiveTimeoutMs} key={maskedKey} keySrc={keySource} " +
            $"endpoint={endpoint} stage={stage} http={httpStatus} ex={exType} " +
            $"elapsedMs={elapsedMs} headersMs={headersMs} bodyMs={bodyMs} " +
            $"reason={reason} fallback={fallbackText}";

        if (c != null && (c.ResponseStatus != null || c.HasOutputText != null || c.StepsCount != null || c.TopLevelKeys != null))
        {
            string respStatus = string.IsNullOrWhiteSpace(c.ResponseStatus) ? "-" : c.ResponseStatus;
            string hasOut = c.HasOutputText.HasValue ? (c.HasOutputText.Value ? "true" : "false") : "-";
            string stepsCount = c.StepsCount?.ToString() ?? "-";
            string stepTypes = string.IsNullOrWhiteSpace(c.StepTypes) ? "-" : c.StepTypes;
            string topKeys = string.IsNullOrWhiteSpace(c.TopLevelKeys) ? "-" : c.TopLevelKeys;
            line += $" respStatus={respStatus} hasOutputText={hasOut} stepsCount={stepsCount} stepTypes={stepTypes} topKeys={topKeys}";
        }

        return line;
    }

    private static string ResolveConfiguredModel(Models.AppSettings cfg) => cfg.CloudProvider switch
    {
        Models.SttProviderKind.Groq => cfg.GroqModel,
        Models.SttProviderKind.OpenAi => cfg.OpenAiModel,
        Models.SttProviderKind.Gemini => cfg.GeminiModel,
        Models.SttProviderKind.GoogleV2 => cfg.GoogleModel,
        _ => "-"
    };

    private static string ResolveExpectedEndpointHostPath(Models.AppSettings cfg, string model) => cfg.CloudProvider switch
    {
        Models.SttProviderKind.Gemini => model.Contains("transcribe", StringComparison.OrdinalIgnoreCase)
            ? "generativelanguage.googleapis.com/v1beta/interactions"
            : "generativelanguage.googleapis.com/v1/interactions",
        Models.SttProviderKind.Groq => "api.groq.com/openai/v1/audio/transcriptions",
        Models.SttProviderKind.OpenAi => "api.openai.com/v1/audio/transcriptions",
        Models.SttProviderKind.GoogleV2 => (cfg.GoogleLocation == "global" ? "speech.googleapis.com" : $"{cfg.GoogleLocation}-speech.googleapis.com")
            + $"/v2/projects/{Uri.EscapeDataString(cfg.GoogleProjectId ?? string.Empty)}/locations/{Uri.EscapeDataString(cfg.GoogleLocation ?? "global")}/recognizers/_:recognize",
        _ => "-"
    };
}
