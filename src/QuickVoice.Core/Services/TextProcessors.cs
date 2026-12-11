using System.Linq;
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

    // 日本語文字同士・日本語と数字の間の不要な半角スペースを除去（英単語間スペースは維持）
    private static readonly Regex JaJaSpaceRegex = new(
        @"(?<=[\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}ー々、。]) +(?=[\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}ー々0-9、。])",
        RegexOptions.Compiled);

    private static readonly Regex DigitJaSpaceRegex = new(
        @"(?<=[0-9]) +(?=[\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}ー々])",
        RegexOptions.Compiled);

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
        s = JaJaSpaceRegex.Replace(s, string.Empty);
        s = DigitJaSpaceRegex.Replace(s, string.Empty);
        return Task.FromResult(s);
    }
}

/// <summary>
/// 確定テキストの誤変換置換。語彙ヒント(prompt)を渡しても直らない固有名詞・技術用語を、
/// 既知のパターンで後段から直す。書式は 1 行 1 件の `誤り=&gt;正しい`（`;` 区切り可、`#` で始まる行はコメント）。
/// 実在の一般語（「申し合わせ」など）は誤爆するので既定表には入れない。
/// </summary>
public sealed class DictionaryReplaceProcessor : ITranscriptProcessor
{
    private string _rawRules = string.Empty;
    private (string From, string To)[] _rules = Array.Empty<(string, string)>();

    public string Name => "DictionaryReplaceProcessor";
    public bool Enabled { get; set; } = true;
    public int RuleCount => _rules.Length;

    public string Rules
    {
        get => _rawRules;
        set
        {
            string v = value ?? string.Empty;
            if (v == _rawRules) return;
            _rawRules = v;
            _rules = Parse(v);
        }
    }

    private static (string, string)[] Parse(string raw) =>
        raw.Split(new[] { '\n', '\r', ';' }, StringSplitOptions.RemoveEmptyEntries)
           .Select(line => line.Trim())
           .Where(line => line.Length > 0 && !line.StartsWith("#") && line.Contains("=>"))
           .Select(line =>
           {
               int i = line.IndexOf("=>", StringComparison.Ordinal);
               return (line[..i].Trim(), line[(i + 2)..].Trim());
           })
           .Where(p => p.Item1.Length > 0)
           .OrderByDescending(p => p.Item1.Length) // 長い語から先に置換する
           .ToArray();

    public Task<string> ProcessAsync(string text, CancellationToken ct)
    {
        if (!Enabled || string.IsNullOrEmpty(text) || _rules.Length == 0)
            return Task.FromResult(text ?? string.Empty);

        string s = text;
        foreach (var (from, to) in _rules)
            s = s.Replace(from, to, StringComparison.Ordinal);
        return Task.FromResult(s);
    }
}
