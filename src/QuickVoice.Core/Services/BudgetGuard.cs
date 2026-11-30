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
                BudgetLimitNotified = _current.BudgetLimitNotified
            };
        }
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
