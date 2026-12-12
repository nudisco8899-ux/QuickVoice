using QuickVoice.Core.Models;
using QuickVoice.Core.Services;
using QuickVoice.Host.Services;
using QuickVoice.Host.Win32;

namespace QuickVoice.Host.Forms;

/// <summary>
/// ネイティブ設定画面（API キーは WebView ではなくこのネイティブ画面から直接 DPAPI 保存する）。
/// </summary>
public sealed class SettingsForm : Form
{
    private readonly AppSettings _settings;
    private readonly SecretStore _secretStore;
    private readonly BudgetGuard _budgetGuard;

    private readonly CheckBox _chkLocalOnly = new() { Text = "ローカル専用モード（外部送信を一切行わない）", AutoSize = true };
    private readonly CheckBox _chkCloudConsent = new() { Text = "外部クラウド API への音声送信に同意する", AutoSize = true };
    private readonly ComboBox _cmbProvider = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 200 };
    private readonly TextBox _txtGroqModel = new() { Width = 240 };
    private readonly TextBox _txtOpenAiModel = new() { Width = 240 };
    private readonly TextBox _txtGeminiModel = new() { Width = 240 };
    private readonly ComboBox _cmbGeminiMode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
    private readonly TextBox _txtGoogleProject = new() { Width = 240 };
    private readonly TextBox _txtGoogleModel = new() { Width = 240 };

    private readonly TextBox _txtGroqKey = new() { Width = 280, UseSystemPasswordChar = true };
    private readonly TextBox _txtOpenAiKey = new() { Width = 280, UseSystemPasswordChar = true };
    private readonly TextBox _txtGeminiKey = new() { Width = 280, UseSystemPasswordChar = true };
    private readonly TextBox _txtGoogleToken = new() { Width = 280, UseSystemPasswordChar = true };

    private readonly NumericUpDown _numTimeoutMs = new() { Minimum = 1000, Maximum = 15000, Increment = 500, Width = 100 };
    private readonly NumericUpDown _numBudgetJpy = new() { Minimum = 0, Maximum = 5000, Increment = 100, Width = 100 };
    private readonly NumericUpDown _numIdleMinutes = new() { Minimum = 1, Maximum = 60, Increment = 1, Width = 100 };

    private readonly TextBox _txtDictionary = new() { Multiline = true, Width = 380, Height = 56, ScrollBars = ScrollBars.Vertical };
    private readonly CheckBox _chkAutoPaste = new() { Text = "コピー後に元のウィンドウへ自動貼り付け (Ctrl+V)", AutoSize = true };
    private readonly NumericUpDown _numOpacityPercent = new() { Minimum = 60, Maximum = 100, Increment = 5, Width = 90 };
    private readonly NumericUpDown _numFadeDurationMs = new() { Minimum = 0, Maximum = 400, Increment = 20, Width = 90 };
    private readonly CheckBox _chkLlmRefine = new() { Text = "LLM整文を有効にする（文脈誤変換・句読点の軽量補正／予算80%で自動停止）", AutoSize = true };
    private readonly TextBox _txtGroqLlmModel = new() { Width = 240 };
    private readonly TextBox _txtGeminiLlmModel = new() { Width = 240 };
    private readonly CheckBox _chkPostProcess = new() { Text = "ローカルのルールベース整形を有効にする", AutoSize = true };
    private readonly CheckBox _chkRemoveFillers = new() { Text = "フィラー（「えー」「あのー」等）を除去する", AutoSize = true };
    private readonly CheckBox _chkStartSound = new() { Text = "録音開始時にソフトな開始音を鳴らす（既定OFF）", AutoSize = true };
    private readonly CheckBox _chkExcludeClipHistory = new() { Text = "クリップボード履歴 (Win+V) / クラウド同期から除外する", AutoSize = true };

    private readonly CheckBox _chkModCtrl = new() { Text = "Ctrl", AutoSize = true };
    private readonly CheckBox _chkModAlt = new() { Text = "Alt", AutoSize = true };
    private readonly CheckBox _chkModShift = new() { Text = "Shift", AutoSize = true };
    private readonly CheckBox _chkModWin = new() { Text = "Win", AutoSize = true };
    private readonly ComboBox _cmbHotkeyKey = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 120 };

    public SettingsForm(AppSettings settings, SecretStore secretStore, BudgetGuard budgetGuard)
    {
        _settings = settings;
        _secretStore = secretStore;
        _budgetGuard = budgetGuard;

        Text = "QuickVoice 設定";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        Width = 600;
        Height = 680;
        TopMost = true;

        BuildUi();
        LoadValues();
    }

    private void BuildUi()
    {
        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(12),
            RowCount = 2,
            ColumnCount = 1
        };
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var tabs = new TabControl { Dock = DockStyle.Fill };

        // Tab 1: 認識経路・予算
        var tabRoute = new TabPage("認識・予算");
        var t1 = CreateFormTable();
        int r = 0;
        t1.Controls.Add(_chkLocalOnly, 0, r); t1.SetColumnSpan(_chkLocalOnly, 2); r++;
        t1.Controls.Add(_chkCloudConsent, 0, r); t1.SetColumnSpan(_chkCloudConsent, 2); r++;

        _cmbProvider.Items.AddRange(new object[] { SttProviderKind.Groq, SttProviderKind.OpenAi, SttProviderKind.Gemini, SttProviderKind.GoogleV2 });
        AddRow(t1, ref r, "クラウドプロバイダー", _cmbProvider);
        AddRow(t1, ref r, "Groq モデル", _txtGroqModel);
        AddRow(t1, ref r, "OpenAI モデル", _txtOpenAiModel);
        AddRow(t1, ref r, "Gemini モデル", _txtGeminiModel);
        _cmbGeminiMode.Items.AddRange(new object[] { "smart", "verbatim" });
        AddRow(t1, ref r, "Gemini モード", _cmbGeminiMode);
        AddRow(t1, ref r, "Google プロジェクト ID", _txtGoogleProject);
        AddRow(t1, ref r, "Google モデル", _txtGoogleModel);
        AddRow(t1, ref r, "クラウド タイムアウト (ms)", _numTimeoutMs);
        AddRow(t1, ref r, "月間予算上限 (円)", _numBudgetJpy);
        AddRow(t1, ref r, "ローカルワーカー自動解放 (分)", _numIdleMinutes);

        var usage = _budgetGuard.GetSnapshot();
        var lblUsage = new Label
        {
            AutoSize = true,
            ForeColor = Color.DarkSlateBlue,
            Text = $"当月 ({usage.YearMonth}) 実績: クラウドSTT {usage.CloudRequestCount}回 / {usage.CloudAudioSeconds:F1}秒 | LLM整文 {usage.LlmRequestCount}回 | 推定合計 ¥{usage.EstimatedCostJpy:F2}\n" +
                   $"ローカル: {usage.LocalRequestCount}回（うち自動フォールバック {usage.LocalFallbackCount}回）\n" +
                   "※ 安全のため、各プロバイダーのダッシュボード側でも月額ハードリミット（上限設定）を設定してください。"
        };
        t1.Controls.Add(lblUsage, 0, r); t1.SetColumnSpan(lblUsage, 2);
        tabRoute.Controls.Add(t1);

        // Tab 2: API キー（DPAPI）
        var tabKeys = new TabPage("API キー (暗号化保管)");
        var t2 = CreateFormTable();
        int r2 = 0;
        var lblKeyNote = new Label
        {
            AutoSize = true,
            Text = "入力された API キーは Windows DPAPI で暗号化してローカルに保管します。\n" +
                   "セキュリティのため既存キーは表示しません。変更時のみ新しい値を入力してください。"
        };
        t2.Controls.Add(lblKeyNote, 0, r2); t2.SetColumnSpan(lblKeyNote, 2); r2++;

        AddKeyRow(t2, ref r2, "Groq API キー", _txtGroqKey, _secretStore.HasSecret("groq_api_key"), "groq_api_key");
        AddKeyRow(t2, ref r2, "OpenAI API キー", _txtOpenAiKey, _secretStore.HasSecret("openai_api_key"), "openai_api_key");
        bool hasGeminiEnv = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY"))
                         || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY", EnvironmentVariableTarget.User));
        AddKeyRow(t2, ref r2, "Gemini API キー", _txtGeminiKey, _secretStore.HasSecret("gemini_api_key"), "gemini_api_key");
        if (!_secretStore.HasSecret("gemini_api_key") && hasGeminiEnv)
            _txtGeminiKey.PlaceholderText = "（環境変数 GEMINI_API_KEY で設定済み）";
        AddKeyRow(t2, ref r2, "Google Access Token", _txtGoogleToken, _secretStore.HasSecret("google_access_token"), "google_access_token");
        tabKeys.Controls.Add(t2);

        // Tab 3: 辞書・操作・プライバシー
        var tabGeneral = new TabPage("辞書・操作・プライバシー");
        var t3 = CreateFormTable();
        int r3 = 0;
        AddRow(t3, ref r3, "ユーザー辞書（用語ヒント）", _txtDictionary);

        var hkPanel = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        _cmbHotkeyKey.Items.AddRange(new object[]
        {
            Keys.Space, Keys.F8, Keys.F9, Keys.F10, Keys.F12,
            Keys.V, Keys.M, Keys.Q, Keys.D, Keys.S, Keys.Oemtilde
        });
        hkPanel.Controls.AddRange(new Control[] { _chkModCtrl, _chkModAlt, _chkModShift, _chkModWin, _cmbHotkeyKey });
        AddRow(t3, ref r3, "グローバルホットキー", hkPanel);

        t3.Controls.Add(_chkAutoPaste, 0, r3); t3.SetColumnSpan(_chkAutoPaste, 2); r3++;
        AddRow(t3, ref r3, "オーバーレイ不透明度 (%)", _numOpacityPercent);
        AddRow(t3, ref r3, "フェード時間 (ms / 0で無効)", _numFadeDurationMs);
        t3.Controls.Add(_chkLlmRefine, 0, r3); t3.SetColumnSpan(_chkLlmRefine, 2); r3++;
        AddRow(t3, ref r3, "LLM整文モデル (Groq)", _txtGroqLlmModel);
        AddRow(t3, ref r3, "LLM整文モデル (Gemini)", _txtGeminiLlmModel);
        t3.Controls.Add(_chkPostProcess, 0, r3); t3.SetColumnSpan(_chkPostProcess, 2); r3++;
        t3.Controls.Add(_chkRemoveFillers, 0, r3); t3.SetColumnSpan(_chkRemoveFillers, 2); r3++;
        t3.Controls.Add(_chkStartSound, 0, r3); t3.SetColumnSpan(_chkStartSound, 2); r3++;
        t3.Controls.Add(_chkExcludeClipHistory, 0, r3); t3.SetColumnSpan(_chkExcludeClipHistory, 2); r3++;

        var lblPath = new Label
        {
            AutoSize = true,
            ForeColor = Color.DimGray,
            Text = $"whisper-server: {_settings.WhisperServerPath}\nモデル: {_settings.WhisperModelPath}"
        };
        t3.Controls.Add(lblPath, 0, r3); t3.SetColumnSpan(lblPath, 2);
        tabGeneral.Controls.Add(t3);

        tabs.TabPages.AddRange(new[] { tabRoute, tabKeys, tabGeneral });

        var btnPanel = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, AutoSize = true };
        var btnSave = new Button { Text = "保存", Width = 96 };
        var btnCancel = new Button { Text = "キャンセル", Width = 96 };
        btnSave.Click += (_, _) => SaveAndClose();
        btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };
        btnPanel.Controls.Add(btnSave);
        btnPanel.Controls.Add(btnCancel);

        root.Controls.Add(tabs, 0, 0);
        root.Controls.Add(btnPanel, 0, 1);
        Controls.Add(root);

        AcceptButton = btnSave;
        CancelButton = btnCancel;
    }

    private TableLayoutPanel CreateFormTable()
    {
        var tbl = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            Padding = new Padding(10),
            ColumnCount = 2
        };
        tbl.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        return tbl;
    }

    private static void AddRow(TableLayoutPanel tbl, ref int row, string label, Control ctrl)
    {
        tbl.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 6, 10, 6) }, 0, row);
        ctrl.Margin = new Padding(0, 4, 0, 4);
        tbl.Controls.Add(ctrl, 1, row);
        row++;
    }

    private void AddKeyRow(TableLayoutPanel tbl, ref int row, string label, TextBox box, bool hasExisting, string secretKeyName)
    {
        box.PlaceholderText = hasExisting ? "（設定済み・変更時のみ入力）" : "未設定";
        var panel = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        var btnClear = new Button { Text = "削除", Width = 54, Enabled = hasExisting };
        btnClear.Click += (_, _) =>
        {
            _secretStore.SetSecret(secretKeyName, null);
            box.Text = "";
            box.PlaceholderText = "未設定（削除済み）";
            btnClear.Enabled = false;
        };
        panel.Controls.Add(box);
        panel.Controls.Add(btnClear);
        AddRow(tbl, ref row, label, panel);
    }

    private void LoadValues()
    {
        _chkLocalOnly.Checked = _settings.LocalOnlyMode;
        _chkCloudConsent.Checked = _settings.CloudConsentGranted;
        _cmbProvider.SelectedItem = _settings.CloudProvider is SttProviderKind.LocalWhisper ? SttProviderKind.Groq : _settings.CloudProvider;
        _txtGroqModel.Text = _settings.GroqModel;
        _txtOpenAiModel.Text = _settings.OpenAiModel;
        _txtGeminiModel.Text = _settings.GeminiModel;
        _cmbGeminiMode.SelectedItem = string.Equals(_settings.GeminiTranscriptionMode, "verbatim", StringComparison.OrdinalIgnoreCase)
            ? "verbatim"
            : "smart";
        _txtGoogleProject.Text = _settings.GoogleProjectId;
        _txtGoogleModel.Text = _settings.GoogleModel;

        _numTimeoutMs.Value = Math.Clamp(_settings.CloudTimeoutMs, 1000, 15000);
        _numBudgetJpy.Value = (decimal)Math.Clamp(_settings.MonthlyBudgetJpy, 0, 5000);
        _numIdleMinutes.Value = Math.Clamp(_settings.WorkerIdleUnloadMinutes, 1, 60);

        _txtDictionary.Text = _settings.UserDictionary;
        _chkAutoPaste.Checked = _settings.AutoPasteAfterCopy;
        _numOpacityPercent.Value = Math.Clamp(_settings.OverlayOpacityPercent, 60, 100);
        _numFadeDurationMs.Value = Math.Clamp(_settings.OverlayFadeDurationMs, 0, 400);
        _chkLlmRefine.Checked = _settings.EnableLlmRefine;
        _txtGroqLlmModel.Text = _settings.GroqLlmModel;
        _txtGeminiLlmModel.Text = _settings.GeminiLlmModel;
        _chkPostProcess.Checked = _settings.EnableLocalPostProcess;
        _chkRemoveFillers.Checked = _settings.RemoveFillers;
        _chkStartSound.Checked = _settings.PlayStartSound;
        _chkExcludeClipHistory.Checked = _settings.ExcludeFromClipboardHistory;

        _chkModCtrl.Checked = (_settings.HotkeyModifiers & NativeMethods.MOD_CONTROL) != 0;
        _chkModAlt.Checked = (_settings.HotkeyModifiers & NativeMethods.MOD_ALT) != 0;
        _chkModShift.Checked = (_settings.HotkeyModifiers & NativeMethods.MOD_SHIFT) != 0;
        _chkModWin.Checked = (_settings.HotkeyModifiers & NativeMethods.MOD_WIN) != 0;

        var key = (Keys)_settings.HotkeyVirtualKey;
        if (_cmbHotkeyKey.Items.Contains(key))
            _cmbHotkeyKey.SelectedItem = key;
        else
            _cmbHotkeyKey.SelectedIndex = 0;
    }

    private void SaveAndClose()
    {
        uint mods = 0;
        if (_chkModCtrl.Checked) mods |= NativeMethods.MOD_CONTROL;
        if (_chkModAlt.Checked) mods |= NativeMethods.MOD_ALT;
        if (_chkModShift.Checked) mods |= NativeMethods.MOD_SHIFT;
        if (_chkModWin.Checked) mods |= NativeMethods.MOD_WIN;

        if (mods == 0)
        {
            MessageBox.Show("グローバルホットキーには Ctrl / Alt / Shift / Win のいずれか 1 つ以上を指定してください。",
                "QuickVoice 設定", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _settings.LocalOnlyMode = _chkLocalOnly.Checked;
        _settings.CloudConsentGranted = _chkCloudConsent.Checked;
        if (_cmbProvider.SelectedItem is SttProviderKind prov)
            _settings.CloudProvider = prov;

        _settings.GroqModel = string.IsNullOrWhiteSpace(_txtGroqModel.Text) ? "whisper-large-v3-turbo" : _txtGroqModel.Text.Trim();
        _settings.OpenAiModel = string.IsNullOrWhiteSpace(_txtOpenAiModel.Text) ? "gpt-4o-mini-transcribe" : _txtOpenAiModel.Text.Trim();
        _settings.GeminiModel = string.IsNullOrWhiteSpace(_txtGeminiModel.Text) ? "gemini-transcribe-1" : _txtGeminiModel.Text.Trim();
        _settings.GeminiTranscriptionMode = _cmbGeminiMode.SelectedItem?.ToString() ?? "smart";
        _settings.GoogleProjectId = _txtGoogleProject.Text.Trim();
        _settings.GoogleModel = string.IsNullOrWhiteSpace(_txtGoogleModel.Text) ? "short" : _txtGoogleModel.Text.Trim();

        _settings.CloudTimeoutMs = (int)_numTimeoutMs.Value;
        _settings.MonthlyBudgetJpy = (double)_numBudgetJpy.Value;
        _settings.WorkerIdleUnloadMinutes = (int)_numIdleMinutes.Value;

        _settings.UserDictionary = _txtDictionary.Text.Trim();
        _settings.AutoPasteAfterCopy = _chkAutoPaste.Checked;
        _settings.OverlayOpacityPercent = (int)_numOpacityPercent.Value;
        _settings.OverlayFadeDurationMs = (int)_numFadeDurationMs.Value;
        _settings.EnableLlmRefine = _chkLlmRefine.Checked;
        _settings.GroqLlmModel = string.IsNullOrWhiteSpace(_txtGroqLlmModel.Text) ? "openai/gpt-oss-20b" : _txtGroqLlmModel.Text.Trim();
        _settings.GeminiLlmModel = string.IsNullOrWhiteSpace(_txtGeminiLlmModel.Text) ? "gemini-3.5-flash-lite" : _txtGeminiLlmModel.Text.Trim();
        _settings.EnableLocalPostProcess = _chkPostProcess.Checked;
        _settings.RemoveFillers = _chkRemoveFillers.Checked;
        _settings.PlayStartSound = _chkStartSound.Checked;
        _settings.ExcludeFromClipboardHistory = _chkExcludeClipHistory.Checked;

        _settings.HotkeyModifiers = mods;
        if (_cmbHotkeyKey.SelectedItem is Keys k)
            _settings.HotkeyVirtualKey = (uint)k;

        // API キーは入力があったものだけ形式検証してから DPAPI 更新（伏せ字による別文章の誤貼り付け防止）
        if (!TryValidateAndSaveKey("Groq API キー", "groq_api_key", _txtGroqKey.Text)) return;
        if (!TryValidateAndSaveKey("OpenAI API キー", "openai_api_key", _txtOpenAiKey.Text)) return;
        if (!TryValidateAndSaveKey("Gemini API キー", "gemini_api_key", _txtGeminiKey.Text)) return;
        if (!TryValidateAndSaveKey("Google Access Token", "google_access_token", _txtGoogleToken.Text)) return;

        AppPaths.SaveSettings(_settings);
        DialogResult = DialogResult.OK;
        Close();
    }

    private bool TryValidateAndSaveKey(string label, string secretKeyName, string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return true;

        string trimmed = raw.Trim();
        foreach (char c in trimmed)
        {
            if (c < 33 || c > 126)
            {
                MessageBox.Show(
                    $"{label} に改行・空白・全角文字が含まれています。\nAPI キー以外の文章を誤って貼り付けていないか確認してください。",
                    "QuickVoice 設定",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return false;
            }
        }

        _secretStore.SetSecret(secretKeyName, trimmed);
        return true;
    }
}
