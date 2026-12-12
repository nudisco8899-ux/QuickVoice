using QuickVoice.Core.Models;
using QuickVoice.Core.Services;

namespace QuickVoice.Core.Stt;

/// <summary>
/// ハイブリッド STT 制御（§2-2, §2-3, §2-8, §3.4）。
/// - ローカル専用モード / 同意未取得 / 予算上限超過 / クラウド未設定 → 外部送信せず直接ローカル認識。
/// - 通常経路 → クラウド呼び出し（リトライなし・短タイムアウト）→ 失敗・タイムアウト・発話あり空応答なら同一バッファで即ローカル再認識。
/// </summary>
public sealed class HybridSttOrchestrator
{
    private readonly Func<ISttEngine?> _cloudEngineFactory;
    private readonly ISttEngine _localEngine;
    private readonly BudgetGuard _budgetGuard;
    private readonly TranscriptGuard _guard;

    public HybridSttOrchestrator(
        Func<ISttEngine?> cloudEngineFactory,
        ISttEngine localEngine,
        BudgetGuard budgetGuard,
        TranscriptGuard guard)
    {
        _cloudEngineFactory = cloudEngineFactory;
        _localEngine = localEngine;
        _budgetGuard = budgetGuard;
        _guard = guard;
    }

    public Task<(SttResult Result, GuardDecision Decision)> TranscribeWithFallbackAsync(
        SttRequest request,
        VadAnalysisResult vad,
        bool localOnlyMode,
        bool cloudConsentGranted,
        string cloudModelName,
        Action<string>? statusCallback,
        CancellationToken ct)
    {
        return TranscribeWithFallbackAsync(
            request,
            vad,
            localOnlyMode,
            cloudConsentGranted,
            cloudModelName,
            statusCallback,
            ct,
            diagnosticCallback: null);
    }

    public async Task<(SttResult Result, GuardDecision Decision)> TranscribeWithFallbackAsync(
        SttRequest request,
        VadAnalysisResult vad,
        bool localOnlyMode,
        bool cloudConsentGranted,
        string cloudModelName,
        Action<string>? statusCallback,
        CancellationToken ct,
        Action<SttOrchestratorDiagnostic>? diagnosticCallback)
    {
        ISttEngine? cloudEngine = (!localOnlyMode && cloudConsentGranted) ? _cloudEngineFactory() : null;
        string? fallbackReason = null;
        string reasonCode = "ok";

        if (localOnlyMode)
        {
            fallbackReason = "ローカル専用モード";
            reasonCode = "local_only";
        }
        else if (!cloudConsentGranted)
        {
            fallbackReason = "外部送信未同意（ローカル動作）";
            reasonCode = "no_consent";
        }
        else if (cloudEngine == null)
        {
            fallbackReason = "クラウド API キー未設定";
            reasonCode = "no_key";
        }
        else if (!_budgetGuard.CanUseCloud(cloudEngine.ProviderKind, cloudModelName, request.DurationSeconds))
        {
            fallbackReason = $"月間予算上限 (¥{_budgetGuard.MonthlyBudgetJpy:F0}) に到達";
            reasonCode = "budget_exceeded";
        }

        SttCallDiagnostic? cloudDiag = null;

        // 主経路: クラウド STT（リトライなし・事前 ping なし）
        if (cloudEngine != null && fallbackReason == null)
        {
            statusCallback?.Invoke($"{cloudEngine.DisplayName} で認識中...");
            try
            {
                SttResult cloudResult = await cloudEngine.TranscribeAsync(request, ct).ConfigureAwait(false);
                cloudDiag = (cloudEngine as IDiagnosticSttEngine)?.LastDiagnostic;
                // クラウド呼び出しが実際に送信・応答したため使用量を記録
                _budgetGuard.RecordCloudCall(cloudResult.Provider, cloudResult.ModelName, request.DurationSeconds);

                GuardDecision decision = _guard.EvaluateAfterStt(cloudResult, vad, canFallbackToLocal: true);
                if (!decision.ShouldFallbackToLocal)
                {
                    diagnosticCallback?.Invoke(new SttOrchestratorDiagnostic("ok", null, cloudDiag));
                    return (cloudResult, decision);
                }

                fallbackReason = "クラウドが空応答を返したためローカルで再認識";
                reasonCode = "empty_result";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // セッション失効・Esc キャンセルはフォールバックせず即終了
            }
            catch (Exception ex)
            {
                // 通信障害・タイムアウト・API エラー → 即ローカルフォールバック（録り直しなし）
                cloudDiag = (cloudEngine as IDiagnosticSttEngine)?.LastDiagnostic;
                fallbackReason = ex.Message;
                reasonCode = ClassifyExceptionReason(ex, cloudDiag);
            }
        }

        ct.ThrowIfCancellationRequested();

        bool isFallback = !localOnlyMode && cloudConsentGranted;
        diagnosticCallback?.Invoke(new SttOrchestratorDiagnostic(
            reasonCode,
            isFallback ? reasonCode : null,
            cloudDiag));

        // 従経路: ローカル whisper.cpp（同一の録音 PCM バッファを再利用）
        statusCallback?.Invoke(isFallback
            ? $"ローカルへ切替中 ({fallbackReason})..."
            : $"{_localEngine.DisplayName} で認識中...");

        SttResult localRaw = await _localEngine.TranscribeAsync(request, ct).ConfigureAwait(false);
        _budgetGuard.RecordLocalCall(isFallback);

        SttResult localResult = localRaw with
        {
            IsFallback = isFallback,
            FallbackReason = fallbackReason
        };

        GuardDecision localDecision = _guard.EvaluateAfterStt(localResult, vad, canFallbackToLocal: false);
        return (localResult, localDecision);
    }

    internal static string ClassifyExceptionReason(Exception ex, SttCallDiagnostic? diag)
    {
        if (ex is TimeoutException)
            return "timeout";
        if (ex is HttpRequestException && diag?.HttpStatusCode != null)
            return "http_error";
        if (ex is HttpRequestException && ex.Message.Contains("HTTP ", StringComparison.Ordinal))
            return "http_error";
        return "exception";
    }
}
