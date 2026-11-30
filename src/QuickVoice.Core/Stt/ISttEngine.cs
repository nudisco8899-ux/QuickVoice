using QuickVoice.Core.Models;

namespace QuickVoice.Core.Stt;

public interface ISttEngine
{
    SttProviderKind ProviderKind { get; }
    string DisplayName { get; }
    bool IsCloud { get; }

    Task<SttResult> TranscribeAsync(SttRequest request, CancellationToken ct);
}
