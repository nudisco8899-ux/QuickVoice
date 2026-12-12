using QuickVoice.Core.Models;

namespace QuickVoice.Core.Services;

public sealed record PendingTranslationData(
    string SourceText,
    string? TranslationText,
    string? TranslationNote,
    IReadOnlyList<TextSegment>? SourceSegments
);

public sealed record SessionStartResult(
    bool Started,
    Guid SessionId,
    DictationMode Mode
);

public sealed record ToggleDecisionResult(
    TapAction Action,
    Guid SessionId,
    DictationMode Mode
);

public sealed record ConfirmClaimResult(
    bool Claimed,
    Guid SessionId,
    string? TextToCommit,
    bool UsedJapanese
);

public sealed record CommitClaimResult(
    bool Claimed,
    Guid SessionId
);

public sealed record GateStateSnapshot(
    long Seq,
    AppState State,
    DictationMode Mode,
    Guid ActiveSessionId,
    PendingTranslationData? Pending,
    double RecordingElapsedMs
);

/// <summary>
/// 録音・認識・確認・確定・無効化・自動非表示世代の競合制御を担う純粋状態ゲート。
/// 不変条件 I1〜I7 を単一ロック内で保証する。
/// </summary>
public sealed class SessionGate
{
    public const int DefaultConfirmLockoutMs = 600;

    private readonly object _sync = new();
    private readonly Func<long> _clockMs;

    private AppState _state = AppState.Idle;
    private DictationMode _mode = DictationMode.Normal;
    private Guid _activeSessionId = Guid.Empty;
    private bool _sessionCommitted;
    private PendingTranslationData? _pending;
    private long _autoHideGeneration;
    private long _snapshotSeq;
    private long _recordingStartedMs;
    private long _lastConfirmClaimMs = long.MinValue;

    public SessionGate(Func<long>? clockMs = null)
    {
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    public AppState State { get { lock (_sync) return _state; } }
    public DictationMode Mode { get { lock (_sync) return _mode; } }
    public Guid ActiveSessionId { get { lock (_sync) return _activeSessionId; } }
    public PendingTranslationData? Pending { get { lock (_sync) return _state == AppState.Confirming ? _pending : null; } }

    /// <summary>
    /// 通常モードで新規セッションを開始する。常に Normal で開始する。
    /// </summary>
    public SessionStartResult BeginSession()
    {
        lock (_sync)
        {
            if (_state != AppState.Idle)
                return new SessionStartResult(false, Guid.Empty, _mode);

            _autoHideGeneration++;
            _activeSessionId = Guid.NewGuid();
            _mode = DictationMode.Normal;
            _sessionCommitted = false;
            _pending = null;
            _recordingStartedMs = _clockMs();
            _state = AppState.Recording;
            return new SessionStartResult(true, _activeSessionId, _mode);
        }
    }

    /// <summary>
    /// 録音デバイス起動成功直後に呼び、ダブルタップ経過時間の起点を更新する。
    /// </summary>
    public void MarkRecordingStarted(Guid sessionId)
    {
        lock (_sync)
        {
            if (_activeSessionId == sessionId && _state == AppState.Recording)
                _recordingStartedMs = _clockMs();
        }
    }

    /// <summary>
    /// 状態・モード・経過時間・確定直後ロックアウトを単一ロック内で評価する。
    /// UpgradeToTranslation の場合はそのまま翻訳モードへ昇格させる。
    /// </summary>
    public ToggleDecisionResult DecideToggle(
        bool doubleTapEnabled,
        int windowMs,
        int confirmLockoutMs = DefaultConfirmLockoutMs)
    {
        lock (_sync)
        {
            long now = _clockMs();
            if (_lastConfirmClaimMs != long.MinValue && (now - _lastConfirmClaimMs) < confirmLockoutMs)
                return new ToggleDecisionResult(TapAction.Ignore, _activeSessionId, _mode);

            double elapsedMs = _state == AppState.Recording ? Math.Max(0, now - _recordingStartedMs) : 0;
            TapAction action = DictationModeDecider.Decide(_state, _mode, elapsedMs, doubleTapEnabled, windowMs);

            if (action == TapAction.UpgradeToTranslation)
            {
                _mode = DictationMode.Translation;
            }

            return new ToggleDecisionResult(action, _activeSessionId, _mode);
        }
    }

    /// <summary>
    /// 録音中の通常セッションを翻訳モードへ昇格させる。
    /// </summary>
    public bool UpgradeToTranslation()
    {
        lock (_sync)
        {
            if (_state != AppState.Recording || _mode != DictationMode.Normal || _activeSessionId == Guid.Empty)
                return false;

            _mode = DictationMode.Translation;
            return true;
        }
    }

    /// <summary>
    /// Recording → Transcribing へ遷移し、セッションIDとモードを確定する。
    /// </summary>
    public bool TryBeginTranscribing(out Guid sessionId, out DictationMode mode)
    {
        lock (_sync)
        {
            if (_state != AppState.Recording || _activeSessionId == Guid.Empty)
            {
                sessionId = Guid.Empty;
                mode = DictationMode.Normal;
                return false;
            }

            sessionId = _activeSessionId;
            mode = _mode;
            _state = AppState.Transcribing;
            return true;
        }
    }

    /// <summary>
    /// 翻訳パイプライン完了後、有効なセッションのみ Confirming 状態へ遷移させる（I1）。
    /// </summary>
    public bool TryEnterConfirming(Guid sessionId, PendingTranslationData pending)
    {
        lock (_sync)
        {
            if (sessionId == Guid.Empty
                || _activeSessionId != sessionId
                || _state != AppState.Transcribing
                || _sessionCommitted)
            {
                return false;
            }

            _pending = pending;
            _state = AppState.Confirming;
            return true;
        }
    }

    /// <summary>
    /// 確認待ちセッションの確定を単一ロック内で原子的に請求する（I2）。
    /// Enter・メインショートカット・画面ボタンが同時に呼ばれても成功は1回のみ。
    /// </summary>
    public ConfirmClaimResult TryClaimConfirm(bool useJapanese = false)
    {
        lock (_sync)
        {
            if (_state != AppState.Confirming
                || _activeSessionId == Guid.Empty
                || _sessionCommitted
                || _pending == null)
            {
                return new ConfirmClaimResult(false, Guid.Empty, null, false);
            }

            bool actualJapanese = useJapanese || string.IsNullOrWhiteSpace(_pending.TranslationText);
            string textToCommit = actualJapanese ? _pending.SourceText : _pending.TranslationText!;
            if (string.IsNullOrWhiteSpace(textToCommit))
            {
                return new ConfirmClaimResult(false, Guid.Empty, null, false);
            }

            Guid claimedId = _activeSessionId;
            _sessionCommitted = true;
            _state = AppState.Commit;
            _pending = null;
            _lastConfirmClaimMs = _clockMs();
            return new ConfirmClaimResult(true, claimedId, textToCommit, actualJapanese);
        }
    }

    /// <summary>
    /// 通常モードの確定を単一ロック内で原子的に請求する（I1, I2）。
    /// </summary>
    public CommitClaimResult TryClaimCommit(Guid sessionId)
    {
        lock (_sync)
        {
            if (sessionId == Guid.Empty
                || _activeSessionId != sessionId
                || _state != AppState.Transcribing
                || _sessionCommitted)
            {
                return new CommitClaimResult(false, Guid.Empty);
            }

            _sessionCommitted = true;
            _state = AppState.Commit;
            return new CommitClaimResult(true, sessionId);
        }
    }

    /// <summary>
    /// クリップボード書込成功後に Commit → Idle へ戻し、自動非表示世代を発行する。
    /// </summary>
    public bool TryCompleteCommit(Guid sessionId, out long autoHideGeneration)
    {
        lock (_sync)
        {
            if (sessionId == Guid.Empty || _activeSessionId != sessionId || _state != AppState.Commit)
            {
                autoHideGeneration = 0;
                return false;
            }

            _activeSessionId = Guid.Empty;
            _mode = DictationMode.Normal;
            _pending = null;
            _state = AppState.Idle;
            autoHideGeneration = ++_autoHideGeneration;
            return true;
        }
    }

    /// <summary>
    /// クリップボード書込失敗後に Idle へ戻す（自動非表示は予約しない）。
    /// </summary>
    public bool TryFailCommit(Guid sessionId)
    {
        lock (_sync)
        {
            if (sessionId == Guid.Empty || _activeSessionId != sessionId)
                return false;

            _activeSessionId = Guid.Empty;
            _mode = DictationMode.Normal;
            _pending = null;
            _state = AppState.Idle;
            _autoHideGeneration++;
            return true;
        }
    }

    /// <summary>
    /// エラー・ガード棄却等でセッションを Idle へ戻し、自動非表示世代を発行する。
    /// </summary>
    public bool TryResetToIdle(Guid sessionId, out long autoHideGeneration)
    {
        lock (_sync)
        {
            if (sessionId == Guid.Empty || _activeSessionId != sessionId)
            {
                autoHideGeneration = 0;
                return false;
            }

            _activeSessionId = Guid.Empty;
            _mode = DictationMode.Normal;
            _pending = null;
            _state = AppState.Idle;
            autoHideGeneration = ++_autoHideGeneration;
            return true;
        }
    }

    /// <summary>
    /// 進行中セッションを完全に無効化する（I1, I4）。
    /// </summary>
    public bool Invalidate()
    {
        lock (_sync)
        {
            bool wasTranscribing = _state == AppState.Transcribing;
            _autoHideGeneration++;
            _activeSessionId = Guid.Empty;
            _sessionCommitted = true;
            _mode = DictationMode.Normal;
            _pending = null;
            _state = AppState.Idle;
            return wasTranscribing;
        }
    }

    public bool IsSessionValid(Guid sessionId)
    {
        lock (_sync)
        {
            return sessionId != Guid.Empty && _activeSessionId == sessionId;
        }
    }

    /// <summary>
    /// 自動非表示用の世代トークンを発行する。
    /// </summary>
    public long ReserveAutoHideGeneration()
    {
        lock (_sync)
        {
            return ++_autoHideGeneration;
        }
    }

    /// <summary>
    /// タイマー発火時に自動非表示してよいか確認する（I5: Idle かつ世代一致のみ許可）。
    /// </summary>
    public bool ShouldAutoHide(long generation)
    {
        lock (_sync)
        {
            return _state == AppState.Idle && _autoHideGeneration == generation;
        }
    }

    /// <summary>
    /// 単調増加する Seq 付きの状態スナップショットを原子的に取得する（I7）。
    /// 確認用本文は Confirming のときだけ非 null となる。
    /// </summary>
    public GateStateSnapshot CaptureSnapshot()
    {
        lock (_sync)
        {
            long seq = ++_snapshotSeq;
            double elapsedMs = _state == AppState.Recording
                ? Math.Max(0, _clockMs() - _recordingStartedMs)
                : 0;
            PendingTranslationData? pending = _state == AppState.Confirming ? _pending : null;
            return new GateStateSnapshot(seq, _state, _mode, _activeSessionId, pending, elapsedMs);
        }
    }
}
