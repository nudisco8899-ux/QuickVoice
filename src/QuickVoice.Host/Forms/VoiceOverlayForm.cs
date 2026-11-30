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
    private const int CompactWidth = 288;
    private const int CompactHeight = 148;
    private const int RetryExpandedHeight = 204;

    private readonly VoiceSessionController _controller;
    private readonly AudioDeviceWatcher _deviceWatcher = new();
    private readonly WebView2 _webView = new();
    private readonly NotifyIcon _trayIcon = new();
    private readonly ContextMenuStrip _trayMenu = new();
    private readonly System.Windows.Forms.Timer _fullscreenCheckTimer = new() { Interval = 15_000 };
    private readonly System.Windows.Forms.Timer _fadeTimer = new() { Interval = 15 };
    private readonly Stopwatch _fadeStopwatch = new();
    private double _fadeStartOpacity;
    private double _fadeTargetOpacity;
    private int _fadeCurrentDurationMs;
    private Action? _onFadeCompleted;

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

    private double TargetOpacity => Math.Clamp(_controller.Settings.OverlayOpacityPercent, 30, 100) / 100.0;
    private int FadeDurationMs => Math.Clamp(_controller.Settings.OverlayFadeDurationMs, 0, 1000);

    public VoiceOverlayForm(VoiceSessionController controller)
    {
        _controller = controller;
        _wmTaskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");

        Text = "QuickVoice";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(CompactWidth, CompactHeight);
        BackColor = Color.FromArgb(18, 21, 29);
        Opacity = TargetOpacity;

        _webView.Dock = DockStyle.Fill;
        _webView.DefaultBackgroundColor = Color.Transparent;
        Controls.Add(_webView);

        _fadeTimer.Tick += OnFadeTimerTick;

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
            if ((now - _lastLevelPushUtc).TotalMilliseconds < 50) return; // 最大 20fps に間引き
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
                PushVisibilityToWebView(_overlayVisible);
                if (_latestSnapshot != null)
                    PushStateToWebView(_latestSnapshot);

                // 非表示状態で先行生成が完了したら即 TrySuspend して省リソース化（§2-4）
                if (!_overlayVisible)
                {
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

        StopFade();
        ClampWindowToWorkArea();
        _overlayVisible = true;
        _miShowHide.Text = "入力ウィンドウを隠す";

        bool wasVisible = base.Visible;
        int fadeMs = FadeDurationMs;
        double targetOp = TargetOpacity;

        if (!wasVisible)
        {
            Opacity = fadeMs > 0 ? 0.0 : targetOp;
        }

        // ShowWithoutActivation => true のため、Visible = true + SW_SHOWNOACTIVATE でフォーカスを奪わず
        // WinForms 内部の可視状態と WebView2 Controller の IsVisible を正しく同期する。
        _webView.Visible = true;
        NativeMethods.ShowWindow(Handle, NativeMethods.SW_SHOWNOACTIVATE);
        base.Visible = true;
        ResumeWebView();
        RegisterEscHotkey();

        if (fadeMs > 0)
        {
            StartFade(targetOp, fadeMs, onCompleted: null);
        }
        else
        {
            Opacity = targetOp;
        }
    }

    public void HideOverlayOnly()
    {
        _overlayVisible = false;
        _miShowHide.Text = "入力ウィンドウを表示";
        UnregisterEscHotkey();

        int fadeMs = FadeDurationMs;
        if (fadeMs <= 0 || !base.Visible || Opacity <= 0.01)
        {
            StopFade();
            CompleteHideImmediate();
            return;
        }

        StartFade(0.0, fadeMs, onCompleted: CompleteHideImmediate);
    }

    private void CompleteHideImmediate()
    {
        // フェードアウト中に再表示された場合は隠さない
        if (_overlayVisible) return;

        // 先に JS の rAF を止め、親 Form がまだ可視なうちに _webView.Visible = false にして
        // WebView2 の CoreWebView2Controller.IsVisible = false を確実に通知する。
        PushVisibilityToWebView(false);
        _webView.Visible = false;

        if (IsHandleCreated)
        {
            NativeMethods.ShowWindow(Handle, NativeMethods.SW_HIDE);
            base.Visible = false;
        }

        Opacity = TargetOpacity;
        _ = SuspendWebViewAsync();
    }

    private void StartFade(double targetOpacity, int durationMs, Action? onCompleted)
    {
        _fadeTimer.Stop();
        _fadeStartOpacity = Opacity;
        _fadeTargetOpacity = Math.Clamp(targetOpacity, 0.0, 1.0);
        _fadeCurrentDurationMs = Math.Max(1, durationMs);
        _onFadeCompleted = onCompleted;
        _fadeStopwatch.Restart();
        _fadeTimer.Start();
    }

    private void StopFade()
    {
        _fadeTimer.Stop();
        _fadeStopwatch.Stop();
        _onFadeCompleted = null;
    }

    private void OnFadeTimerTick(object? sender, EventArgs e)
    {
        double t = Math.Clamp(_fadeStopwatch.Elapsed.TotalMilliseconds / _fadeCurrentDurationMs, 0.0, 1.0);
        // ease-out cubic で滑らかな表示・非表示
        double eased = 1.0 - Math.Pow(1.0 - t, 3);
        Opacity = _fadeStartOpacity + (_fadeTargetOpacity - _fadeStartOpacity) * eased;

        if (t >= 1.0)
        {
            var done = _onFadeCompleted;
            StopFade();
            Opacity = _fadeTargetOpacity;
            done?.Invoke();
        }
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
                    if (_latestSnapshot != null) PushStateToWebView(_latestSnapshot);
                    break;
                case "toggle":
                    _controller.ToggleRecording(_controller.CapturedForegroundHwnd);
                    break;
                case "cancel":
                    HandleEscCancel();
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
            }
        }
        catch { }
    }

    private void ApplyUiSnapshot(UiStateSnapshot snap)
    {
        _latestSnapshot = snap;
        _miLocalOnly.Checked = _controller.Settings.LocalOnlyMode;
        _miStatusInfo.Text = $"{snap.RouteLabel} | {snap.CostLabel}";
        _miReleaseWorker.Enabled = _controller.WorkerManager.IsRunning;

        string trayTip = $"QuickVoice - {snap.RouteLabel} ({snap.State})";
        _trayIcon.Text = trayTip.Length <= 63 ? trayTip : trayTip[..63];
        UpdateTrayIconVisual(snap.State, snap.IsLocalRoute);

        int desiredHeight = snap.ShowRetryCopy ? RetryExpandedHeight : CompactHeight;
        if (ClientSize.Height != desiredHeight)
        {
            ClientSize = new Size(CompactWidth, desiredHeight);
            if (_overlayVisible) ClampWindowToWorkArea();
        }

        if (_overlayVisible)
            PushStateToWebView(snap);
    }

    private void PushStateToWebView(UiStateSnapshot snap)
    {
        if (!_webViewReady || _webViewSuspended || _webView.CoreWebView2 == null) return;
        try
        {
            string payload = JsonSerializer.Serialize(new
            {
                type = "state",
                state = snap.State.ToString(),
                status = snap.StatusMessage,
                isError = snap.IsError,
                routeLabel = snap.RouteLabel,
                isLocal = snap.IsLocalRoute,
                costLabel = snap.CostLabel,
                hotkeyLabel = snap.HotkeyLabel,
                maxSeconds = snap.MaxSeconds,
                elapsedMs = snap.RecordingElapsedMs,
                showRetryCopy = snap.ShowRetryCopy,
                copyText = snap.CopyText,
                keepResultBox = snap.KeepResultBox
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

    /// <summary>表示のたびに対象モニターの作業領域内へ収まるよう補正する（マルチモニタ・DPI対応 §3.1）。</summary>
    private void ClampWindowToWorkArea()
    {
        Screen targetScreen = Screen.FromPoint(Cursor.Position);
        Rectangle area = targetScreen.WorkingArea;

        int x = _controller.Settings.WindowLeft ?? (area.Right - Width - 20);
        int y = _controller.Settings.WindowTop ?? (area.Bottom - Height - 20);

        // 記憶座標がモニター外（モニター切断・解像度変更・DPI変更）なら作業領域内に強制補正
        Rectangle candidate = new(x, y, Width, Height);
        bool onAnyScreen = Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(candidate));
        if (!onAnyScreen)
        {
            x = area.Right - Width - 20;
            y = area.Bottom - Height - 20;
        }
        else
        {
            Screen nearest = Screen.FromRectangle(candidate);
            Rectangle wa = nearest.WorkingArea;
            x = Math.Clamp(x, wa.Left + 8, Math.Max(wa.Left + 8, wa.Right - Width - 8));
            y = Math.Clamp(y, wa.Top + 8, Math.Max(wa.Top + 8, wa.Bottom - Height - 8));
        }

        Location = new Point(x, y);
    }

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
        UnregisterEscHotkey();
        using var dlg = new SettingsForm(_controller.Settings, _controller.SecretStore, _controller.BudgetGuard);
        if (dlg.ShowDialog() == DialogResult.OK)
        {
            _controller.ApplySettings(_controller.Settings);
            RegisterConfiguredHotkey(notifyOnFailure: true);
            if (_overlayVisible && !_fadeTimer.Enabled)
                Opacity = TargetOpacity;
        }
        if (_overlayVisible) RegisterEscHotkey();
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

        // 非アクティブ表示＋フェードイン検証
        IntPtr fgBefore = NativeMethods.GetForegroundWindow();
        ShowOverlayNoActivate();
        await Task.Delay(Math.Max(260, FadeDurationMs + 120));
        IntPtr fgAfter = NativeMethods.GetForegroundWindow();
        bool focusStolen = fgAfter == Handle && fgBefore != Handle;
        sb.AppendLine($"CompactSize={ClientSize.Width}x{ClientSize.Height}");
        sb.AppendLine($"WebViewTransparentBg={_webView.DefaultBackgroundColor.A == 0}");
        sb.AppendLine($"FadeInOpacity={Opacity:F2} (Target={TargetOpacity:F2}, FadeMs={FadeDurationMs})");
        sb.AppendLine($"NoActivateFocusPreserved={!focusStolen} (before=0x{fgBefore:X}, after=0x{fgAfter:X}, self=0x{Handle:X})");
        sb.AppendLine($"ResumedOnShow={!_webViewSuspended} (CoreIsSuspended={_webView.CoreWebView2?.IsSuspended}, ResumeErr={_lastResumeError ?? "none"})");

        // フェードアウト＋再休止検証
        HideOverlayOnly();
        await Task.Delay(Math.Max(150, FadeDurationMs + 120));
        bool hiddenAfterFade = !base.Visible;
        bool reSuspended = await SuspendWebViewAsync();
        sb.AppendLine($"HiddenAfterFadeOut={hiddenAfterFade}");
        sb.AppendLine($"ReSuspendedOnHide={reSuspended} (CoreIsSuspended={_webView.CoreWebView2?.IsSuspended})");

        // フェード 0ms（無効）の即時切替検証
        int origFade = _controller.Settings.OverlayFadeDurationMs;
        _controller.Settings.OverlayFadeDurationMs = 0;
        ShowOverlayNoActivate();
        bool instantShowOk = base.Visible && Math.Abs(Opacity - TargetOpacity) < 0.02;
        HideOverlayOnly();
        bool instantHideOk = !base.Visible;
        _controller.Settings.OverlayFadeDurationMs = origFade;
        sb.AppendLine($"InstantFadeZeroOk={instantShowOk && instantHideOk}");

        // 自動ペースト安全性検証（x64 INPUT サイズ = 40、貼り付け先なしで例外なく false）
        bool noTargetPaste = await AutoPasteSender.TryPasteToWindowAsync(IntPtr.Zero, Handle);
        sb.AppendLine($"AutoPasteDefaultOn={_controller.Settings.AutoPasteAfterCopy}");
        sb.AppendLine($"AutoPasteInputStructSize={AutoPasteSender.InputStructSize}");
        sb.AppendLine($"AutoPasteNoTargetSafe={!noTargetPaste}");

        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        double hostRamMb = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1);
        sb.AppendLine($"HostWorkingSetMB={hostRamMb}");
        sb.AppendLine($"LocalWorkerRunningOnIdle={_controller.WorkerManager.IsRunning}");

        return sb.ToString();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _fadeTimer.Dispose();
            _fullscreenCheckTimer.Dispose();
            _deviceWatcher.Dispose();
            if (IsHandleCreated)
            {
                NativeMethods.UnregisterHotKey(Handle, HotkeyToggleId);
                NativeMethods.UnregisterHotKey(Handle, HotkeyEscId);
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
