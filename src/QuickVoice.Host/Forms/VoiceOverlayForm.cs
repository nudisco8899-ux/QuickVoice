using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using QuickVoice.Core.Audio;
using QuickVoice.Core.Models;
using QuickVoice.Host.Services;
using QuickVoice.Host.Win32;

namespace QuickVoice.Host.Forms;

public sealed class VoiceOverlayForm : Form
{
    private const int HotkeyToggleId = 0x5156;
    private const int HotkeyEscId = 0x5157;
    private const int HotkeyConfirmEnterId = 0x5158;
    private const int CanvasWidth = 520;
    private const int CanvasHeight = 240;

    private readonly VoiceSessionController _controller;
    private readonly AudioDeviceWatcher _deviceWatcher = new();
    private readonly WebView2 _webView = new();
    private readonly NotifyIcon _trayIcon = new();
    private readonly ContextMenuStrip _trayMenu = new();
    private readonly System.Windows.Forms.Timer _fullscreenCheckTimer = new() { Interval = 15_000 };
    private int _transitionGeneration;
    private TaskCompletionSource<bool>? _readyToShowTcs;
    private TaskCompletionSource<bool>? _leftTcs;
    private bool _lastPrepareHandshakeOk;
    private bool _lastLeaveHandshakeOk;

    private readonly ToolStripMenuItem _miShowHide = new("入力ウィンドウを表示");
    private readonly ToolStripMenuItem _miStopReset = new("録音・認識を停止／リセット");
    private readonly ToolStripMenuItem _miLocalOnly = new("ローカル専用モード") { CheckOnClick = false };
    private readonly ToolStripMenuItem _miStatusInfo = new("状態: 読み込み中...") { Enabled = false };
    private readonly ToolStripMenuItem _miReleaseWorker = new("ローカルワーカーを今すぐ解放");
    private readonly ToolStripMenuItem _miSettings = new("設定...");
    private readonly ToolStripMenuItem _miExit = new("完全終了");

    private readonly uint _wmTaskbarCreated;
    private bool _webViewReady;
    private bool _webViewSuspended;
    private bool _overlayVisible;
    private bool _escHotkeyRegistered;
    private bool _enterHotkeyRegistered;
    private bool _enterHotkeyFailed;
    private long _lastAppliedSeq;
    private bool _allowRealClose;
    private bool _wtsRegistered;
    private UiStateSnapshot? _latestSnapshot;
    private DateTime _lastLevelPushUtc = DateTime.MinValue;
    private Icon? _baseAppIcon;
    private Icon? _currentTrayIcon;

    // ドラッグ移動用（非アクティブのまま移動できるようにしない簡易実装 + 位置保存）
    public bool IsWebViewReady => _webViewReady;
    public bool IsWebViewSuspended => _webViewSuspended;
    public bool IsHotkeyRegistered { get; private set; }
    public int LastHotkeyErrorCode { get; private set; }
    private string? _lastResumeError;
    private readonly SemaphoreSlim _suspendLock = new(1, 1);

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= NativeMethods.WS_EX_NOACTIVATE
                        | NativeMethods.WS_EX_TOPMOST
                        | NativeMethods.WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    private double GlassOpacity => Math.Clamp(_controller.Settings.OverlayOpacityPercent, 60, 100) / 100.0;
    private int FadeDurationMs => Math.Clamp(_controller.Settings.OverlayFadeDurationMs, 0, 400);

    public VoiceOverlayForm(VoiceSessionController controller)
    {
        _controller = controller;
        _wmTaskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");

        Text = "QuickVoice";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(CanvasWidth, CanvasHeight);
        // DWM 透過合成（DwmExtendFrameIntoClientArea）のためクライアント背景は黒（アルファ0）かつ Opacity=1.0 固定
        BackColor = Color.Black;
        Opacity = 1.0;

        _webView.Dock = DockStyle.Fill;
        _webView.DefaultBackgroundColor = Color.Transparent;
        Controls.Add(_webView);

        SetupTray();
        WireControllerEvents();

        _fullscreenCheckTimer.Tick += (_, _) => CheckFullscreenAndReleaseWorker();
        _fullscreenCheckTimer.Start();

        _deviceWatcher.DeviceTopologyChanged += reason =>
            SafeUi(() => _controller.HandleDeviceChanged(reason));
        _deviceWatcher.Start();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _controller.SelfWindowHwnd = Handle;

        // 520×200 固定透明キャンバス（implementation.md §1）：DWM でクライアント領域全体を透過し、OS 枠線も消す
        var margins = new NativeMethods.MARGINS { leftWidth = -1, rightWidth = -1, topHeight = -1, bottomHeight = -1 };
        NativeMethods.DwmExtendFrameIntoClientArea(Handle, ref margins);
        int corner = NativeMethods.DWMWCP_DONOTROUND;
        NativeMethods.DwmSetWindowAttribute(Handle, NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        int borderNone = NativeMethods.DWMWA_COLOR_NONE;
        NativeMethods.DwmSetWindowAttribute(Handle, NativeMethods.DWMWA_BORDER_COLOR, ref borderNone, sizeof(int));

        RegisterConfiguredHotkey(notifyOnFailure: true);
        _wtsRegistered = NativeMethods.WTSRegisterSessionNotification(Handle, NativeMethods.NOTIFY_FOR_THIS_SESSION);

        // 起動後のアイドル時に WebView2 を先行生成（録音の受付はこれに依存させない）
        BeginInvoke(new Action(async () => await InitializeWebViewAsync()));
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_allowRealClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideOverlayAndInvalidate("ウィンドウを閉じたためキャンセルしました");
            return;
        }
        base.OnFormClosing(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == NativeMethods.WM_MOUSEACTIVATE)
        {
            // クリックされても前面アプリからフォーカスを奪わない（§2-5）
            m.Result = (IntPtr)NativeMethods.MA_NOACTIVATE;
            return;
        }

        if (m.Msg == NativeMethods.WM_HOTKEY)
        {
            int id = m.WParam.ToInt32();
            if (id == HotkeyToggleId)
            {
                IntPtr fg = NativeMethods.GetForegroundWindow();
                _controller.ToggleRecording(fg);
                return;
            }
            if (id == HotkeyEscId)
            {
                HandleEscCancel();
                return;
            }
            if (id == HotkeyConfirmEnterId)
            {
                if (_controller.State != AppState.Confirming)
                {
                    UnregisterEnterHotkey();
                    return;
                }
                _ = _controller.ConfirmPendingTranslationAsync(useJapanese: false);
                return;
            }
        }

        if (m.Msg == NativeMethods.WM_WTSSESSION_CHANGE)
        {
            int reason = m.WParam.ToInt32();
            if (reason == NativeMethods.WTS_SESSION_LOCK)
            {
                // PC ロック時にローカルワーカーを即時解放（§2-7）
                _ = Task.Run(() => _controller.WorkerManager.ReleaseNow("PCロック"));
            }
        }
        else if (m.Msg == NativeMethods.WM_POWERBROADCAST)
        {
            int powerEvent = m.WParam.ToInt32();
            if (powerEvent is NativeMethods.PBT_APMSUSPEND
                or NativeMethods.PBT_APMRESUMEAUTOMATIC
                or NativeMethods.PBT_APMRESUMESUSPEND)
            {
                // スリープ／復帰時にローカルワーカーを即時解放（§2-7）
                _ = Task.Run(() => _controller.WorkerManager.ReleaseNow("スリープ/復帰"));
            }
        }
        else if (m.Msg == NativeMethods.WM_DPICHANGED && _overlayVisible)
        {
            BeginInvoke(new Action(ClampWindowToWorkArea));
        }
        else if (_wmTaskbarCreated != 0 && (uint)m.Msg == _wmTaskbarCreated)
        {
            // Explorer 再起動後にトレイアイコンを自動復帰（§4）
            _trayIcon.Visible = false;
            _trayIcon.Visible = true;
        }

        base.WndProc(ref m);
    }

    private void SetupTray()
    {
        _miShowHide.Click += (_, _) =>
        {
            if (_overlayVisible)
                HideOverlayAndInvalidate("非表示化しました");
            else
                ShowOverlayNoActivate();
        };

        _miStopReset.Click += (_, _) =>
        {
            _controller.InvalidateCurrentSession("停止・リセットしました", killWorkerIfTranscribing: true);
            HideOverlayOnly();
        };

        _miLocalOnly.Click += (_, _) => _controller.ToggleLocalOnlyMode();
        _miReleaseWorker.Click += (_, _) => _ = Task.Run(() => _controller.WorkerManager.ReleaseNow("手動解放"));
        _miSettings.Click += (_, _) => OpenSettingsDialog();
        _miExit.Click += (_, _) => ExitCompletely();

        _trayMenu.Items.AddRange(new ToolStripItem[]
        {
            _miShowHide,
            _miStopReset,
            new ToolStripSeparator(),
            _miLocalOnly,
            _miStatusInfo,
            _miReleaseWorker,
            new ToolStripSeparator(),
            _miSettings,
            new ToolStripSeparator(),
            _miExit
        });

        _trayIcon.ContextMenuStrip = _trayMenu;
        _trayIcon.Text = "QuickVoice (待機中)";
        _baseAppIcon = LoadBaseAppIcon();
        if (_baseAppIcon != null)
            Icon = _baseAppIcon;
        UpdateTrayIconVisual(AppState.Idle, _controller.Settings.LocalOnlyMode);

        _trayIcon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                IntPtr fg = NativeMethods.GetForegroundWindow();
                _controller.ToggleRecording(fg);
            }
        };

        _trayIcon.Visible = true;
    }

    private void WireControllerEvents()
    {
        _controller.StateChanged += snap => SafeUi(() => ApplyUiSnapshot(snap));
        _controller.AudioLevelChanged += level =>
        {
            var now = DateTime.UtcNow;
            if ((now - _lastLevelPushUtc).TotalMilliseconds < 28) return; // 30Hz 以上（約 35Hz）で送信（implementation.md §4）
            _lastLevelPushUtc = now;
            SafeUi(() => PushAudioLevelToWebView(level));
        };
        _controller.ShowWindowRequested += () => SafeUi(ShowOverlayNoActivate);
        _controller.HideWindowRequested += () => SafeUi(HideOverlayOnly);
        _controller.TrayNotificationRequested += (title, msg, icon) =>
            SafeUi(() => _trayIcon.ShowBalloonTip(4000, title, msg, icon));
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.WebView2UserDataDirectory);
            var env = await CoreWebView2Environment.CreateAsync(null, AppPaths.WebView2UserDataDirectory);
            await _webView.EnsureCoreWebView2Async(env);

            var core = _webView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;

            core.WebMessageReceived += (_, args) =>
            {
                HandleWebMessage(args.TryGetWebMessageAsString());
            };

            core.NavigationCompleted += async (_, _) =>
            {
                _webViewReady = true;
                PushAppearanceToWebView();
                if (_overlayVisible)
                {
                    // 録音開始が先行していた場合は、そのままアニメーション付きで追いつく
                    await ShowOverlayWithHandshakeAsync(_transitionGeneration);
                }
                else
                {
                    if (_latestSnapshot != null)
                        PushStateToWebView(_latestSnapshot);
                    await SuspendWebViewAsync();
                }
            };

            string htmlPath = Path.Combine(AppContext.BaseDirectory, "ui", "index.html");
            if (File.Exists(htmlPath))
            {
                core.Navigate(new Uri(htmlPath).AbsoluteUri);
            }
            else
            {
                core.NavigateToString("<html><body style='background:#14171f;color:#eee;font-family:sans-serif;padding:12px;'>QuickVoice UI が見つかりません</body></html>");
            }
        }
        catch (Exception ex)
        {
            _trayIcon.ShowBalloonTip(5000, "QuickVoice WebView2 エラー",
                $"WebView2 初期化に失敗しました（録音ホットキーは引き続き利用可能です）: {ex.Message}", ToolTipIcon.Warning);
        }
    }

    public async Task<bool> SuspendWebViewAsync()
    {
        if (!_webViewReady || _webView.CoreWebView2 == null)
            return false;

        await _suspendLock.WaitAsync();
        try
        {
            if (_overlayVisible) return false;
            if (_webView.CoreWebView2.IsSuspended)
            {
                _webViewSuspended = true;
                return true;
            }
            PushVisibilityToWebView(false);
            _webView.Visible = false;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                await Task.Delay(attempt == 0 ? 60 : 120);
                if (_overlayVisible) return false;
                bool ok = await _webView.CoreWebView2.TrySuspendAsync();
                if (ok || _webView.CoreWebView2.IsSuspended)
                {
                    _webViewSuspended = true;
                    return true;
                }
            }
            _webViewSuspended = _webView.CoreWebView2.IsSuspended;
            return _webViewSuspended;
        }
        catch
        {
            return false;
        }
        finally
        {
            _suspendLock.Release();
        }
    }

    public void ResumeWebView()
    {
        if (!_webViewReady || _webView.CoreWebView2 == null) return;
        try
        {
            _webView.Visible = true;
            if (_webViewSuspended || _webView.CoreWebView2.IsSuspended)
            {
                _webView.CoreWebView2.Resume();
                _webViewSuspended = false;
                _lastResumeError = null;
            }
            PushVisibilityToWebView(true);
            if (_latestSnapshot != null)
                PushStateToWebView(_latestSnapshot);
        }
        catch (Exception ex)
        {
            _lastResumeError = ex.Message;
            Debug.WriteLine($"WebView2 Resume error: {ex.Message}");
        }
    }

    public void ShowOverlayNoActivate()
    {
        if (!IsHandleCreated) CreateHandle();

        int gen = ++_transitionGeneration;
        _leftTcs?.TrySetResult(false);
        _overlayVisible = true;
        _miShowHide.Text = "入力ウィンドウを隠す";

        PositionBottomCenter();
        RegisterEscHotkey();
        SyncEnterHotkey();
        _ = ShowOverlayWithHandshakeAsync(gen);
    }

    /// <summary>
    /// implementation.md §2: 表示より先にアニメーションを始める。
    /// 1. Resume() → 2. {type:"prepare"} → 3. ready-to-show 待ち(最大300ms) → 4. ShowNoActivate → 5. {type:"enter"}
    /// </summary>
    private async Task ShowOverlayWithHandshakeAsync(int gen)
    {
        if (gen != _transitionGeneration || !_overlayVisible) return;

        bool alreadyVisible = base.Visible;
        ResumeWebView();

        if (!alreadyVisible && _webViewReady && _webView.CoreWebView2 != null)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _readyToShowTcs = tcs;

            string preparePayload = JsonSerializer.Serialize(new
            {
                type = "prepare",
                state = "idle",
                fadeMs = FadeDurationMs,
                glassOpacity = GlassOpacity,
                hotkeyLabel = VoiceSessionController.FormatHotkey(_controller.Settings.HotkeyModifiers, _controller.Settings.HotkeyVirtualKey),
                routeLabel = _latestSnapshot?.ShortRouteLabel ?? "Groq"
            });
            try
            {
                _ = _webView.CoreWebView2.ExecuteScriptAsync($"window.qvUpdate && window.qvUpdate({preparePayload});");
            }
            catch { }

            var completed = await Task.WhenAny(tcs.Task, Task.Delay(300));
            _lastPrepareHandshakeOk = completed == tcs.Task && tcs.Task.Result;
            if (ReferenceEquals(_readyToShowTcs, tcs)) _readyToShowTcs = null;
        }
        else
        {
            _lastPrepareHandshakeOk = alreadyVisible;
        }

        if (gen != _transitionGeneration || !_overlayVisible) return;

        // 1フレーム目が opacity:0 の準備完了後に非アクティブ表示
        _webView.Visible = true;
        NativeMethods.ShowWindow(Handle, NativeMethods.SW_SHOWNOACTIVATE);
        base.Visible = true;

        if (_webViewReady && _webView.CoreWebView2 != null)
        {
            var snap = _latestSnapshot;
            string enterPayload = BuildWebStatePayload("enter", snap);
            try
            {
                _ = _webView.CoreWebView2.ExecuteScriptAsync($"window.qvUpdate && window.qvUpdate({enterPayload});");
            }
            catch { }
        }
    }

    public void HideOverlayOnly()
    {
        int gen = ++_transitionGeneration;
        _readyToShowTcs?.TrySetResult(false);
        _overlayVisible = false;
        _miShowHide.Text = "入力ウィンドウを表示";
        UnregisterEscHotkey();
        UnregisterEnterHotkey();

        // I4: オーバーレイ非表示のとき状態は必ず Idle にする
        if (_controller.State != AppState.Idle)
        {
            _controller.InvalidateCurrentSession("非表示化しました", killWorkerIfTranscribing: true);
        }

        if (!base.Visible)
        {
            CompleteHideImmediate();
            return;
        }

        _ = HideOverlayWithHandshakeAsync(gen);
    }

    private async Task HideOverlayWithHandshakeAsync(int gen)
    {
        if (_webViewReady && !_webViewSuspended && _webView.CoreWebView2 != null)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _leftTcs = tcs;

            string leavePayload = JsonSerializer.Serialize(new
            {
                type = "leave",
                fadeMs = FadeDurationMs
            });
            try
            {
                _ = _webView.CoreWebView2.ExecuteScriptAsync($"window.qvUpdate && window.qvUpdate({leavePayload});");
            }
            catch { }

            int timeoutMs = Math.Max(320, FadeDurationMs + 180);
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
            _lastLeaveHandshakeOk = completed == tcs.Task && tcs.Task.Result;
            if (ReferenceEquals(_leftTcs, tcs)) _leftTcs = null;
        }
        else
        {
            _lastLeaveHandshakeOk = false;
        }

        if (gen != _transitionGeneration || _overlayVisible) return;
        CompleteHideImmediate();
    }

    private void CompleteHideImmediate()
    {
        if (_overlayVisible) return;

        PushVisibilityToWebView(false);
        _webView.Visible = false;

        if (IsHandleCreated)
        {
            NativeMethods.ShowWindow(Handle, NativeMethods.SW_HIDE);
            base.Visible = false;
        }

        _ = SuspendWebViewAsync();
    }

    public void HideOverlayAndInvalidate(string reason)
    {
        _controller.InvalidateCurrentSession(reason, killWorkerIfTranscribing: true);
        HideOverlayOnly();
    }

    private void HandleEscCancel()
    {
        _controller.InvalidateCurrentSession("キャンセルしました (Esc)", killWorkerIfTranscribing: true);
        HideOverlayOnly();
    }

    private void HandleWebMessage(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            string action = doc.RootElement.TryGetProperty("action", out var a) ? (a.GetString() ?? "") : "";
            switch (action)
            {
                case "ready":
                    PushAppearanceToWebView();
                    if (_latestSnapshot != null) PushStateToWebView(_latestSnapshot);
                    break;
                case "ready-to-show":
                    _readyToShowTcs?.TrySetResult(true);
                    break;
                case "left":
                    _leftTcs?.TrySetResult(true);
                    break;
                case "toggle":
                    _controller.ToggleRecording(_controller.CapturedForegroundHwnd);
                    break;
                case "cancel":
                    _controller.InvalidateCurrentSession("キャンセルしました", killWorkerIfTranscribing: true);
                    HideOverlayOnly();
                    break;
                case "hide":
                    HideOverlayAndInvalidate("非表示化しました");
                    break;
                case "openSettings":
                    OpenSettingsDialog();
                    break;
                case "retryCopy":
                    _ = _controller.RetryCopyLastFailedAsync();
                    break;
                case "confirm":
                    _ = _controller.ConfirmPendingTranslationAsync(useJapanese: false);
                    break;
                case "confirmJapanese":
                    _ = _controller.ConfirmPendingTranslationAsync(useJapanese: true);
                    break;
            }
        }
        catch { }
    }

    private void ApplyUiSnapshot(UiStateSnapshot snap)
    {
        // I7: 古い Seq のスナップショットを破棄する
        if (snap.Seq <= _lastAppliedSeq) return;
        _lastAppliedSeq = snap.Seq;

        _latestSnapshot = snap;
        _miLocalOnly.Checked = _controller.Settings.LocalOnlyMode;
        _miStatusInfo.Text = $"{snap.RouteLabel} | {snap.CostLabel}";
        _miReleaseWorker.Enabled = _controller.WorkerManager.IsRunning;

        string stateLabel = snap.State switch
        {
            AppState.Recording => snap.IsTranslationMode ? "翻訳録音中" : "録音中",
            AppState.Transcribing => snap.IsTranslationMode ? "翻訳中" : "認識中",
            AppState.Confirming => "翻訳確認待ち",
            AppState.Commit => "確定",
            _ => "待機中"
        };
        string trayTip = $"QuickVoice - {snap.RouteLabel} ({stateLabel})";
        _trayIcon.Text = trayTip.Length <= 63 ? trayTip : trayTip[..63];
        UpdateTrayIconVisual(snap.State, snap.IsLocalRoute);

        // I6: Enter ホットキーはライブの State == Confirming かつ表示中のときだけ登録する
        SyncEnterHotkey();

        // ウィンドウサイズは 520×240 固定のまま（リサイズしない）
        if (_overlayVisible)
            PushStateToWebView(snap);
    }

    private string BuildWebStatePayload(string type, UiStateSnapshot? snap)
    {
        bool isConfirming = snap != null && snap.State == AppState.Confirming && snap.AwaitingConfirmation;
        string status = snap?.StatusMessage ?? "";
        if (isConfirming && _enterHotkeyFailed)
        {
            status = "翻訳を確認してください（ボタンで送信 / Escでキャンセル）";
        }

        object? segmentsPayload = isConfirming && snap?.SourceSegments != null
            ? snap.SourceSegments.Select(s => new { text = s.Text, changed = s.Changed }).ToArray()
            : null;

        return JsonSerializer.Serialize(new
        {
            type,
            seq = snap?.Seq ?? 0,
            state = snap?.UiState ?? "idle",
            status,
            isError = snap?.IsError ?? false,
            routeLabel = snap?.ShortRouteLabel ?? "Groq",
            isLocal = snap?.IsLocalRoute ?? false,
            costLabel = snap?.CostLabel ?? "",
            hotkeyLabel = snap?.HotkeyLabel ?? VoiceSessionController.FormatHotkey(_controller.Settings.HotkeyModifiers, _controller.Settings.HotkeyVirtualKey),
            maxSeconds = snap?.MaxSeconds ?? _controller.Settings.MaxRecordingSeconds,
            elapsedMs = snap?.RecordingElapsedMs ?? 0,
            showRetryCopy = snap?.ShowRetryCopy ?? false,
            copyText = snap?.CopyText,
            keepResultBox = snap?.KeepResultBox ?? false,
            sourceText = isConfirming ? snap?.SourceText : null,
            translationText = isConfirming ? snap?.TranslationText : null,
            translationNote = isConfirming ? snap?.TranslationNote : null,
            isTranslationMode = snap?.IsTranslationMode ?? false,
            awaitingConfirmation = isConfirming,
            sourceSegments = segmentsPayload,
            recordingNotice = snap?.State == AppState.Recording ? snap.RecordingNotice : null,
            fadeMs = FadeDurationMs,
            glassOpacity = GlassOpacity
        });
    }

    private void PushStateToWebView(UiStateSnapshot snap)
    {
        if (!_webViewReady || _webViewSuspended || _webView.CoreWebView2 == null) return;
        try
        {
            string payload = BuildWebStatePayload("state", snap);
            _ = _webView.CoreWebView2.ExecuteScriptAsync($"window.qvUpdate && window.qvUpdate({payload});");
        }
        catch { }
    }

    private void PushAppearanceToWebView()
    {
        if (!_webViewReady || _webViewSuspended || _webView.CoreWebView2 == null) return;
        try
        {
            string payload = JsonSerializer.Serialize(new
            {
                type = "appearance",
                fadeMs = FadeDurationMs,
                glassOpacity = GlassOpacity,
                hotkeyLabel = VoiceSessionController.FormatHotkey(_controller.Settings.HotkeyModifiers, _controller.Settings.HotkeyVirtualKey)
            });
            _ = _webView.CoreWebView2.ExecuteScriptAsync($"window.qvUpdate && window.qvUpdate({payload});");
        }
        catch { }
    }

    private void PushVisibilityToWebView(bool visible)
    {
        if (!_webViewReady || _webView.CoreWebView2 == null) return;
        try
        {
            string payload = JsonSerializer.Serialize(new { type = "visibility", visible });
            _ = _webView.CoreWebView2.ExecuteScriptAsync($"window.qvUpdate && window.qvUpdate({payload});");
        }
        catch { }
    }

    private void PushAudioLevelToWebView(double level)
    {
        if (!_overlayVisible || !_webViewReady || _webViewSuspended || _webView.CoreWebView2 == null) return;
        try
        {
            string payload = JsonSerializer.Serialize(new { type = "level", level });
            _ = _webView.CoreWebView2.ExecuteScriptAsync($"window.qvUpdate && window.qvUpdate({payload});");
        }
        catch { }
    }

    /// <summary>カーソルがあるモニターの作業領域の下中央に固定配置する（states.md / implementation.md §1）。</summary>
    private void PositionBottomCenter()
    {
        Screen targetScreen = Screen.FromPoint(Cursor.Position);
        Rectangle area = targetScreen.WorkingArea;

        // 内側の .dock { bottom: 24px } と合わせて .shell の下辺が作業領域下端から厳密に 32px 上になる
        int x = area.Left + (area.Width - Width) / 2;
        int y = area.Bottom - Height - 8;
        Location = new Point(x, y);
    }

    private void ClampWindowToWorkArea() => PositionBottomCenter();

    private void RegisterConfiguredHotkey(bool notifyOnFailure)
    {
        if (!IsHandleCreated) return;
        NativeMethods.UnregisterHotKey(Handle, HotkeyToggleId);

        uint mods = _controller.Settings.HotkeyModifiers | NativeMethods.MOD_NOREPEAT;
        uint vk = _controller.Settings.HotkeyVirtualKey;
        IsHotkeyRegistered = NativeMethods.RegisterHotKey(Handle, HotkeyToggleId, mods, vk);
        LastHotkeyErrorCode = IsHotkeyRegistered ? 0 : System.Runtime.InteropServices.Marshal.GetLastWin32Error();

        if (!IsHotkeyRegistered && notifyOnFailure)
        {
            string hk = VoiceSessionController.FormatHotkey(_controller.Settings.HotkeyModifiers, vk);
            _trayIcon.ShowBalloonTip(6000, "QuickVoice ホットキー登録失敗",
                $"ホットキー ({hk}) は他アプリと競合しているため登録できませんでした。設定画面から変更してください。",
                ToolTipIcon.Warning);
        }
    }

    private void RegisterEscHotkey()
    {
        if (!IsHandleCreated || _escHotkeyRegistered) return;
        _escHotkeyRegistered = NativeMethods.RegisterHotKey(Handle, HotkeyEscId, NativeMethods.MOD_NOREPEAT, NativeMethods.VK_ESCAPE);
    }

    private void UnregisterEscHotkey()
    {
        if (!IsHandleCreated || !_escHotkeyRegistered) return;
        NativeMethods.UnregisterHotKey(Handle, HotkeyEscId);
        _escHotkeyRegistered = false;
    }

    private void SyncEnterHotkey()
    {
        if (!IsHandleCreated) return;
        bool shouldRegister = _overlayVisible && _controller.State == AppState.Confirming;
        if (shouldRegister)
        {
            if (!_enterHotkeyRegistered)
            {
                _enterHotkeyRegistered = NativeMethods.RegisterHotKey(Handle, HotkeyConfirmEnterId, NativeMethods.MOD_NOREPEAT, NativeMethods.VK_RETURN);
                _enterHotkeyFailed = !_enterHotkeyRegistered;
            }
        }
        else
        {
            UnregisterEnterHotkey();
        }
    }

    private void UnregisterEnterHotkey()
    {
        if (IsHandleCreated && _enterHotkeyRegistered)
        {
            NativeMethods.UnregisterHotKey(Handle, HotkeyConfirmEnterId);
        }
        _enterHotkeyRegistered = false;
        _enterHotkeyFailed = false;
    }

    private void CheckFullscreenAndReleaseWorker()
    {
        if (_controller.State == AppState.Idle && _controller.WorkerManager.IsRunning)
        {
            if (NativeMethods.IsFullscreenAppActive())
            {
                _ = Task.Run(() => _controller.WorkerManager.ReleaseNow("全画面アプリ検出"));
            }
        }
    }

    private void OpenSettingsDialog()
    {
        if (_controller.State is AppState.Transcribing or AppState.Confirming)
        {
            _controller.InvalidateCurrentSession("設定を開いたためセッションをキャンセルしました", killWorkerIfTranscribing: true);
        }

        UnregisterEscHotkey();
        UnregisterEnterHotkey();
        using var dlg = new SettingsForm(_controller.Settings, _controller.SecretStore, _controller.BudgetGuard);
        if (dlg.ShowDialog() == DialogResult.OK)
        {
            _controller.ApplySettings(dlg.UpdatedSettings);
            RegisterConfiguredHotkey(notifyOnFailure: true);
            PushAppearanceToWebView();
        }
        if (_overlayVisible)
        {
            RegisterEscHotkey();
            SyncEnterHotkey();
        }
    }

    public void ExitCompletely()
    {
        _allowRealClose = true;
        _fullscreenCheckTimer.Stop();
        _controller.InvalidateCurrentSession("完全終了", killWorkerIfTranscribing: true);
        _trayIcon.Visible = false;
        Close();
        Application.Exit();
    }

    private static Icon? LoadBaseAppIcon()
    {
        try
        {
            using var stream = typeof(VoiceOverlayForm).Assembly.GetManifestResourceStream("QuickVoice.Host.app.ico");
            if (stream != null)
                return new Icon(stream);
        }
        catch { }

        try
        {
            string exePath = Application.ExecutablePath;
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                return Icon.ExtractAssociatedIcon(exePath);
        }
        catch { }

        return null;
    }

    private void UpdateTrayIconVisual(AppState state, bool isLocal)
    {
        var oldDynamicIcon = _currentTrayIcon;

        // 待機中は app.ico をそのまま表示する
        if (_baseAppIcon != null && state == AppState.Idle)
        {
            _trayIcon.Icon = _baseAppIcon;
            _currentTrayIcon = null;
            oldDynamicIcon?.Dispose();
            return;
        }

        Color badgeColor = state switch
        {
            AppState.Recording => Color.FromArgb(239, 68, 68),
            AppState.Transcribing => Color.FromArgb(245, 158, 11),
            AppState.Confirming => Color.FromArgb(56, 189, 248),
            AppState.Commit => Color.FromArgb(34, 197, 94),
            _ => isLocal ? Color.FromArgb(16, 185, 129) : Color.FromArgb(59, 130, 246)
        };

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.Clear(Color.Transparent);

            if (_baseAppIcon != null)
            {
                using var baseIconSized = new Icon(_baseAppIcon, new Size(32, 32));
                g.DrawIcon(baseIconSized, new Rectangle(0, 0, 32, 32));

                // 録音中・認識中・確定時は app.ico の右下に小さな状態ドットを重ねる
                using var ringBrush = new SolidBrush(Color.FromArgb(240, 20, 23, 31));
                g.FillEllipse(ringBrush, 18, 18, 13, 13);
                using var dotBrush = new SolidBrush(badgeColor);
                g.FillEllipse(dotBrush, 20, 20, 9, 9);
            }
            else
            {
                using var bgBrush = new SolidBrush(badgeColor);
                g.FillEllipse(bgBrush, 2, 2, 28, 28);
            }
        }

        IntPtr hIcon = bmp.GetHicon();
        _currentTrayIcon = (Icon)Icon.FromHandle(hIcon).Clone();
        DestroyIcon(hIcon);
        _trayIcon.Icon = _currentTrayIcon;
        oldDynamicIcon?.Dispose();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private void SafeUi(Action action)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(action); } catch { }
        }
        else
        {
            action();
        }
    }

    /// <summary>
    /// M0-5 / M2 自動セルフテスト: 非アクティブ表示・RegisterHotKey・WebView2 TrySuspend/Resume・常駐RAM計測を検証。
    /// </summary>
    public async Task<string> RunSelfTestAsync()
    {
        var sb = new System.Text.StringBuilder();
        var sw = Stopwatch.StartNew();

        // WebView2 初期化待ち（最大10秒）
        while (!_webViewReady && sw.ElapsedMilliseconds < 10_000)
            await Task.Delay(100);

        sb.AppendLine($"WebView2Ready={_webViewReady} ({sw.ElapsedMilliseconds}ms)");
        sb.AppendLine($"RegisterHotKey={IsHotkeyRegistered} (Win32Error={LastHotkeyErrorCode}, Hotkey={VoiceSessionController.FormatHotkey(_controller.Settings.HotkeyModifiers, _controller.Settings.HotkeyVirtualKey)})");

        // 初期休止確認
        bool initSuspended = await SuspendWebViewAsync();
        sb.AppendLine($"InitialTrySuspend={initSuspended} (CoreIsSuspended={_webView.CoreWebView2?.IsSuspended})");

        // 非アクティブ表示＋prepare/enter ハンドシェイク検証（implementation.md §1, §2）
        IntPtr fgBefore = NativeMethods.GetForegroundWindow();
        ShowOverlayNoActivate();
        await Task.Delay(450);
        IntPtr fgAfter = NativeMethods.GetForegroundWindow();
        bool focusStolen = fgAfter == Handle && fgBefore != Handle;
        sb.AppendLine($"CanvasSize={ClientSize.Width}x{ClientSize.Height}");
        sb.AppendLine($"WebViewTransparentBg={_webView.DefaultBackgroundColor.A == 0}");
        sb.AppendLine($"FormOpacityFixed={Opacity:F2} (GlassAlpha={GlassOpacity:F2}, FadeMs={FadeDurationMs})");
        sb.AppendLine($"PrepareHandshakeReady={_lastPrepareHandshakeOk}");
        sb.AppendLine($"NoActivateFocusPreserved={!focusStolen} (before=0x{fgBefore:X}, after=0x{fgAfter:X}, self=0x{Handle:X})");
        sb.AppendLine($"ResumedOnShow={!_webViewSuspended} (CoreIsSuspended={_webView.CoreWebView2?.IsSuspended}, ResumeErr={_lastResumeError ?? "none"})");

        // 消滅 leave/left ハンドシェイク＋再休止検証
        HideOverlayOnly();
        await Task.Delay(Math.Max(420, FadeDurationMs + 260));
        bool hiddenAfterLeave = !base.Visible;
        bool reSuspended = await SuspendWebViewAsync();
        sb.AppendLine($"LeaveHandshakeLeft={_lastLeaveHandshakeOk}");
        sb.AppendLine($"HiddenAfterLeave={hiddenAfterLeave}");
        sb.AppendLine($"ReSuspendedOnHide={reSuspended} (CoreIsSuspended={_webView.CoreWebView2?.IsSuspended})");

        // 自動ペースト・LLM整文・開始音安全性検証
        bool noTargetPaste = (await AutoPasteSender.TryPasteToWindowAsync(IntPtr.Zero, Handle)).Pasted;
        sb.AppendLine($"AutoPasteDefaultOn={_controller.Settings.AutoPasteAfterCopy}");
        sb.AppendLine($"AutoPasteInputStructSize={AutoPasteSender.InputStructSize}");
        sb.AppendLine($"AutoPasteNoTargetSafe={!noTargetPaste}");
        sb.AppendLine($"LlmRefineEnabled={_controller.Settings.EnableLlmRefine}");
        sb.AppendLine($"PlayStartSound={_controller.Settings.PlayStartSound}");

        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        double hostRamMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);
        sb.AppendLine($"HostWorkingSetMB={hostRamMb}");
        sb.AppendLine($"LocalWorkerRunningOnIdle={_controller.WorkerManager.IsRunning}");

        return sb.ToString();
    }

    public async Task<string> RunPasteVerifyAsync(string hwndDecOrHex, string text)
    {
        var sb = new System.Text.StringBuilder();
        long raw = hwndDecOrHex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? Convert.ToInt64(hwndDecOrHex[2..], 16)
            : long.Parse(hwndDecOrHex);
        IntPtr targetHwnd = new(raw);

        ShowOverlayNoActivate();
        await Task.Delay(350);

        var (copied, err, clipSeq) = await ClipboardWriter.TrySetTextWithRetryAsync(text, excludeFromHistoryAndCloud: false);
        sb.AppendLine($"Copied={copied} (Err={err ?? "none"})");

        var pasteRes = await AutoPasteSender.TryPasteToWindowAsync(
            targetHwnd,
            Handle,
            expectedClipboardSequence: clipSeq,
            expectedClipboardText: text,
            maxForegroundWaitMs: 300);
        sb.AppendLine($"Pasted={pasteRes.Pasted} (Reason={pasteRes.Reason})");
        HideOverlayOnly();
        await Task.Delay(350);
        sb.AppendLine($"OverlayVisibleAfterHide={base.Visible}");
        return sb.ToString();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _fullscreenCheckTimer.Dispose();
            _deviceWatcher.Dispose();
            if (IsHandleCreated)
            {
                NativeMethods.UnregisterHotKey(Handle, HotkeyToggleId);
                NativeMethods.UnregisterHotKey(Handle, HotkeyEscId);
                NativeMethods.UnregisterHotKey(Handle, HotkeyConfirmEnterId);
                if (_wtsRegistered) NativeMethods.WTSUnRegisterSessionNotification(Handle);
            }
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayMenu.Dispose();
            _currentTrayIcon?.Dispose();
            _baseAppIcon?.Dispose();
            _webView.Dispose();
        }
        base.Dispose(disposing);
    }
}
