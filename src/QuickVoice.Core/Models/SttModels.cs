namespace QuickVoice.Core.Models;

public enum SttProviderKind
{
    Groq,
    OpenAi,
    Gemini,
    GoogleV2,
    LocalWhisper
}

public enum AppState
{
    Idle,
    Recording,
    Transcribing,
    Confirming,
    Commit
}

public enum DictationMode
{
    Normal,
    Translation
}

public sealed record SttRequest(
    Guid SessionId,
    byte[] Pcm16Mono16k,
    double DurationSeconds,
    string Language,
    string PromptHint
);

public sealed record SttResult(
    string Text,
    SttProviderKind Provider,
    string ModelName,
    double ElapsedMs,
    double AudioDurationSeconds,
    double? NoSpeechProb = null,
    double? AvgLogProb = null,
    bool IsFallback = false,
    string? FallbackReason = null
);

public sealed record VadAnalysisResult(
    byte[] TrimmedPcm16,
    double OriginalDurationSeconds,
    double TrimmedDurationSeconds,
    double SpeechDurationSeconds,
    int SpeechFrameCount,
    double PeakRms,
    bool HasSpeech
);

public sealed record GuardDecision(
    bool Accepted,
    string? RejectReason,
    bool ShouldFallbackToLocal = false
);
