using System.Text.RegularExpressions;

namespace QuickVoice.Core.Services;

/// <summary>
/// §3.5 後処理パイプライン: Transcript → [Processor...] → FinalText
/// </summary>
public interface ITranscriptProcessor
{
    string Name { get; }
    Task<string> ProcessAsync(string text, CancellationToken ct);
}

public sealed class TranscriptPipeline
{
    private readonly List<ITranscriptProcessor> _processors = new();

    public TranscriptPipeline Add(ITranscriptProcessor processor)
    {
        _processors.Add(processor);
        return this;
    }

    public async Task<string> RunAsync(string transcript, CancellationToken ct)
    {
        string current = transcript ?? string.Empty;
        foreach (var processor in _processors)
        {
            ct.ThrowIfCancellationRequested();
            current = await processor.ProcessAsync(current, ct).ConfigureAwait(false);
        }
        return current;
    }
}

/// <summary>
/// ローカルのルールベース整形（前後空白除去、フィラー除去 ON/OFF、連続空白の正規化）。
/// </summary>
public sealed class LocalRuleTextProcessor : ITranscriptProcessor
{
    private static readonly Regex LeadingFillerRegex = new(
        @"^(?:えーっと|えーと|えっと|えー+|あのー+|あの|うーんと|うーん|まあ|そのー)[、,\s]*",
        RegexOptions.Compiled);

    private static readonly Regex MidFillerRegex = new(
        @"(?<=[、。,\s])(?:えーっと|えーと|えー+|あのー+|うーんと)[、,\s]+",
        RegexOptions.Compiled);

    private static readonly Regex MultiSpaceRegex = new(@"[ \t]{2,}", RegexOptions.Compiled);

    public string Name => "LocalRuleTextProcessor";
    public bool Enabled { get; set; } = true;
    public bool RemoveFillers { get; set; } = true;

    public Task<string> ProcessAsync(string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Task.FromResult(string.Empty);

        string s = text.Trim();
        if (!Enabled)
            return Task.FromResult(s);

        if (RemoveFillers)
        {
            // フィラー除去後に空文字になってしまう極短文は原文を維持する
            string candidate = LeadingFillerRegex.Replace(s, string.Empty);
            candidate = MidFillerRegex.Replace(candidate, string.Empty);
            candidate = candidate.Trim();
            if (!string.IsNullOrWhiteSpace(candidate))
                s = candidate;
        }

        s = MultiSpaceRegex.Replace(s, " ").Trim();
        return Task.FromResult(s);
    }
}
