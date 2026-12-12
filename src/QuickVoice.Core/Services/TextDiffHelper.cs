using System.Text;

namespace QuickVoice.Core.Services;

public sealed record TextSegment(string Text, bool Changed);

public sealed record TextDiffResult(
    IReadOnlyList<TextSegment> Segments,
    double ChangeRatio,
    bool ExceededLimit,
    bool HasDeletions
);

/// <summary>
/// 短文向けの Rune 単位差分ヘルパー（最長共通部分列によるセグメント分割とレーベンシュタイン変更率）。
/// </summary>
public static class TextDiffHelper
{
    public const int MaxRuneLength = 1000;

    public static IReadOnlyList<TextSegment> Segment(string before, string after)
    {
        return Analyze(before, after).Segments;
    }

    public static double ChangeRatio(string before, string after)
    {
        return Analyze(before, after).ChangeRatio;
    }

    public static TextDiffResult Analyze(string? before, string? after)
    {
        string b = before ?? string.Empty;
        string a = after ?? string.Empty;

        var beforeRunes = b.EnumerateRunes().ToArray();
        var afterRunes = a.EnumerateRunes().ToArray();

        if (beforeRunes.Length > MaxRuneLength || afterRunes.Length > MaxRuneLength)
        {
            IReadOnlyList<TextSegment> fallbackSegments = a.Length == 0
                ? Array.Empty<TextSegment>()
                : new[] { new TextSegment(a, Changed: false) };
            return new TextDiffResult(fallbackSegments, ChangeRatio: 0.0, ExceededLimit: true, HasDeletions: false);
        }

        if (beforeRunes.Length == 0 && afterRunes.Length == 0)
        {
            return new TextDiffResult(Array.Empty<TextSegment>(), ChangeRatio: 0.0, ExceededLimit: false, HasDeletions: false);
        }

        if (beforeRunes.Length == 0)
        {
            return new TextDiffResult(
                new[] { new TextSegment(a, Changed: true) },
                ChangeRatio: 1.0,
                ExceededLimit: false,
                HasDeletions: false);
        }

        if (afterRunes.Length == 0)
        {
            return new TextDiffResult(
                Array.Empty<TextSegment>(),
                ChangeRatio: 1.0,
                ExceededLimit: false,
                HasDeletions: true);
        }

        int n = beforeRunes.Length;
        int m = afterRunes.Length;

        // LCS DP テーブル
        var dp = new int[n + 1, m + 1];
        for (int i = n - 1; i >= 0; i--)
        {
            for (int j = m - 1; j >= 0; j--)
            {
                if (beforeRunes[i] == afterRunes[j])
                    dp[i, j] = dp[i + 1, j + 1] + 1;
                else
                    dp[i, j] = Math.Max(dp[i + 1, j], dp[i, j + 1]);
            }
        }

        int lcsLen = dp[0, 0];
        bool hasDeletions = lcsLen < n;

        // after 側の各 Rune が共通部分列に含まれるかを復元
        var matchedAfter = new bool[m];
        int bi = 0;
        int aj = 0;
        while (bi < n && aj < m)
        {
            if (beforeRunes[bi] == afterRunes[aj])
            {
                matchedAfter[aj] = true;
                bi++;
                aj++;
            }
            else if (dp[bi + 1, aj] >= dp[bi, aj + 1])
            {
                bi++;
            }
            else
            {
                aj++;
            }
        }

        var segments = new List<TextSegment>();
        var sb = new StringBuilder();
        bool currentChanged = !matchedAfter[0];

        for (int j = 0; j < m; j++)
        {
            bool changed = !matchedAfter[j];
            if (changed != currentChanged)
            {
                segments.Add(new TextSegment(sb.ToString(), currentChanged));
                sb.Clear();
                currentChanged = changed;
            }
            sb.Append(afterRunes[j].ToString());
        }

        if (sb.Length > 0)
            segments.Add(new TextSegment(sb.ToString(), currentChanged));

        int editDistance = ComputeLevenshteinDistance(beforeRunes, afterRunes);
        double ratio = (double)editDistance / Math.Max(n, m);

        return new TextDiffResult(segments, ratio, ExceededLimit: false, HasDeletions: hasDeletions);
    }

    private static int ComputeLevenshteinDistance(Rune[] a, Rune[] b)
    {
        int n = a.Length;
        int m = b.Length;
        var prev = new int[m + 1];
        var curr = new int[m + 1];

        for (int j = 0; j <= m; j++)
            prev[j] = j;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                int del = prev[j] + 1;
                int ins = curr[j - 1] + 1;
                int sub = prev[j - 1] + cost;
                curr[j] = Math.Min(Math.Min(del, ins), sub);
            }
            (prev, curr) = (curr, prev);
        }

        return prev[m];
    }
}
