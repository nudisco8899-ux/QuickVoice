using System.Text.Json;
using QuickVoice.Core.Models;

namespace QuickVoice.Core.Services;

public sealed class MonthlyUsageRecord
{
    public string YearMonth { get; set; } = DateTime.Now.ToString("yyyy-MM");
    public int CloudRequestCount { get; set; }
    public double CloudAudioSeconds { get; set; }
    public double CloudBilledSeconds { get; set; }
    public double EstimatedCostUsd { get; set; }
    public double EstimatedCostJpy { get; set; }
    public int LocalFallbackCount { get; set; }
    public int LocalRequestCount { get; set; }
    public int LlmRequestCount { get; set; }
    public int TranslationRequestCount { get; set; }
    public long LlmPromptTokens { get; set; }
    public long LlmCompletionTokens { get; set; }
    public double LlmEstimatedCostUsd { get; set; }
    public bool BudgetLimitNotified { get; set; }
}

/// <summary>
/// §2-8 予算ガード：月間のクラウド送信秒数・推定コストをローカルに累計し、
/// 上限（既定 ¥500）到達時に自動でローカル経路へ降格する。
/// </summary>
public sealed class BudgetGuard
{
    private readonly object _sync = new();
    private readonly string _usageFilePath;
    private MonthlyUsageRecord _current;

    public double MonthlyBudgetJpy { get; set; } = 500.0;
    public double UsdToJpyRate { get; set; } = 155.0;

    public event Action<MonthlyUsageRecord>? UsageUpdated;
    public event Action<MonthlyUsageRecord>? BudgetExceeded;

    public BudgetGuard(string usageFilePath)
    {
        _usageFilePath = usageFilePath;
        _current = LoadOrCreate();
    }

    public MonthlyUsageRecord GetSnapshot()
    {
        lock (_sync)
        {
            EnsureCurrentMonthUnsafe();
            return new MonthlyUsageRecord
            {
                YearMonth = _current.YearMonth,
                CloudRequestCount = _current.CloudRequestCount,
                CloudAudioSeconds = _current.CloudAudioSeconds,
                CloudBilledSeconds = _current.CloudBilledSeconds,
                EstimatedCostUsd = _current.EstimatedCostUsd,
                EstimatedCostJpy = _current.EstimatedCostJpy,
                LocalFallbackCount = _current.LocalFallbackCount,
                LocalRequestCount = _current.LocalRequestCount,
                LlmRequestCount = _current.LlmRequestCount,
                TranslationRequestCount = _current.TranslationRequestCount,
                LlmPromptTokens = _current.LlmPromptTokens,
                LlmCompletionTokens = _current.LlmCompletionTokens,
                LlmEstimatedCostUsd = _current.LlmEstimatedCostUsd,
                BudgetLimitNotified = _current.BudgetLimitNotified
            };
        }
    }

    /// <summary>
    /// 予算上限に近づいたら（既定 80% 到達時）LLM 整文だけを自動で切る。
    /// STT 本体の予算（上限 100%）を守るための優先制御。
    /// </summary>
    public bool CanUseLlmRefine(double cutoffRatio = 0.80)
    {
        return CanUseLlmWithEstimatedCost(0.0, cutoffRatio);
    }

    /// <summary>
    /// 追加の推定USDコストを含めても予算カットオフ率（既定 80%）以内かを判定する。
    /// 翻訳パイプライン開始時に整形＋翻訳の合計予算を1回で判定する用途にも使う。
    /// </summary>
    public bool CanUseLlmWithEstimatedCost(double estimatedAdditionalUsd, double cutoffRatio = 0.80)
    {
        lock (_sync)
        {
            EnsureCurrentMonthUnsafe();
            if (MonthlyBudgetJpy <= 0) return false;
            double ratio = Math.Clamp(cutoffRatio, 0.10, 0.99);
            double limitJpy = MonthlyBudgetJpy * ratio;
            double addJpy = Math.Max(0.0, estimatedAdditionalUsd) * UsdToJpyRate;
            return _current.EstimatedCostJpy < limitJpy && (_current.EstimatedCostJpy + addJpy) <= limitJpy;
        }
    }

    public void RecordLlmCall(SttProviderKind provider, string modelName, int promptTokens, int completionTokens)
    {
        RecordLlmInternal(provider, modelName, promptTokens, completionTokens, isTranslation: false);
    }

    public void RecordTranslationCall(SttProviderKind provider, string modelName, int promptTokens, int completionTokens)
    {
        RecordLlmInternal(provider, modelName, promptTokens, completionTokens, isTranslation: true);
    }

    private void RecordLlmInternal(SttProviderKind provider, string modelName, int promptTokens, int completionTokens, bool isTranslation)
    {
        MonthlyUsageRecord snapshot;
        bool newlyExceeded = false;

        lock (_sync)
        {
            EnsureCurrentMonthUnsafe();
            double costUsd = EstimateLlmCostUsd(provider, modelName, promptTokens, completionTokens);
            if (isTranslation)
                _current.TranslationRequestCount++;
            else
                _current.LlmRequestCount++;
            _current.LlmPromptTokens += Math.Max(0, promptTokens);
            _current.LlmCompletionTokens += Math.Max(0, completionTokens);
            _current.LlmEstimatedCostUsd += costUsd;
            _current.EstimatedCostUsd += costUsd;
            _current.EstimatedCostJpy = _current.EstimatedCostUsd * UsdToJpyRate;

            if (_current.EstimatedCostJpy >= MonthlyBudgetJpy && !_current.BudgetLimitNotified)
            {
                _current.BudgetLimitNotified = true;
                newlyExceeded = true;
            }

            SaveUnsafe();
            snapshot = GetSnapshot();
        }

        UsageUpdated?.Invoke(snapshot);
        if (newlyExceeded)
            BudgetExceeded?.Invoke(snapshot);
    }

    public static double EstimateLlmCostUsd(SttProviderKind provider, string modelName, int promptTokens, int completionTokens)
    {
        double inTok = Math.Max(0, promptTokens);
        double outTok = Math.Max(0, completionTokens);

        (double inPer1M, double outPer1M) = provider switch
        {
            SttProviderKind.Groq when modelName.Contains("gpt-oss-20b", StringComparison.OrdinalIgnoreCase) => (0.15, 0.36),
            SttProviderKind.Groq when modelName.Contains("8b", StringComparison.OrdinalIgnoreCase) => (0.05, 0.08),
            SttProviderKind.Groq => (0.59, 0.79),
            SttProviderKind.OpenAi when modelName.Contains("nano", StringComparison.OrdinalIgnoreCase) => (0.10, 0.40),
            SttProviderKind.OpenAi when modelName.Contains("mini", StringComparison.OrdinalIgnoreCase) => (0.15, 0.60),
            SttProviderKind.OpenAi => (2.00, 8.00),
            SttProviderKind.Gemini when modelName.Contains("3.1-flash-lite", StringComparison.OrdinalIgnoreCase) => (0.25, 1.50),
            SttProviderKind.Gemini when modelName.Contains("flash-lite", StringComparison.OrdinalIgnoreCase) => (0.30, 2.50),
            SttProviderKind.Gemini => (0.75, 3.75),
            _ => (0.20, 0.60)
        };

        return (inTok / 1_000_000.0) * inPer1M + (outTok / 1_000_000.0) * outPer1M;
    }

    /// <summary>
    /// 送信前に予算内かを判定する。予想コストを足しても上限内なら true。
    /// </summary>
    public bool CanUseCloud(SttProviderKind provider, string modelName, double audioSeconds)
    {
        lock (_sync)
        {
            EnsureCurrentMonthUnsafe();
            if (MonthlyBudgetJpy <= 0) return false;
            var (_, estUsd) = EstimateCost(provider, modelName, audioSeconds);
            double estJpy = estUsd * UsdToJpyRate;
            if (_current.EstimatedCostJpy + estJpy > MonthlyBudgetJpy)
            {
                if (!_current.BudgetLimitNotified)
                {
                    _current.BudgetLimitNotified = true;
                    SaveUnsafe();
                    BudgetExceeded?.Invoke(GetSnapshot());
                }
                return false;
            }
            return true;
        }
    }

    public void RecordCloudCall(SttProviderKind provider, string modelName, double audioSeconds)
    {
        MonthlyUsageRecord snapshot;
        bool newlyExceeded = false;

        lock (_sync)
        {
            EnsureCurrentMonthUnsafe();
            var (billedSec, costUsd) = EstimateCost(provider, modelName, audioSeconds);
            _current.CloudRequestCount++;
            _current.CloudAudioSeconds += audioSeconds;
            _current.CloudBilledSeconds += billedSec;
            _current.EstimatedCostUsd += costUsd;
            _current.EstimatedCostJpy = _current.EstimatedCostUsd * UsdToJpyRate;

            if (_current.EstimatedCostJpy >= MonthlyBudgetJpy && !_current.BudgetLimitNotified)
            {
                _current.BudgetLimitNotified = true;
                newlyExceeded = true;
            }

            SaveUnsafe();
            snapshot = GetSnapshot();
        }

        UsageUpdated?.Invoke(snapshot);
        if (newlyExceeded)
            BudgetExceeded?.Invoke(snapshot);
    }

    public void RecordLocalCall(bool isFallback)
    {
        MonthlyUsageRecord snapshot;
        lock (_sync)
        {
            EnsureCurrentMonthUnsafe();
            _current.LocalRequestCount++;
            if (isFallback) _current.LocalFallbackCount++;
            SaveUnsafe();
            snapshot = GetSnapshot();
        }
        UsageUpdated?.Invoke(snapshot);
    }

    /// <summary>
    /// プロバイダー別の課金単位（最低課金・端数切り上げ）を反映した推定 USD コスト計算。
    /// </summary>
    public static (double BilledSeconds, double CostUsd) EstimateCost(SttProviderKind provider, string modelName, double audioSeconds)
    {
        double sec = Math.Max(0.1, audioSeconds);
        switch (provider)
        {
            case SttProviderKind.Groq:
            {
                // Groq whisper-large-v3-turbo: $0.04/時、最低 10 秒課金
                double billed = Math.Max(10.0, sec);
                double ratePerHour = modelName.Contains("turbo", StringComparison.OrdinalIgnoreCase) ? 0.04 : 0.111;
                return (billed, (billed / 3600.0) * ratePerHour);
            }
            case SttProviderKind.OpenAi:
            {
                // OpenAI: gpt-4o-mini-transcribe ≒ $0.003/分、gpt-4o-transcribe / whisper-1 ≒ $0.006/分
                double ratePerMin = modelName.Contains("mini", StringComparison.OrdinalIgnoreCase) ? 0.003 : 0.006;
                return (sec, (sec / 60.0) * ratePerMin);
            }
            case SttProviderKind.Gemini:
            {
                if (modelName.Contains("transcribe", StringComparison.OrdinalIgnoreCase))
                {
                    // 公式 Gemini Transcribe 単価: Input $2.00/1M tok (25 tok/秒 ≒ $0.003/分) + Output $12.00/1M tok (約 175 tok/分 ≒ $0.002/分) → 実効 ~$0.005/分
                    double inTokens = sec * 25.0;
                    double outTokens = sec * (175.0 / 60.0);
                    double costUsd = (inTokens / 1_000_000.0) * 2.00 + (outTokens / 1_000_000.0) * 12.00;
                    return (sec, costUsd);
                }
                else
                {
                    double inTokens = sec * 32.0 + 40.0;
                    double outTokens = sec * 8.0 + 16.0;
                    double costUsd = EstimateLlmCostUsd(SttProviderKind.Gemini, modelName, (int)Math.Ceiling(inTokens), (int)Math.Ceiling(outTokens));
                    return (sec, costUsd);
                }
            }
            case SttProviderKind.GoogleV2:
            {
                // Google Cloud STT V2: $0.016/分、1 秒単位切り上げ
                double billed = Math.Ceiling(sec);
                return (billed, (billed / 60.0) * 0.016);
            }
            default:
                return (0, 0);
        }
    }

    private void EnsureCurrentMonthUnsafe()
    {
        string ym = DateTime.Now.ToString("yyyy-MM");
        if (!string.Equals(_current.YearMonth, ym, StringComparison.Ordinal))
        {
            _current = new MonthlyUsageRecord { YearMonth = ym };
            SaveUnsafe();
        }
    }

    private MonthlyUsageRecord LoadOrCreate()
    {
        try
        {
            if (File.Exists(_usageFilePath))
            {
                string json = File.ReadAllText(_usageFilePath);
                var rec = JsonSerializer.Deserialize<MonthlyUsageRecord>(json);
                if (rec != null && rec.YearMonth == DateTime.Now.ToString("yyyy-MM"))
                    return rec;
            }
        }
        catch { }

        return new MonthlyUsageRecord { YearMonth = DateTime.Now.ToString("yyyy-MM") };
    }

    private void SaveUnsafe()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_usageFilePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(_current, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_usageFilePath, json);
        }
        catch { }
    }
}
