using System.Text.RegularExpressions;

namespace QuickVoice.Core.Evaluation;

public sealed record EvalPromptItem(string Id, string Category, string Text);

public sealed record EvalSampleMetrics(
    string Id,
    string Category,
    string Reference,
    string Hypothesis,
    double Cer,
    bool ExactMatch,
    bool SilenceFalsePositive,
    double ElapsedMs,
    double AudioDurationSeconds,
    bool Succeeded,
    string? Error
);

public static class EvalMetrics
{
    private static readonly Regex PunctAndSpaceRegex = new(
        @"[\s、。，．・,.\?!！？「」『』（）()【】\[\]""'’”“\-ー〜~]",
        RegexOptions.Compiled);

    public static string NormalizeForCer(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        string normalized = text.Normalize(System.Text.NormalizationForm.FormKC).Trim().ToLowerInvariant();
        return PunctAndSpaceRegex.Replace(normalized, string.Empty);
    }

    public static double ComputeCer(string reference, string hypothesis)
    {
        string r = NormalizeForCer(reference);
        string h = NormalizeForCer(hypothesis);
        if (r.Length == 0)
            return h.Length == 0 ? 0.0 : 1.0;

        int dist = LevenshteinDistance(r, h);
        return (double)dist / r.Length;
    }

    public static int LevenshteinDistance(string a, string b)
    {
        int n = a.Length;
        int m = b.Length;
        if (n == 0) return m;
        if (m == 0) return n;

        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (int j = 0; j <= m; j++) prev[j] = j;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + 1, prev[j] + 1),
                    prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }

    public static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0) return 0;
        var sorted = values.OrderBy(v => v).ToArray();
        double index = p * (sorted.Length - 1);
        int lo = (int)Math.Floor(index);
        int hi = (int)Math.Ceiling(index);
        if (lo == hi) return sorted[lo];
        double frac = index - lo;
        return sorted[lo] * (1 - frac) + sorted[hi] * frac;
    }
}
