using QuickVoice.Core.Audio;
using QuickVoice.Core.Models;
using QuickVoice.Core.Services;
using QuickVoice.Core.Stt;
using QuickVoice.Host.Win32;

namespace QuickVoice.Host.Services;

public sealed record UiStateSnapshot(
    long Seq,
    AppState State,
    string UiState,
    string StatusMessage,
    bool IsError,
    string RouteLabel,
    string ShortRouteLabel,
    bool IsLocalRoute,
    string CostLabel,
    string HotkeyLabel,
    int MaxSeconds,
    double RecordingElapsedMs,
    bool ShowRetryCopy,
    string? CopyText,
    bool KeepResultBox,
    string? SourceText,
    string? TranslationText,
    string? TranslationNote,
    bool IsTranslationMode,
    bool AwaitingConfirmation,
    IReadOnlyList<TextSegment>? SourceSegments,
    string? RecordingNotice = null
);

/// <summary>
/// 状態機械（Idle → Recording → Transcribing → [Confirming →] Commit → Idle）とセッション管理・競合制御。
/// - 状態遷移・確定請求・自動非表示世代・Seq は Core の SessionGate で原子的に管理する（I1〜I8）。
/// - 無効化（非表示・キャンセル・リセット・経路切替・終了）されたセッションの結果は
///   後から届いても絶対にクリップボードへ書き込まない。
/// - 録音開始は WebView の準備状態に一切依存しない。
/// </summary>
public sealed class VoiceSessionController : IDisposable
{
    private static readonly TimeSpan ConfirmInactivityTimeout = TimeSpan.FromSeconds(90);

    private readonly object _sync = new();
    private readonly SessionGate _gate = new();
    private readonly WasapiRecorder _recorder;
    private readonly SimpleVad _vad = new();
    private readonly TranscriptGuard _guard = new();
    private readonly LocalRuleTextProcessor _localProcessor = new();
    private readonly LlmRefineTextProcessor _llmProcessor;
    private readonly TranslationTextProcessor _translationProcessor;
    private readonly WhisperWorkerManager _workerManager;
    private readonly WhisperServerSttEngine _localEngine;
    private readonly BudgetGuard _budgetGuard;
    private readonly SecretStore _secretStore;
    private readonly HttpClient _httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HybridSttOrchestrator _orchestrator;

    private AppSettings _settings;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _autoHideCts;
    private CancellationTokenSource? _confirmTimeoutCts;
    private string? _lastFailedCopyText;
    private string? _recordingFallbackNotice;
    private IntPtr _capturedForegroundHwnd = IntPtr.Zero;

    public AppSettings Settings { get { lock (_sync) return _settings; } }
    public AppState State => _gate.State;
    public DictationMode CurrentMode => _gate.Mode;
    public IntPtr CapturedForegroundHwnd { get { lock (_sync) return _capturedForegroundHwnd; } }
    public IntPtr SelfWindowHwnd { get; set; } = IntPtr.Zero;
    public WhisperWorkerManager WorkerManager => _workerManager;
    public BudgetGuard BudgetGuard => _budgetGuard;
    public SecretStore SecretStore => _secretStore;

    public event Action<UiStateSnapshot>? StateChanged;
    public event Action<double>? AudioLevelChanged;
    public event Action<string, string, ToolTipIcon>? TrayNotificationRequested;
    public event Action? HideWindowRequested;
    public event Action? ShowWindowRequested;

    public VoiceSessionController(AppSettings settings, SecretStore secretStore, BudgetGuard budgetGuard)
    {
        _settings = settings.Clone();
        _secretStore = secretStore;
        _budgetGuard = budgetGuard;

        _recorder = new WasapiRecorder
        {
            MaxDurationSeconds = Math.Clamp(_settings.MaxRecordingSeconds, 1, 30),
            InputDeviceId = _settings.InputDeviceId ?? string.Empty,
            InputDeviceName = _settings.InputDeviceName ?? string.Empty
        };
        _recorder.LevelChanged += lvl => AudioLevelChanged?.Invoke(lvl);
        _recorder.MaxDurationReached += () => _ = StopAndTranscribeAsync();
        _recorder.CaptureError += err => HandleCaptureError(err);
        _recorder.DeviceFallback += (requestedName, actualName) => HandleDeviceFallback(requestedName, actualName);

        _workerManager = new WhisperWorkerManager(_settings.WhisperServerPath, _settings.WhisperModelPath)
        {
            Threads = _settings.WhisperThreads,
            IdleUnloadMinutes = _settings.WorkerIdleUnloadMinutes,
            UseGpu = false
        };
        _workerManager.WorkerStateChanged += (_, msg) =>
        {
            if (_gate.State == AppState.Idle) EmitState(msg, isError: false);
        };

        _localEngine = new WhisperServerSttEngine(_workerManager, _httpClient);
        _orchestrator = new HybridSttOrchestrator(CreateConfiguredCloudEngine, _localEngine, _budgetGuard, _guard);
        _llmProcessor = new LlmRefineTextProcessor(_budgetGuard, GetLlmApiKey, _httpClient);
        _translationProcessor = new TranslationTextProcessor(_budgetGuard, GetLlmApiKey, _httpClient);

        _budgetGuard.BudgetExceeded += _ =>
        {
            double budgetJpy;
            lock (_sync) budgetJpy = _settings.MonthlyBudgetJpy;
            TrayNotificationRequested?.Invoke(
                "QuickVoice 予算ガード",
                $"今月のクラウド推定コストが上限（¥{budgetJpy:F0}）に達したため、ローカル認識へ自動切替しました。",
                ToolTipIcon.Warning);
        };

        ApplySettings(_settings);
    }

    public void ApplySettings(AppSettings updated, string? statusOverride = null)
    {
        AppSettings next = updated.Clone();
        bool routeChanged;
        lock (_sync)
        {
            routeChanged = _settings.LocalOnlyMode != next.LocalOnlyMode
                        || _settings.CloudProvider != next.CloudProvider
                        || _settings.CloudConsentGranted != next.CloudConsentGranted;
            _settings = next;
        }

        _recorder.MaxDurationSeconds = Math.Clamp(next.MaxRecordingSeconds, 1, 30);
        _recorder.InputDeviceId = next.InputDeviceId ?? string.Empty;
        _recorder.InputDeviceName = next.InputDeviceName ?? string.Empty;
        _guard.MinDurationSeconds = Math.Clamp(next.MinRecordingSeconds, 0.1, 2.0);
        _localProcessor.Enabled = next.EnableLocalPostProcess;
        _localProcessor.RemoveFillers = next.RemoveFillers;

        _llmProcessor.Enabled = next.EnableLlmRefine;
        _llmProcessor.LocalOnlyMode = next.LocalOnlyMode;
        _llmProcessor.CloudConsentGranted = next.CloudConsentGranted;
        _llmProcessor.PreferredProvider = next.CloudProvider;
        _llmProcessor.GroqModel = next.GroqLlmModel;
        _llmProcessor.OpenAiModel = next.OpenAiLlmModel;
        _llmProcessor.GeminiModel = next.GeminiLlmModel;
        _llmProcessor.BudgetCutoffRatio = Math.Clamp(next.LlmBudgetCutoffRatio, 0.10, 0.99);
        _llmProcessor.Timeout = TimeSpan.FromMilliseconds(Math.Clamp(next.LlmTimeoutMs, 800, 10000));
        _llmProcessor.UserDictionary = next.UserDictionary ?? string.Empty;

        _translationProcessor.LocalOnlyMode = next.LocalOnlyMode;
        _translationProcessor.CloudConsentGranted = next.CloudConsentGranted;
        _translationProcessor.PreferredProvider = next.CloudProvider;
        _translationProcessor.GroqModel = next.GroqLlmModel;
        _translationProcessor.OpenAiModel = next.OpenAiLlmModel;
        _translationProcessor.GeminiModel = next.GeminiLlmModel;
        _translationProcessor.BudgetCutoffRatio = Math.Clamp(next.LlmBudgetCutoffRatio, 0.10, 0.99);
        _translationProcessor.Timeout = TimeSpan.FromMilliseconds(Math.Clamp(next.TranslationTimeoutMs, 1000, 15000));
        _translationProcessor.UserDictionary = next.UserDictionary ?? string.Empty;

        _budgetGuard.MonthlyBudgetJpy = next.MonthlyBudgetJpy;
        _budgetGuard.UsdToJpyRate = next.UsdToJpyRate;

        bool workerPathChanged = !string.Equals(_workerManager.WhisperServerPath, next.WhisperServerPath, StringComparison.OrdinalIgnoreCase)
                              || !string.Equals(_workerManager.ModelPath, next.WhisperModelPath, StringComparison.OrdinalIgnoreCase)
                              || _workerManager.Threads != next.WhisperThreads;

        _workerManager.WhisperServerPath = next.WhisperServerPath;
        _workerManager.ModelPath = next.WhisperModelPath;
        _workerManager.Threads = next.WhisperThreads;
        _workerManager.IdleUnloadMinutes = next.WorkerIdleUnloadMinutes;

        if (workerPathChanged && _workerManager.IsRunning)
            _workerManager.ReleaseNow("設定変更");

        AppState currentState = _gate.State;
        // 経路切替時は Confirming を含む進行中セッションを無効化する。辞書のみ変更時は確認中を維持する。
        if (routeChanged && currentState != AppState.Idle)
        {
            InvalidateCurrentSession(statusOverride ?? "経路が切り替わったためセッションをリセットしました", killWorkerIfTranscribing: false);
        }
        else if (currentState == AppState.Idle)
        {
            EmitState(statusOverride ?? "待機中", isError: false);
        }
    }

    public void ToggleLocalOnlyMode()
    {
        AppSettings updated;
        lock (_sync)
        {
            updated = _settings.Clone();
        }
        updated.LocalOnlyMode = !updated.LocalOnlyMode;
        AppPaths.SaveSettings(updated);
        DiagnosticLogger.LogSettings("settings_save", updated);
        string msg = updated.LocalOnlyMode ? "ローカル専用モードに切替ました" : "ハイブリッド（クラウド優先）に切替ました";
        ApplySettings(updated, msg);
    }

    /// <summary>トグル操作（ホットキー / トレイ左クリック / 画面ボタン共通）。</summary>
    public void ToggleRecording(IntPtr foregroundHwnd)
    {
        bool doubleTapEnabled;
        int windowMs;
        lock (_sync)
        {
            doubleTapEnabled = _settings.EnableDoubleTapTranslation;
            windowMs = _settings.TranslationDoubleTapWindowMs;
        }

        var decision = _gate.DecideToggle(doubleTapEnabled, windowMs);
        switch (decision.Action)
        {
            case TapAction.StartNormal:
                StartRecording(foregroundHwnd);
                break;
            case TapAction.UpgradeToTranslation:
                string? transNotice;
                lock (_sync) transNotice = _recordingFallbackNotice;
                string transStatus = string.IsNullOrEmpty(transNotice)
                    ? "翻訳モードで録音中…"
                    : $"翻訳モードで録音中… / {transNotice}";
                EmitState(transStatus, isError: false, shortRouteOverride: "翻訳");
                break;
            case TapAction.StopRecording:
                _ = StopAndTranscribeAsync();
                break;
            case TapAction.ConfirmPending:
                _ = ConfirmPendingTranslationAsync(useJapanese: false);
                break;
            case TapAction.Ignore:
            default:
                break;
        }
    }

    public void StartRecording(IntPtr foregroundHwnd)
    {
        var started = _gate.BeginSession();
        if (!started.Started) return;

        bool playStartSound;
        int maxSeconds;
        lock (_sync)
        {
            CancelAutoHideUnsafe();
            CancelConfirmTimeoutUnsafe();
            _capturedForegroundHwnd = foregroundHwnd;
            _lastFailedCopyText = null;
            _recordingFallbackNotice = null;
            _sessionCts?.Cancel();
            _sessionCts?.Dispose();
            _sessionCts = new CancellationTokenSource();
            playStartSound = _settings.PlayStartSound;
            maxSeconds = _settings.MaxRecordingSeconds;
        }

        // 録音受付は WebView の準備状態に依存させない（§2-4）: 先に録音を開始し、同時にウィンドウ表示を要求する
        try
        {
            _recorder.Start();
            _gate.MarkRecordingStarted(started.SessionId);
            if (playStartSound)
            {
                SoftFeedbackSound.PlaySoftStartChime();
            }
            string? fallbackNotice;
            lock (_sync) fallbackNotice = _recordingFallbackNotice;
            string recordingStatus = string.IsNullOrEmpty(fallbackNotice)
                ? $"録音中...（最大 {maxSeconds} 秒 / 再押下で認識）"
                : $"録音中...（最大 {maxSeconds} 秒 / 再押下で認識） / {fallbackNotice}";
            ShowWindowRequested?.Invoke();
            EmitState(recordingStatus, isError: false);
        }
        catch (Exception ex)
        {
            _gate.TryResetToIdle(started.SessionId, out _);
            lock (_sync)
            {
                _recordingFallbackNotice = null;
                _sessionCts?.Cancel();
                _sessionCts?.Dispose();
                _sessionCts = null;
            }
            ShowWindowRequested?.Invoke();
            EmitState(ex.Message, isError: true);
            TrayNotificationRequested?.Invoke("QuickVoice 録音エラー", ex.Message, ToolTipIcon.Error);
        }
    }

    public async Task StopAndTranscribeAsync()
    {
        if (!_gate.TryBeginTranscribing(out Guid sessionId, out DictationMode sessionMode))
            return;

        // パイプライン開始時点で設定・キャンセル条件をローカル変数へ固定する
        AppSettings cfg;
        CancellationToken ct;
        lock (_sync)
        {
            _recordingFallbackNotice = null;
            if (_sessionCts == null || _sessionCts.IsCancellationRequested)
                return;
            ct = _sessionCts.Token;
            cfg = _settings.Clone();
        }

        string? initialShortRoute = sessionMode == DictationMode.Translation ? "翻訳" : null;
        EmitState("音声を解析中...", isError: false, shortRouteOverride: initialShortRoute);

        RecordingStopResult recResult;
        try
        {
            recResult = await Task.Run(() => _recorder.StopAndGetPcm16Mono16k()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (IsSessionValid(sessionId, ct))
            {
                ResetToIdleAndScheduleHide(sessionId, $"録音停止エラー: {ex.Message}", isError: true, hideDelayMs: 0);
            }
            return;
        }

        if (!IsSessionValid(sessionId, ct))
        {
            ClearBuffer(recResult.Pcm16Mono16k);
            return;
        }

        try
        {
            // 1. VAD トリム & 送信前ガード（無音・0.4s未満はクラウドへ送信せず破棄＝課金ゼロ）
            VadAnalysisResult vad = await Task.Run(() => _vad.AnalyzeAndTrim(recResult.Pcm16Mono16k), ct).ConfigureAwait(false);
            ClearBuffer(recResult.Pcm16Mono16k); // 元バッファは即ゼロクリア

            GuardDecision preDecision = _guard.EvaluateBeforeStt(recResult.DurationSeconds, vad);
            if (!preDecision.Accepted)
            {
                ClearBuffer(vad.TrimmedPcm16);
                if (IsSessionValid(sessionId, ct))
                {
                    ResetToIdleAndScheduleHide(sessionId, preDecision.RejectReason ?? "音声が検出できませんでした", isError: true, hideDelayMs: 1400, uiStateOverride: "error");
                }
                return;
            }

            if (!IsSessionValid(sessionId, ct))
            {
                ClearBuffer(vad.TrimmedPcm16);
                return;
            }

            if (cfg.EnableInputNormalize)
                PeakNormalizer.NormalizeInPlace(vad.TrimmedPcm16, cfg.NormalizeTargetDbFs);

            // 2. ハイブリッド STT 実行（翻訳モードでは STT 言語を "ja" 固定）
            string sttLanguage = sessionMode == DictationMode.Translation
                ? "ja"
                : (string.IsNullOrWhiteSpace(cfg.Language) ? "ja" : cfg.Language);

            var sttRequest = new SttRequest(
                SessionId: sessionId,
                Pcm16Mono16k: vad.TrimmedPcm16,
                DurationSeconds: vad.TrimmedDurationSeconds,
                Language: sttLanguage,
                PromptHint: cfg.UserDictionary ?? string.Empty);

            string cloudModel = GetCloudModelName(cfg);
            var (sttResult, postDecision) = await _orchestrator.TranscribeWithFallbackAsync(
                sttRequest,
                vad,
                cfg.LocalOnlyMode,
                cfg.CloudConsentGranted,
                cloudModel,
                status =>
                {
                    if (!IsSessionValid(sessionId, ct)) return;
                    string? shortOverride = status.Contains("ローカル", StringComparison.Ordinal)
                        ? "ローカル"
                        : initialShortRoute;
                    EmitState(status, isError: false, shortRouteOverride: shortOverride);
                },
                ct,
                diag =>
                {
                    var (apiKey, keySrc) = ResolveConfiguredCloudKeyForDiagnostic(cfg.CloudProvider);
                    DiagnosticLogger.LogConversion(cfg, apiKey, keySrc, AppPaths.LastSettingsLoadStatus, diag);
                }).ConfigureAwait(false);

            ClearBuffer(vad.TrimmedPcm16);

            if (!IsSessionValid(sessionId, ct))
                return;

            if (!postDecision.Accepted)
            {
                ResetToIdleAndScheduleHide(sessionId, postDecision.RejectReason ?? "音声が検出できませんでした", isError: true, hideDelayMs: 1400, uiStateOverride: "error");
                return;
            }

            // 3. ローカル整形＋置換辞書（通常・翻訳共通）
            var localRuleProc = new LocalRuleTextProcessor
            {
                Enabled = cfg.EnableLocalPostProcess,
                RemoveFillers = cfg.RemoveFillers
            };
            var dictProc = new DictionaryReplaceProcessor
            {
                Rules = cfg.CorrectionDictionary ?? string.Empty
            };

            string localText = await localRuleProc.ProcessAsync(sttResult.Text, ct).ConfigureAwait(false);
            localText = await dictProc.ProcessAsync(localText, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(localText))
            {
                ResetToIdleAndScheduleHide(sessionId, "音声が検出できませんでした", isError: true, hideDelayMs: 1400, uiStateOverride: "error");
                return;
            }

            if (sessionMode == DictationMode.Normal)
            {
                // I8: 通常モードの経路は既存コードと完全に同一の呼び出し・引数にする
                string finalText = localText;
                bool handledByGeminiSmart = sttResult.Provider == SttProviderKind.Gemini
                                         && sttResult.ModelName.Contains("transcribe", StringComparison.OrdinalIgnoreCase)
                                         && string.Equals(cfg.GeminiTranscriptionMode, "smart", StringComparison.OrdinalIgnoreCase);
                if (cfg.EnableLlmRefine && !handledByGeminiSmart && !cfg.LocalOnlyMode && cfg.CloudConsentGranted)
                {
                    if (IsSessionValid(sessionId, ct))
                    {
                        EmitState("文章を軽く整えています...", isError: false,
                            shortRouteOverride: sttResult.Provider == SttProviderKind.LocalWhisper ? "ローカル" : null);
                    }
                    finalText = await _llmProcessor.ProcessAsync(localText, ct).ConfigureAwait(false);
                }

                if (!IsSessionValid(sessionId, ct))
                    return;

                if (string.IsNullOrWhiteSpace(finalText))
                {
                    ResetToIdleAndScheduleHide(sessionId, "音声が検出できませんでした", isError: true, hideDelayMs: 1400, uiStateOverride: "error");
                    return;
                }

                var commitClaim = _gate.TryClaimCommit(sessionId);
                if (!commitClaim.Claimed)
                    return;

                await CommitFinalTextAsync(sessionId, ct, finalText, cfg.ExcludeFromClipboardHistory, cfg.AutoPasteAfterCopy).ConfigureAwait(false);
                return;
            }

            // 4. 翻訳モードパイプライン（整形 → 辞書再適用 → 差分チェック → 翻訳 → 用語チェック → Confirming）
            await RunTranslationPipelineAsync(sessionId, ct, cfg, localText, dictProc).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // セッションキャンセル済み（何もしない）
        }
        catch (Exception ex)
        {
            if (IsSessionValid(sessionId, ct))
            {
                ResetToIdleAndScheduleHide(sessionId, $"認識エラー: {ex.Message}", isError: true, hideDelayMs: 2400, uiStateOverride: "error");
            }
        }
    }

    private async Task RunTranslationPipelineAsync(
        Guid sessionId,
        CancellationToken ct,
        AppSettings cfg,
        string beforeRefineText,
        DictionaryReplaceProcessor dictProc)
    {
        double cutoffRatio = Math.Clamp(cfg.LlmBudgetCutoffRatio, 0.10, 0.99);
        bool canUseCloudLlm = !cfg.LocalOnlyMode && cfg.CloudConsentGranted;
        // 翻訳モードでは Gemini smart でも LLM 整形を省略しない
        bool wantRefine = cfg.EnableLlmRefine && canUseCloudLlm;

        // 予算判定はパイプライン開始時に1回、整形＋翻訳の合計で行う
        bool withinCombinedBudget = canUseCloudLlm
            && _translationProcessor.CanRunPipelineWithinBudget(
                beforeRefineText.Length,
                includeRefine: wantRefine,
                preferredProviderOverride: cfg.CloudProvider,
                groqModelOverride: cfg.GroqLlmModel,
                openAiModelOverride: cfg.OpenAiLlmModel,
                geminiModelOverride: cfg.GeminiLlmModel,
                budgetCutoffRatioOverride: cutoffRatio);

        string refinedText = beforeRefineText;
        bool llmRefineSucceeded = false;

        if (wantRefine && withinCombinedBudget)
        {
            if (IsSessionValid(sessionId, ct))
                EmitState("翻訳前に文章を整えています…", isError: false, shortRouteOverride: "翻訳");

            var refineOptions = new RefineOptions(
                ForTranslation: true,
                CorrectionDictionaryText: cfg.CorrectionDictionary,
                UserDictionaryOverride: cfg.UserDictionary,
                SkipBudgetCheck: true,
                LocalOnlyModeOverride: cfg.LocalOnlyMode,
                CloudConsentGrantedOverride: cfg.CloudConsentGranted,
                PreferredProviderOverride: cfg.CloudProvider,
                GroqModelOverride: cfg.GroqLlmModel,
                OpenAiModelOverride: cfg.OpenAiLlmModel,
                GeminiModelOverride: cfg.GeminiLlmModel,
                BudgetCutoffRatioOverride: cutoffRatio,
                TimeoutOverride: TimeSpan.FromMilliseconds(Math.Clamp(cfg.LlmTimeoutMs, 800, 10000)));

            var refineOutcome = await _llmProcessor.RefineWithOutcomeAsync(beforeRefineText, refineOptions, ct).ConfigureAwait(false);
            if (!IsSessionValid(sessionId, ct))
                return;

            if (!string.IsNullOrWhiteSpace(refineOutcome.FinalText))
            {
                refinedText = await dictProc.ProcessAsync(refineOutcome.FinalText, ct).ConfigureAwait(false);
                llmRefineSucceeded = refineOutcome.Refined;
            }
        }

        if (!IsSessionValid(sessionId, ct))
            return;

        if (string.IsNullOrWhiteSpace(refinedText))
        {
            ResetToIdleAndScheduleHide(sessionId, "音声が検出できませんでした", isError: true, hideDelayMs: 1400, uiStateOverride: "error");
            return;
        }

        // 差分チェック（LLM整形が実際に変更を加えた場合のみハイライトと変更率を算出）
        var notes = new List<string>();
        IReadOnlyList<TextSegment>? sourceSegments = null;
        if (llmRefineSucceeded)
        {
            var diff = TextDiffHelper.Analyze(beforeRefineText, refinedText);
            if (diff.ExceededLimit)
            {
                notes.Add("長文のため差分未計算です");
            }
            else
            {
                sourceSegments = diff.Segments;
                if (diff.ChangeRatio > 0.30)
                {
                    notes.Add("整形で大きく変わっています。原文と見比べてください");
                }
                else if (diff.HasDeletions && !diff.Segments.Any(s => s.Changed))
                {
                    notes.Add("整形で一部が削除されています");
                }
            }
        }

        // 翻訳ステップ
        TranslationOutcome transOutcome;
        if (!canUseCloudLlm)
        {
            string reason = cfg.LocalOnlyMode ? "ローカル専用モード" : "外部送信未同意";
            transOutcome = new TranslationOutcome(refinedText, false, reason);
        }
        else if (!withinCombinedBudget)
        {
            transOutcome = new TranslationOutcome(refinedText, false, "予算上限");
        }
        else
        {
            if (IsSessionValid(sessionId, ct))
                EmitState("英語に翻訳しています…", isError: false, shortRouteOverride: "翻訳");

            var transOptions = new TranslationOptions(
                UserDictionaryOverride: cfg.UserDictionary,
                SkipBudgetCheck: true,
                LocalOnlyModeOverride: cfg.LocalOnlyMode,
                CloudConsentGrantedOverride: cfg.CloudConsentGranted,
                PreferredProviderOverride: cfg.CloudProvider,
                GroqModelOverride: cfg.GroqLlmModel,
                OpenAiModelOverride: cfg.OpenAiLlmModel,
                GeminiModelOverride: cfg.GeminiLlmModel,
                BudgetCutoffRatioOverride: cutoffRatio,
                TimeoutOverride: TimeSpan.FromMilliseconds(Math.Clamp(cfg.TranslationTimeoutMs, 1000, 15000)));

            transOutcome = await _translationProcessor.ProcessWithOutcomeAsync(refinedText, transOptions, ct).ConfigureAwait(false);
        }

        if (!IsSessionValid(sessionId, ct))
            return;

        string? translationText = null;
        if (transOutcome.Translated && !string.IsNullOrWhiteSpace(transOutcome.FinalText))
        {
            translationText = transOutcome.FinalText;

            if (transOutcome.HasMissingSourceNumbers)
                notes.Add("元文の数字の一部が訳文に見当たりません");
            if (transOutcome.HasJapaneseRemaining)
                notes.Add("訳文に日本語が残っています");

            var missingTerms = TranslationTextProcessor.FindMissingTerms(
                refinedText,
                translationText,
                cfg.CorrectionDictionary,
                cfg.UserDictionary);
            string? missingWarning = TranslationTextProcessor.FormatMissingTermsWarning(missingTerms);
            if (!string.IsNullOrEmpty(missingWarning))
                notes.Add(missingWarning);
        }
        else
        {
            string reason = string.IsNullOrWhiteSpace(transOutcome.SkipOrRejectReason)
                ? "翻訳失敗"
                : transOutcome.SkipOrRejectReason;
            notes.Add($"翻訳を利用できませんでした（{reason}）。日本語のまま送信します");
        }

        string? combinedNote = notes.Count > 0 ? string.Join(" / ", notes) : null;
        var pending = new PendingTranslationData(refinedText, translationText, combinedNote, sourceSegments);

        // I1: 無効化済みセッションでは確認画面へ遷移しない（クリップボードも触らない）
        if (ct.IsCancellationRequested || !_gate.TryEnterConfirming(sessionId, pending))
            return;

        StartConfirmTimeout(sessionId, ConfirmInactivityTimeout);
        EmitState("翻訳を確認してください（Enterで送信 / Escでキャンセル）", isError: false, shortRouteOverride: "翻訳");
    }

    /// <summary>
    /// 翻訳確認画面からの確定請求（Enter / メインショートカット / 画面ボタンの3入口共通）。
    /// I2: 確定請求は最初の await より前に単一ロック内で原子的に完了する。
    /// </summary>
    public async Task ConfirmPendingTranslationAsync(bool useJapanese = false)
    {
        var claim = _gate.TryClaimConfirm(useJapanese);
        if (!claim.Claimed || string.IsNullOrWhiteSpace(claim.TextToCommit))
            return;

        CancellationToken ct;
        bool excludeHistory;
        bool autoPaste;
        lock (_sync)
        {
            CancelConfirmTimeoutUnsafe();
            if (_sessionCts == null || _sessionCts.IsCancellationRequested)
                return;
            ct = _sessionCts.Token;
            excludeHistory = _settings.ExcludeFromClipboardHistory;
            autoPaste = _settings.AutoPasteAfterCopy;
        }

        try
        {
            await CommitFinalTextAsync(claim.SessionId, ct, claim.TextToCommit, excludeHistory, autoPaste).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // クリップボード書込前のキャンセル（何もしない）
        }
    }

    private async Task CommitFinalTextAsync(
        Guid sessionId,
        CancellationToken ct,
        string finalText,
        bool excludeFromHistoryAndCloud,
        bool autoPaste)
    {
        // I3: クリップボード書込成功が不可逆境界。書込成功前は ct キャンセルで止められる。
        (bool copied, string? copyErr, uint clipSeq) result;
        try
        {
            result = await ClipboardWriter.TrySetTextWithRetryAsync(
                finalText,
                excludeFromHistoryAndCloud: excludeFromHistoryAndCloud,
                ct: ct,
                maxAttempts: 5,
                retryDelayMs: 20).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (result.copied)
        {
            // I3: 書込成功後に Esc が入った場合は貼り付けだけを止める
            if (ct.IsCancellationRequested || !_gate.TryCompleteCommit(sessionId, out long hideGen))
                return;

            IntPtr targetHwnd;
            CancellationToken hideToken;
            lock (_sync)
            {
                targetHwnd = _capturedForegroundHwnd;
                _lastFailedCopyText = null;
                hideToken = ResetAutoHideTokenUnsafe();
            }

            EmitState("コピーしました", isError: false, showRetryCopy: false, copyText: finalText, uiStateOverride: "commit");

            if (autoPaste)
            {
                PasteResult pasteResult = await AutoPasteSender.TryPasteToWindowAsync(
                    targetHwnd,
                    SelfWindowHwnd,
                    expectedClipboardSequence: result.clipSeq,
                    expectedClipboardText: finalText,
                    ct: hideToken).ConfigureAwait(false);
                if (!hideToken.IsCancellationRequested && _gate.ShouldAutoHide(hideGen))
                {
                    if (pasteResult.Pasted)
                    {
                        EmitState("貼り付けました", isError: false, showRetryCopy: false, copyText: finalText, uiStateOverride: "commit");
                    }
                    else if (!string.IsNullOrEmpty(pasteResult.DisplayReason))
                    {
                        EmitState($"コピーしました（{pasteResult.DisplayReason}）", isError: false, showRetryCopy: false, copyText: finalText, uiStateOverride: "commit");
                    }
                }
            }

            ScheduleAutoHideWithGeneration(hideToken, hideGen, 1400);
        }
        else
        {
            if (ct.IsCancellationRequested || !_gate.TryFailCommit(sessionId))
                return;

            lock (_sync)
            {
                CancelAutoHideUnsafe();
                _lastFailedCopyText = finalText;
            }

            EmitState(result.copyErr ?? "コピーに失敗しました",
                isError: true, showRetryCopy: true, copyText: finalText, uiStateOverride: "commit");
        }
    }

    public async Task RetryCopyLastFailedAsync()
    {
        string? text;
        bool excludeHistory;
        CancellationToken retryCt;
        lock (_sync)
        {
            text = _lastFailedCopyText;
            if (string.IsNullOrWhiteSpace(text)) return;
            excludeHistory = _settings.ExcludeFromClipboardHistory;
            retryCt = ResetAutoHideTokenUnsafe();
        }

        (bool copied, string? err, uint clipSeq) result;
        try
        {
            result = await ClipboardWriter.TrySetTextWithRetryAsync(
                text,
                excludeFromHistoryAndCloud: excludeHistory,
                ct: retryCt,
                maxAttempts: 5,
                retryDelayMs: 20).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (retryCt.IsCancellationRequested)
            return;

        if (result.copied)
        {
            long hideGen = _gate.ReserveAutoHideGeneration();
            IntPtr targetHwnd;
            bool autoPaste;
            CancellationToken hideToken;
            lock (_sync)
            {
                targetHwnd = _capturedForegroundHwnd;
                autoPaste = _settings.AutoPasteAfterCopy;
                _lastFailedCopyText = null;
                hideToken = ResetAutoHideTokenUnsafe();
            }

            EmitState("コピーしました", isError: false, showRetryCopy: false, copyText: text, uiStateOverride: "commit");

            if (autoPaste)
            {
                PasteResult pasteResult = await AutoPasteSender.TryPasteToWindowAsync(
                    targetHwnd,
                    SelfWindowHwnd,
                    expectedClipboardSequence: result.clipSeq,
                    expectedClipboardText: text,
                    ct: hideToken).ConfigureAwait(false);
                if (!hideToken.IsCancellationRequested && _gate.ShouldAutoHide(hideGen))
                {
                    if (pasteResult.Pasted)
                    {
                        EmitState("貼り付けました", isError: false, showRetryCopy: false, copyText: text, uiStateOverride: "commit");
                    }
                    else if (!string.IsNullOrEmpty(pasteResult.DisplayReason))
                    {
                        EmitState($"コピーしました（{pasteResult.DisplayReason}）", isError: false, showRetryCopy: false, copyText: text, uiStateOverride: "commit");
                    }
                }
            }

            ScheduleAutoHideWithGeneration(hideToken, hideGen, 1400);
        }
        else
        {
            EmitState(result.err ?? "再コピーに失敗しました", isError: true, showRetryCopy: true, copyText: text, uiStateOverride: "commit");
        }
    }

    /// <summary>Esc キャンセル / 非表示化 / リセット / 終了時のセッション無効化（I1, I4）。</summary>
    public void InvalidateCurrentSession(string statusMessage, bool killWorkerIfTranscribing)
    {
        bool wasTranscribing = _gate.Invalidate();
        lock (_sync)
        {
            CancelAutoHideUnsafe();
            CancelConfirmTimeoutUnsafe();
            _recordingFallbackNotice = null;
            try { _sessionCts?.Cancel(); } catch { }
            _sessionCts?.Dispose();
            _sessionCts = null;
        }

        _recorder.CancelAndDiscard();

        if (killWorkerIfTranscribing && wasTranscribing && _workerManager.IsRunning)
        {
            _ = Task.Run(() => _workerManager.ReleaseNow("ユーザーキャンセル"));
        }

        EmitState(statusMessage, isError: false);
    }

    public void HandleDeviceChanged(string reason)
    {
        if (_gate.State == AppState.Recording)
        {
            InvalidateCurrentSession($"マイク構成が変更されたため録音を中断しました ({reason})", killWorkerIfTranscribing: false);
            TrayNotificationRequested?.Invoke("QuickVoice マイク変更", reason, ToolTipIcon.Info);
        }
    }

    private void HandleDeviceFallback(string requestedDeviceName, string actualDeviceName)
    {
        string notice = AudioInputDevices.FormatFallbackNotice(requestedDeviceName, actualDeviceName);
        lock (_sync)
        {
            _recordingFallbackNotice = notice;
        }
    }

    private void HandleCaptureError(string err)
    {
        if (_gate.State == AppState.Recording)
        {
            InvalidateCurrentSession(err, killWorkerIfTranscribing: false);
            TrayNotificationRequested?.Invoke("QuickVoice 録音中断", err, ToolTipIcon.Warning);
        }
    }

    private bool IsSessionValid(Guid sessionId, CancellationToken ct)
    {
        return !ct.IsCancellationRequested && _gate.IsSessionValid(sessionId);
    }

    private void ResetToIdleAndScheduleHide(
        Guid sessionId,
        string message,
        bool isError,
        int hideDelayMs,
        string? uiStateOverride = null)
    {
        if (!_gate.TryResetToIdle(sessionId, out long hideGen))
            return;

        CancellationToken hideToken;
        lock (_sync)
        {
            CancelConfirmTimeoutUnsafe();
            hideToken = hideDelayMs > 0 ? ResetAutoHideTokenUnsafe() : CancellationToken.None;
        }

        EmitState(message, isError, uiStateOverride: uiStateOverride);

        if (hideDelayMs > 0)
            ScheduleAutoHideWithGeneration(hideToken, hideGen, hideDelayMs);
    }

    private void StartConfirmTimeout(Guid sessionId, TimeSpan timeout)
    {
        CancellationToken token;
        lock (_sync)
        {
            CancelConfirmTimeoutUnsafe();
            _confirmTimeoutCts = new CancellationTokenSource();
            token = _confirmTimeoutCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(timeout, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested
                    && _gate.State == AppState.Confirming
                    && _gate.IsSessionValid(sessionId))
                {
                    InvalidateCurrentSession("確認タイムアウトのためキャンセルしました", killWorkerIfTranscribing: false);
                    HideWindowRequested?.Invoke();
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    private void CancelConfirmTimeoutUnsafe()
    {
        try { _confirmTimeoutCts?.Cancel(); } catch { }
        _confirmTimeoutCts?.Dispose();
        _confirmTimeoutCts = null;
    }

    private CancellationToken ResetAutoHideTokenUnsafe()
    {
        CancelAutoHideUnsafe();
        _autoHideCts = new CancellationTokenSource();
        return _autoHideCts.Token;
    }

    private void CancelAutoHideUnsafe()
    {
        try { _autoHideCts?.Cancel(); } catch { }
        _autoHideCts?.Dispose();
        _autoHideCts = null;
    }

    private void ScheduleAutoHideWithGeneration(CancellationToken token, long generation, int delayMs)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                // I5: 発火時にも状態 == Idle かつ世代一致を確認する
                if (!token.IsCancellationRequested && _gate.ShouldAutoHide(generation))
                    HideWindowRequested?.Invoke();
            }
            catch (OperationCanceledException) { }
        });
    }

    private static string? ValidHeaderKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string trimmed = raw.Trim();
        foreach (char c in trimmed)
        {
            if (c < 33 || c > 126) return null;
        }
        return trimmed;
    }

    private string? GetGeminiApiKey() =>
        ValidHeaderKey(_secretStore.GetSecret("gemini_api_key"))
        ?? ValidHeaderKey(Environment.GetEnvironmentVariable("GEMINI_API_KEY"))
        ?? ValidHeaderKey(Environment.GetEnvironmentVariable("GEMINI_API_KEY", EnvironmentVariableTarget.User));

    private (string? ApiKey, string Source) ResolveConfiguredCloudKeyForDiagnostic(SttProviderKind provider)
    {
        switch (provider)
        {
            case SttProviderKind.Gemini:
                string? rawDpapi = _secretStore.GetSecret("gemini_api_key");
                string? validDpapi = ValidHeaderKey(rawDpapi);
                if (validDpapi != null) return (validDpapi, "dpapi");
                if (!string.IsNullOrWhiteSpace(rawDpapi)) return (null, "dpapi_invalid");

                string? envProc = ValidHeaderKey(Environment.GetEnvironmentVariable("GEMINI_API_KEY"));
                if (envProc != null) return (envProc, "env_process");

                string? envUser = ValidHeaderKey(Environment.GetEnvironmentVariable("GEMINI_API_KEY", EnvironmentVariableTarget.User));
                if (envUser != null) return (envUser, "env_user");
                return (null, "none");

            case SttProviderKind.Groq:
                string? groq = _secretStore.GetSecret("groq_api_key");
                return (!string.IsNullOrWhiteSpace(groq) ? groq : null, !string.IsNullOrWhiteSpace(groq) ? "dpapi" : "none");

            case SttProviderKind.OpenAi:
                string? openai = _secretStore.GetSecret("openai_api_key");
                return (!string.IsNullOrWhiteSpace(openai) ? openai : null, !string.IsNullOrWhiteSpace(openai) ? "dpapi" : "none");

            case SttProviderKind.GoogleV2:
                string? gtok = _secretStore.GetSecret("google_access_token");
                return (!string.IsNullOrWhiteSpace(gtok) ? gtok : null, !string.IsNullOrWhiteSpace(gtok) ? "dpapi" : "none");

            default:
                return (null, "none");
        }
    }

    private string? GetLlmApiKey(SttProviderKind provider) => provider switch
    {
        SttProviderKind.Groq => _secretStore.GetSecret("groq_api_key"),
        SttProviderKind.OpenAi => _secretStore.GetSecret("openai_api_key"),
        SttProviderKind.Gemini => GetGeminiApiKey(),
        _ => null
    };

    private ISttEngine? CreateConfiguredCloudEngine()
    {
        AppSettings cfg;
        lock (_sync) cfg = _settings;

        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(cfg.CloudTimeoutMs, 1000, 15000));
        return cfg.CloudProvider switch
        {
            SttProviderKind.Groq when _secretStore.HasSecret("groq_api_key") =>
                new GroqSttEngine(() => _secretStore.GetSecret("groq_api_key"), _httpClient)
                {
                    ModelName = cfg.GroqModel,
                    Timeout = timeout
                },
            SttProviderKind.OpenAi when _secretStore.HasSecret("openai_api_key") =>
                new OpenAiSttEngine(() => _secretStore.GetSecret("openai_api_key"), _httpClient)
                {
                    ModelName = cfg.OpenAiModel,
                    Timeout = timeout
                },
            SttProviderKind.Gemini when !string.IsNullOrWhiteSpace(GetGeminiApiKey()) =>
                new GeminiSttEngine(GetGeminiApiKey, _httpClient)
                {
                    ModelName = cfg.GeminiModel,
                    TranscriptionMode = cfg.GeminiTranscriptionMode,
                    Timeout = timeout
                },
            SttProviderKind.GoogleV2 when _secretStore.HasSecret("google_access_token") && !string.IsNullOrWhiteSpace(cfg.GoogleProjectId) =>
                new GoogleV2SttEngine(() => _secretStore.GetSecret("google_access_token"), _httpClient)
                {
                    ProjectId = cfg.GoogleProjectId,
                    Location = cfg.GoogleLocation,
                    ModelName = cfg.GoogleModel,
                    Timeout = timeout
                },
            _ => null
        };
    }

    private static string GetCloudModelName(AppSettings cfg) => cfg.CloudProvider switch
    {
        SttProviderKind.Groq => cfg.GroqModel,
        SttProviderKind.OpenAi => cfg.OpenAiModel,
        SttProviderKind.Gemini => cfg.GeminiModel,
        SttProviderKind.GoogleV2 => cfg.GoogleModel,
        _ => string.Empty
    };

    public UiStateSnapshot BuildSnapshot(
        string statusMessage,
        bool isError,
        bool showRetryCopy = false,
        string? copyText = null,
        string? uiStateOverride = null,
        string? shortRouteOverride = null)
    {
        GateStateSnapshot gateSnap = _gate.CaptureSnapshot();
        AppSettings cfg;
        string? recordingNotice;
        lock (_sync)
        {
            cfg = _settings;
            recordingNotice = gateSnap.State == AppState.Recording ? _recordingFallbackNotice : null;
        }

        var usage = _budgetGuard.GetSnapshot();
        bool isLocal = cfg.LocalOnlyMode
                    || !cfg.CloudConsentGranted
                    || CreateConfiguredCloudEngine() == null
                    || usage.EstimatedCostJpy >= cfg.MonthlyBudgetJpy;

        string routeLabel = isLocal
            ? (cfg.LocalOnlyMode ? "ローカル専用" : "ローカル")
            : $"クラウド: {cfg.CloudProvider}";

        bool isTranslation = gateSnap.Mode == DictationMode.Translation
                          && gateSnap.State is AppState.Recording or AppState.Transcribing or AppState.Confirming;

        string shortRoute = shortRouteOverride ?? (isTranslation
            ? "翻訳"
            : isLocal
                ? "ローカル"
                : cfg.CloudProvider switch
                {
                    SttProviderKind.Groq => "Groq",
                    SttProviderKind.OpenAi => "OpenAI",
                    SttProviderKind.Gemini => "Gemini",
                    SttProviderKind.GoogleV2 => "Google",
                    _ => "ローカル"
                });

        string uiState = uiStateOverride ?? gateSnap.State switch
        {
            AppState.Recording => "recording",
            AppState.Transcribing => "transcribing",
            AppState.Confirming => "confirm",
            AppState.Commit => "commit",
            _ => isError ? "error" : "idle"
        };

        bool awaitingConfirmation = gateSnap.State == AppState.Confirming;
        PendingTranslationData? pending = awaitingConfirmation ? gateSnap.Pending : null;

        string costLabel = $"今月: ¥{usage.EstimatedCostJpy:F1} / ¥{cfg.MonthlyBudgetJpy:F0} ({usage.CloudRequestCount}回)";
        string hotkeyLabel = FormatHotkey(cfg.HotkeyModifiers, cfg.HotkeyVirtualKey);

        return new UiStateSnapshot(
            Seq: gateSnap.Seq,
            State: gateSnap.State,
            UiState: uiState,
            StatusMessage: statusMessage,
            IsError: isError,
            RouteLabel: routeLabel,
            ShortRouteLabel: shortRoute,
            IsLocalRoute: isLocal,
            CostLabel: costLabel,
            HotkeyLabel: hotkeyLabel,
            MaxSeconds: cfg.MaxRecordingSeconds,
            RecordingElapsedMs: gateSnap.RecordingElapsedMs,
            ShowRetryCopy: showRetryCopy,
            CopyText: copyText,
            KeepResultBox: showRetryCopy,
            SourceText: pending?.SourceText,
            TranslationText: pending?.TranslationText,
            TranslationNote: pending?.TranslationNote,
            IsTranslationMode: isTranslation,
            AwaitingConfirmation: awaitingConfirmation,
            SourceSegments: pending?.SourceSegments,
            RecordingNotice: recordingNotice);
    }

    public void EmitState(
        string statusMessage,
        bool isError,
        bool showRetryCopy = false,
        string? copyText = null,
        string? uiStateOverride = null,
        string? shortRouteOverride = null)
    {
        StateChanged?.Invoke(BuildSnapshot(statusMessage, isError, showRetryCopy, copyText, uiStateOverride, shortRouteOverride));
    }

    public static string FormatHotkey(uint modifiers, uint vk)
    {
        var parts = new List<string>();
        if ((modifiers & NativeMethods.MOD_CONTROL) != 0) parts.Add("Ctrl");
        if ((modifiers & NativeMethods.MOD_ALT) != 0) parts.Add("Alt");
        if ((modifiers & NativeMethods.MOD_SHIFT) != 0) parts.Add("Shift");
        if ((modifiers & NativeMethods.MOD_WIN) != 0) parts.Add("Win");
        parts.Add(((Keys)vk).ToString());
        return string.Join("+", parts);
    }

    private static void ClearBuffer(byte[]? buffer)
    {
        if (buffer != null && buffer.Length > 0)
            Array.Clear(buffer, 0, buffer.Length);
    }

    public void Dispose()
    {
        InvalidateCurrentSession("終了", killWorkerIfTranscribing: true);
        _recorder.Dispose();
        _workerManager.Dispose();
        _httpClient.Dispose();
    }
}
