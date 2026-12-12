using QuickVoice.Core.Audio;
using QuickVoice.Core.Models;
using QuickVoice.Core.Services;
using QuickVoice.Core.Stt;
using QuickVoice.Host.Win32;

namespace QuickVoice.Host.Services;

public sealed record UiStateSnapshot(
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
    bool KeepResultBox
);

/// <summary>
/// §2-6 / §3.3 状態機械（Idle → Recording → Transcribing → Commit → Idle）とセッション管理・競合制御。
/// - 録音開始ごとに一意な SessionId と CancellationTokenSource を発行する。
/// - 無効化（非表示・キャンセル・リセット・経路切替・終了）されたセッションの認識結果は、
///   後から届いても絶対にクリップボードへ書き込まない。
/// - 確定順序は固定: 最終テキスト確定 → ガード検査 → 後処理 → クリップボード書込 → 成功確認 → 非表示。
/// - 録音開始は WebView の準備状態に一切依存しない。
/// </summary>
public sealed class VoiceSessionController : IDisposable
{
    private readonly object _sync = new();
    private readonly WasapiRecorder _recorder;
    private readonly SimpleVad _vad = new();
    private readonly TranscriptGuard _guard = new();
    private readonly LocalRuleTextProcessor _localProcessor = new();
    private readonly DictionaryReplaceProcessor _dictProcessor = new();
    private readonly LlmRefineTextProcessor _llmProcessor;
    private readonly WhisperWorkerManager _workerManager;
    private readonly WhisperServerSttEngine _localEngine;
    private readonly BudgetGuard _budgetGuard;
    private readonly SecretStore _secretStore;
    private readonly HttpClient _httpClient = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly HybridSttOrchestrator _orchestrator;

    private AppSettings _settings;
    private AppState _state = AppState.Idle;
    private Guid _activeSessionId = Guid.Empty;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _autoHideCts;
    private bool _sessionCommitted;
    private DateTime _recordingStartedUtc;
    private string? _lastFailedCopyText;
    private IntPtr _capturedForegroundHwnd = IntPtr.Zero;

    public AppSettings Settings => _settings;
    public AppState State { get { lock (_sync) return _state; } }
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
        _settings = settings;
        _secretStore = secretStore;
        _budgetGuard = budgetGuard;

        _recorder = new WasapiRecorder { MaxDurationSeconds = Math.Clamp(settings.MaxRecordingSeconds, 1, 30) };
        _recorder.LevelChanged += lvl => AudioLevelChanged?.Invoke(lvl);
        _recorder.MaxDurationReached += () => _ = StopAndTranscribeAsync();
        _recorder.CaptureError += err => HandleCaptureError(err);

        _workerManager = new WhisperWorkerManager(settings.WhisperServerPath, settings.WhisperModelPath)
        {
            Threads = settings.WhisperThreads,
            IdleUnloadMinutes = settings.WorkerIdleUnloadMinutes,
            UseGpu = false
        };
        _workerManager.WorkerStateChanged += (_, msg) =>
        {
            if (State == AppState.Idle) EmitState(msg, isError: false);
        };

        _localEngine = new WhisperServerSttEngine(_workerManager, _httpClient);
        _orchestrator = new HybridSttOrchestrator(CreateConfiguredCloudEngine, _localEngine, _budgetGuard, _guard);
        _llmProcessor = new LlmRefineTextProcessor(_budgetGuard, GetLlmApiKey, _httpClient);

        _budgetGuard.BudgetExceeded += usage =>
        {
            TrayNotificationRequested?.Invoke(
                "QuickVoice 予算ガード",
                $"今月のクラウド推定コストが上限（¥{_settings.MonthlyBudgetJpy:F0}）に達したため、ローカル認識へ自動切替しました。",
                ToolTipIcon.Warning);
        };

        ApplySettings(settings);
    }

    public void ApplySettings(AppSettings updated)
    {
        bool routeChanged;
        lock (_sync)
        {
            routeChanged = _settings.LocalOnlyMode != updated.LocalOnlyMode
                        || _settings.CloudProvider != updated.CloudProvider
                        || _settings.CloudConsentGranted != updated.CloudConsentGranted;
            _settings = updated;
        }

        _recorder.MaxDurationSeconds = Math.Clamp(updated.MaxRecordingSeconds, 1, 30);
        _guard.MinDurationSeconds = Math.Clamp(updated.MinRecordingSeconds, 0.1, 2.0);
        _localProcessor.Enabled = updated.EnableLocalPostProcess;
        _localProcessor.RemoveFillers = updated.RemoveFillers;
        _llmProcessor.Enabled = updated.EnableLlmRefine;
        _llmProcessor.LocalOnlyMode = updated.LocalOnlyMode;
        _llmProcessor.CloudConsentGranted = updated.CloudConsentGranted;
        _llmProcessor.PreferredProvider = updated.CloudProvider;
        _llmProcessor.GroqModel = updated.GroqLlmModel;
        _llmProcessor.OpenAiModel = updated.OpenAiLlmModel;
        _llmProcessor.GeminiModel = updated.GeminiLlmModel;
        _llmProcessor.BudgetCutoffRatio = Math.Clamp(updated.LlmBudgetCutoffRatio, 0.10, 0.99);
        _llmProcessor.Timeout = TimeSpan.FromMilliseconds(Math.Clamp(updated.LlmTimeoutMs, 800, 10000));
        _llmProcessor.UserDictionary = updated.UserDictionary ?? string.Empty;
        _budgetGuard.MonthlyBudgetJpy = updated.MonthlyBudgetJpy;
        _budgetGuard.UsdToJpyRate = updated.UsdToJpyRate;

        bool workerPathChanged = !string.Equals(_workerManager.WhisperServerPath, updated.WhisperServerPath, StringComparison.OrdinalIgnoreCase)
                              || !string.Equals(_workerManager.ModelPath, updated.WhisperModelPath, StringComparison.OrdinalIgnoreCase)
                              || _workerManager.Threads != updated.WhisperThreads;

        _workerManager.WhisperServerPath = updated.WhisperServerPath;
        _workerManager.ModelPath = updated.WhisperModelPath;
        _workerManager.Threads = updated.WhisperThreads;
        _workerManager.IdleUnloadMinutes = updated.WorkerIdleUnloadMinutes;

        if (workerPathChanged && _workerManager.IsRunning)
            _workerManager.ReleaseNow("設定変更");

        // 経路切替時は進行中セッションを無効化（§3.3）
        if (routeChanged && State != AppState.Idle)
        {
            InvalidateCurrentSession("経路が切り替わったためセッションをリセットしました", killWorkerIfTranscribing: false);
        }
        else
        {
            EmitState("待機中", isError: false);
        }
    }

    public void ToggleLocalOnlyMode()
    {
        _settings.LocalOnlyMode = !_settings.LocalOnlyMode;
        AppPaths.SaveSettings(_settings);
        InvalidateCurrentSession(_settings.LocalOnlyMode ? "ローカル専用モードに切替ました" : "ハイブリッド（クラウド優先）に切替ました", killWorkerIfTranscribing: false);
    }

    /// <summary>トグル操作（ホットキー / トレイ左クリック / 画面ボタン共通）。</summary>
    public void ToggleRecording(IntPtr foregroundHwnd)
    {
        AppState current;
        lock (_sync) current = _state;

        if (current == AppState.Idle)
        {
            StartRecording(foregroundHwnd);
        }
        else if (current == AppState.Recording)
        {
            _ = StopAndTranscribeAsync();
        }
        // Transcribing / Commit 中のトグル連打は無視（競合防止）
    }

    public void StartRecording(IntPtr foregroundHwnd)
    {
        Guid newSessionId;
        lock (_sync)
        {
            if (_state != AppState.Idle) return;

            CancelAutoHideUnsafe();
            _capturedForegroundHwnd = foregroundHwnd;
            _lastFailedCopyText = null;
            _sessionCommitted = false;
            _activeSessionId = Guid.NewGuid();
            newSessionId = _activeSessionId;
            _sessionCts?.Cancel();
            _sessionCts?.Dispose();
            _sessionCts = new CancellationTokenSource();
            _recordingStartedUtc = DateTime.UtcNow;
            _state = AppState.Recording;
        }

        // 録音受付は WebView の準備状態に依存させない（§2-4）: 先に録音を開始し、同時にウィンドウ表示を要求する
        try
        {
            _recorder.Start();
            if (_settings.PlayStartSound)
            {
                SoftFeedbackSound.PlaySoftStartChime();
            }
            ShowWindowRequested?.Invoke();
            EmitState($"録音中...（最大 {_settings.MaxRecordingSeconds} 秒 / 再押下で認識）", isError: false);
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (_activeSessionId == newSessionId)
                {
                    _activeSessionId = Guid.Empty;
                    _state = AppState.Idle;
                }
            }
            ShowWindowRequested?.Invoke();
            EmitState(ex.Message, isError: true);
            TrayNotificationRequested?.Invoke("QuickVoice 録音エラー", ex.Message, ToolTipIcon.Error);
        }
    }

    public async Task StopAndTranscribeAsync()
    {
        Guid sessionId;
        CancellationToken ct;

        lock (_sync)
        {
            if (_state != AppState.Recording || _activeSessionId == Guid.Empty || _sessionCts == null)
                return;

            sessionId = _activeSessionId;
            ct = _sessionCts.Token;
            _state = AppState.Transcribing;
        }

        EmitState("音声を解析中...", isError: false);

        RecordingStopResult recResult;
        try
        {
            recResult = await Task.Run(() => _recorder.StopAndGetPcm16Mono16k()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (IsSessionValid(sessionId))
            {
                ResetToIdle(sessionId, $"録音停止エラー: {ex.Message}", isError: true);
            }
            return;
        }

        if (!IsSessionValid(sessionId))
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
                if (IsSessionValid(sessionId))
                {
                    ResetToIdle(sessionId, preDecision.RejectReason ?? "音声が検出できませんでした", isError: true, uiStateOverride: "error");
                    ScheduleAutoHide(1400);
                }
                return;
            }

            if (!IsSessionValid(sessionId))
            {
                ClearBuffer(vad.TrimmedPcm16);
                return;
            }

            // 送信前のピーク正規化。VAD と誤爆ガードの判定を変えないよう、必ず判定の後で適用する。
            // 同じバッファを書き換えるので、後段の ClearBuffer によるゼロ埋めもそのまま効く。
            if (_settings.EnableInputNormalize)
                PeakNormalizer.NormalizeInPlace(vad.TrimmedPcm16, _settings.NormalizeTargetDbFs);

            // 2. ハイブリッド STT 実行（クラウド → 失敗/タイムアウト/発話あり空応答時は同一バッファでローカル再認識）
            var sttRequest = new SttRequest(
                SessionId: sessionId,
                Pcm16Mono16k: vad.TrimmedPcm16,
                DurationSeconds: vad.TrimmedDurationSeconds,
                Language: string.IsNullOrWhiteSpace(_settings.Language) ? "ja" : _settings.Language,
                PromptHint: _settings.UserDictionary ?? string.Empty);

            string cloudModel = GetActiveCloudModelName();
            var (sttResult, postDecision) = await _orchestrator.TranscribeWithFallbackAsync(
                sttRequest,
                vad,
                _settings.LocalOnlyMode,
                _settings.CloudConsentGranted,
                cloudModel,
                status =>
                {
                    if (!IsSessionValid(sessionId)) return;
                    string? shortOverride = status.Contains("ローカル", StringComparison.Ordinal) ? "ローカル" : null;
                    EmitState(status, isError: false, shortRouteOverride: shortOverride);
                },
                ct).ConfigureAwait(false);

            ClearBuffer(vad.TrimmedPcm16);

            // 遅延到着チェック: 無効化済みセッションは絶対にクリップボードへ書かない（§3.3）
            if (!IsSessionValid(sessionId))
                return;

            if (!postDecision.Accepted)
            {
                ResetToIdle(sessionId, postDecision.RejectReason ?? "音声が検出できませんでした", isError: true, uiStateOverride: "error");
                ScheduleAutoHide(1400);
                return;
            }

            // 3. 後処理パイプライン: Transcript → [LocalRuleTextProcessor → LlmRefineTextProcessor] → FinalText
            string localText = await _localProcessor.ProcessAsync(sttResult.Text, ct).ConfigureAwait(false);
            _dictProcessor.Rules = _settings.CorrectionDictionary ?? string.Empty;
            localText = await _dictProcessor.ProcessAsync(localText, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(localText))
            {
                ResetToIdle(sessionId, "音声が検出できませんでした", isError: true, uiStateOverride: "error");
                ScheduleAutoHide(1400);
                return;
            }

            string finalText = localText;
            bool handledByGeminiSmart = sttResult.Provider == SttProviderKind.Gemini
                                     && sttResult.ModelName.Contains("transcribe", StringComparison.OrdinalIgnoreCase)
                                     && string.Equals(_settings.GeminiTranscriptionMode, "smart", StringComparison.OrdinalIgnoreCase);
            if (_settings.EnableLlmRefine && !handledByGeminiSmart && !_settings.LocalOnlyMode && _settings.CloudConsentGranted)
            {
                if (IsSessionValid(sessionId))
                    EmitState("文章を軽く整えています...", isError: false,
                        shortRouteOverride: sttResult.Provider == SttProviderKind.LocalWhisper ? "ローカル" : null);
                finalText = await _llmProcessor.ProcessAsync(localText, ct).ConfigureAwait(false);
            }

            if (!IsSessionValid(sessionId))
                return;

            if (string.IsNullOrWhiteSpace(finalText))
            {
                ResetToIdle(sessionId, "音声が検出できませんでした", isError: true, uiStateOverride: "error");
                ScheduleAutoHide(1400);
                return;
            }

            // 4. 確定フェーズ（各セッションで一度だけ実行）
            lock (_sync)
            {
                if (_activeSessionId != sessionId || _sessionCommitted || _sessionCts?.IsCancellationRequested == true)
                    return;

                _sessionCommitted = true;
                _state = AppState.Commit;
            }

            // 確定順序固定: クリップボード書込 → 成功確認 → 確定表示(1400ms) → 自動消滅（§3.3 / motion.md §8）
            var (copied, copyErr) = await ClipboardWriter.TrySetTextWithRetryAsync(
                finalText,
                excludeFromHistoryAndCloud: _settings.ExcludeFromClipboardHistory,
                maxAttempts: 5,
                retryDelayMs: 20).ConfigureAwait(false);

            if (!IsSessionValid(sessionId))
                return;

            if (copied)
            {
                IntPtr targetHwnd;
                bool autoPaste;
                CancellationToken hideToken;
                lock (_sync)
                {
                    targetHwnd = _capturedForegroundHwnd;
                    autoPaste = _settings.AutoPasteAfterCopy;
                    _lastFailedCopyText = null;
                    _activeSessionId = Guid.Empty;
                    _state = AppState.Idle;
                    hideToken = ResetAutoHideTokenUnsafe();
                }

                EmitState("コピーしました", isError: false, showRetryCopy: false, copyText: finalText, uiStateOverride: "commit");

                if (autoPaste)
                {
                    // 元のフォアグラウンドウィンドウへ Ctrl+V を送信。
                    // 貼り付け先がない・失敗時はコピーのみで正常終了し、エラー扱いにしない。
                    bool pasted = await AutoPasteSender.TryPasteToWindowAsync(targetHwnd, SelfWindowHwnd).ConfigureAwait(false);
                    if (pasted && !hideToken.IsCancellationRequested)
                    {
                        EmitState("貼り付けました", isError: false, showRetryCopy: false, copyText: finalText, uiStateOverride: "commit");
                    }
                }

                ScheduleAutoHideWithToken(hideToken, 1400);
            }
            else
            {
                // 最終的に失敗したら結果テキストと「再コピー」ボタンを表示して自動で消さず滞留（§3.3 / states.md）
                lock (_sync)
                {
                    CancelAutoHideUnsafe();
                    _lastFailedCopyText = finalText;
                    _activeSessionId = Guid.Empty;
                    _state = AppState.Idle;
                }
                EmitState(copyErr ?? "コピーに失敗しました",
                    isError: true, showRetryCopy: true, copyText: finalText, uiStateOverride: "commit");
            }
        }
        catch (OperationCanceledException)
        {
            // セッションキャンセル済み（何もしない）
        }
        catch (Exception ex)
        {
            if (IsSessionValid(sessionId))
            {
                ResetToIdle(sessionId, $"認識エラー: {ex.Message}", isError: true, uiStateOverride: "error");
                ScheduleAutoHide(2400);
            }
        }
    }

    public async Task RetryCopyLastFailedAsync()
    {
        string? text;
        lock (_sync) text = _lastFailedCopyText;
        if (string.IsNullOrWhiteSpace(text)) return;

        var (copied, err) = await ClipboardWriter.TrySetTextWithRetryAsync(
            text,
            excludeFromHistoryAndCloud: _settings.ExcludeFromClipboardHistory,
            maxAttempts: 5,
            retryDelayMs: 20).ConfigureAwait(false);

        if (copied)
        {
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
                bool pasted = await AutoPasteSender.TryPasteToWindowAsync(targetHwnd, SelfWindowHwnd).ConfigureAwait(false);
                if (pasted && !hideToken.IsCancellationRequested)
                {
                    EmitState("貼り付けました", isError: false, showRetryCopy: false, copyText: text, uiStateOverride: "commit");
                }
            }

            ScheduleAutoHideWithToken(hideToken, 1400);
        }
        else
        {
            EmitState(err ?? "再コピーに失敗しました", isError: true, showRetryCopy: true, copyText: text, uiStateOverride: "commit");
        }
    }

    /// <summary>Esc キャンセル / 非表示化 / リセット / 終了時のセッション無効化（§3.1, §3.3）。</summary>
    public void InvalidateCurrentSession(string statusMessage, bool killWorkerIfTranscribing)
    {
        bool wasTranscribing;
        lock (_sync)
        {
            CancelAutoHideUnsafe();
            wasTranscribing = _state == AppState.Transcribing;
            _activeSessionId = Guid.Empty;
            _sessionCommitted = true;
            try { _sessionCts?.Cancel(); } catch { }
            _sessionCts?.Dispose();
            _sessionCts = null;
            _state = AppState.Idle;
        }

        _recorder.CancelAndDiscard();

        if (killWorkerIfTranscribing && wasTranscribing && _workerManager.IsRunning)
        {
            // ワーカーが停止に応答しないケースに備え、プロセス終了して再起動可能に戻す（§3.3）
            _ = Task.Run(() => _workerManager.ReleaseNow("ユーザーキャンセル"));
        }

        EmitState(statusMessage, isError: false);
    }

    public void HandleDeviceChanged(string reason)
    {
        if (State == AppState.Recording)
        {
            InvalidateCurrentSession($"マイク構成が変更されたため録音を中断しました ({reason})", killWorkerIfTranscribing: false);
            TrayNotificationRequested?.Invoke("QuickVoice マイク変更", reason, ToolTipIcon.Info);
        }
    }

    private void HandleCaptureError(string err)
    {
        if (State == AppState.Recording)
        {
            InvalidateCurrentSession(err, killWorkerIfTranscribing: false);
            TrayNotificationRequested?.Invoke("QuickVoice 録音中断", err, ToolTipIcon.Warning);
        }
    }

    private bool IsSessionValid(Guid sessionId)
    {
        lock (_sync)
        {
            return sessionId != Guid.Empty
                && _activeSessionId == sessionId
                && (_sessionCts == null || !_sessionCts.IsCancellationRequested);
        }
    }

    private void ResetToIdle(Guid sessionId, string message, bool isError, string? uiStateOverride = null)
    {
        lock (_sync)
        {
            if (_activeSessionId != sessionId) return;
            _activeSessionId = Guid.Empty;
            _state = AppState.Idle;
        }
        EmitState(message, isError, uiStateOverride: uiStateOverride);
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

    private void ScheduleAutoHide(int delayMs)
    {
        CancellationToken token;
        lock (_sync) token = ResetAutoHideTokenUnsafe();
        ScheduleAutoHideWithToken(token, delayMs);
    }

    private void ScheduleAutoHideWithToken(CancellationToken token, int delayMs)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delayMs, token).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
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

    private string? GetLlmApiKey(SttProviderKind provider) => provider switch
    {
        SttProviderKind.Groq => _secretStore.GetSecret("groq_api_key"),
        SttProviderKind.OpenAi => _secretStore.GetSecret("openai_api_key"),
        SttProviderKind.Gemini => GetGeminiApiKey(),
        _ => null
    };

    private ISttEngine? CreateConfiguredCloudEngine()
    {
        var timeout = TimeSpan.FromMilliseconds(Math.Clamp(_settings.CloudTimeoutMs, 1000, 15000));
        return _settings.CloudProvider switch
        {
            SttProviderKind.Groq when _secretStore.HasSecret("groq_api_key") =>
                new GroqSttEngine(() => _secretStore.GetSecret("groq_api_key"), _httpClient)
                {
                    ModelName = _settings.GroqModel,
                    Timeout = timeout
                },
            SttProviderKind.OpenAi when _secretStore.HasSecret("openai_api_key") =>
                new OpenAiSttEngine(() => _secretStore.GetSecret("openai_api_key"), _httpClient)
                {
                    ModelName = _settings.OpenAiModel,
                    Timeout = timeout
                },
            SttProviderKind.Gemini when !string.IsNullOrWhiteSpace(GetGeminiApiKey()) =>
                new GeminiSttEngine(GetGeminiApiKey, _httpClient)
                {
                    ModelName = _settings.GeminiModel,
                    TranscriptionMode = _settings.GeminiTranscriptionMode,
                    Timeout = timeout
                },
            SttProviderKind.GoogleV2 when _secretStore.HasSecret("google_access_token") && !string.IsNullOrWhiteSpace(_settings.GoogleProjectId) =>
                new GoogleV2SttEngine(() => _secretStore.GetSecret("google_access_token"), _httpClient)
                {
                    ProjectId = _settings.GoogleProjectId,
                    Location = _settings.GoogleLocation,
                    ModelName = _settings.GoogleModel,
                    Timeout = timeout
                },
            _ => null
        };
    }

    private string GetActiveCloudModelName() => _settings.CloudProvider switch
    {
        SttProviderKind.Groq => _settings.GroqModel,
        SttProviderKind.OpenAi => _settings.OpenAiModel,
        SttProviderKind.Gemini => _settings.GeminiModel,
        SttProviderKind.GoogleV2 => _settings.GoogleModel,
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
        AppState st;
        double elapsedMs = 0;
        lock (_sync)
        {
            st = _state;
            if (st == AppState.Recording)
                elapsedMs = (DateTime.UtcNow - _recordingStartedUtc).TotalMilliseconds;
        }

        var usage = _budgetGuard.GetSnapshot();
        bool isLocal = _settings.LocalOnlyMode
                    || !_settings.CloudConsentGranted
                    || CreateConfiguredCloudEngine() == null
                    || usage.EstimatedCostJpy >= _settings.MonthlyBudgetJpy;

        string routeLabel = isLocal
            ? (_settings.LocalOnlyMode ? "ローカル専用" : "ローカル")
            : $"クラウド: {_settings.CloudProvider}";

        string shortRoute = shortRouteOverride ?? (isLocal
            ? "ローカル"
            : _settings.CloudProvider switch
            {
                SttProviderKind.Groq => "Groq",
                SttProviderKind.OpenAi => "OpenAI",
                SttProviderKind.Gemini => "Gemini",
                SttProviderKind.GoogleV2 => "Google",
                _ => "ローカル"
            });

        string uiState = uiStateOverride ?? st switch
        {
            AppState.Recording => "recording",
            AppState.Transcribing => "transcribing",
            AppState.Commit => "commit",
            _ => isError ? "error" : "idle"
        };

        string costLabel = $"今月: ¥{usage.EstimatedCostJpy:F1} / ¥{_settings.MonthlyBudgetJpy:F0} ({usage.CloudRequestCount}回)";
        string hotkeyLabel = FormatHotkey(_settings.HotkeyModifiers, _settings.HotkeyVirtualKey);

        return new UiStateSnapshot(
            State: st,
            UiState: uiState,
            StatusMessage: statusMessage,
            IsError: isError,
            RouteLabel: routeLabel,
            ShortRouteLabel: shortRoute,
            IsLocalRoute: isLocal,
            CostLabel: costLabel,
            HotkeyLabel: hotkeyLabel,
            MaxSeconds: _settings.MaxRecordingSeconds,
            RecordingElapsedMs: elapsedMs,
            ShowRetryCopy: showRetryCopy,
            CopyText: copyText,
            KeepResultBox: showRetryCopy);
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
