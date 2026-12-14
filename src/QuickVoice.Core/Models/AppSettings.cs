using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuickVoice.Core.Models;

public sealed class AppSettings
{
    public bool PrivacyConsentCompleted { get; set; } = false;
    public bool CloudConsentGranted { get; set; } = false;
    public bool LocalOnlyMode { get; set; } = false;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public SttProviderKind CloudProvider { get; set; } = SttProviderKind.Gemini;

    public string GroqModel { get; set; } = "whisper-large-v3-turbo";
    public string OpenAiModel { get; set; } = "gpt-4o-mini-transcribe";
    public string GeminiModel { get; set; } = "gemini-transcribe-1";
    /// <summary>Gemini Transcribe のモード: "smart"（既定・句読点/言い直し/用語補正）または "verbatim"。</summary>
    public string GeminiTranscriptionMode { get; set; } = "smart";
    public string GoogleProjectId { get; set; } = string.Empty;
    public string GoogleLocation { get; set; } = "global";
    public string GoogleModel { get; set; } = "short";

    public string Language { get; set; } = "ja";
    public int CloudTimeoutMs { get; set; } = 3000;
    public int MaxRecordingSeconds { get; set; } = 30;
    public double MinRecordingSeconds { get; set; } = 0.4;

    /// <summary>固有名詞・技術用語のユーザー辞書（カンマまたは改行区切り）。全プロバイダーのヒントへ共通流し込み。</summary>
    public string UserDictionary { get; set; } = "Antigravity, WebView2, whisper.cpp, DPAPI, Groq, Ryzen, README, CHANGELOG";

    /// <summary>確定テキストの誤変換置換表。1 行 1 件、`誤り=>正しい`。語彙ヒントでは直らない分をここで潰す。</summary>
    public string CorrectionDictionary { get; set; } = string.Join("\n", new[]
    {
        "Dappi=>DPAPI",
        "Cancelログ=>CHANGELOG",
        "ReadMe=>README",
        "dispers.cpp=>whisper.cpp",
        "Wisper=>whisper",
        "プルリクエスト=>Pull Request",
        "記事録=>議事録",
        "保持機会社=>株式会社",
        "御勝ち町=>御徒町",
    });

    /// <summary>送信前に録音をピーク正規化する（既定 ON）。eval 実測で平均 CER 14.7% → 10.7%。</summary>
    public bool EnableInputNormalize { get; set; } = true;

    /// <summary>正規化の目標ピークレベル(dBFS)。</summary>
    public double NormalizeTargetDbFs { get; set; } = -14.0;

    // 予算ガード
    public double MonthlyBudgetJpy { get; set; } = 500.0;
    public double UsdToJpyRate { get; set; } = 155.0;

    // ローカルワーカー
    public string WhisperServerPath { get; set; } = string.Empty;
    public string WhisperModelPath { get; set; } = string.Empty;
    public int WhisperThreads { get; set; } = 6;
    public int WorkerIdleUnloadMinutes { get; set; } = 5;

    // 後処理（ローカル整形 & LLM 整文）
    public bool EnableLocalPostProcess { get; set; } = true;
    public bool RemoveFillers { get; set; } = true;
    public bool EnableLlmRefine { get; set; } = true;
    public double LlmBudgetCutoffRatio { get; set; } = 0.80; // 月間予算の 80% に達したら整文だけ自動停止
    public string GroqLlmModel { get; set; } = "openai/gpt-oss-20b";
    public string OpenAiLlmModel { get; set; } = "gpt-4o-mini";
    public string GeminiLlmModel { get; set; } = "gemini-3.5-flash-lite";
    public int LlmTimeoutMs { get; set; } = 2500;

    // 翻訳モード（同一ショートカット2回押し）
    public bool EnableDoubleTapTranslation { get; set; } = true;
    public int TranslationDoubleTapWindowMs { get; set; } = 500;
    public int TranslationTimeoutMs { get; set; } = 4000;

    // ホットキー（既定: Ctrl+Alt+Space。Ctrl+Shift+Space は Windows IME 等と競合しやすいため回避）
    // Win32 Modifiers: Alt=1, Ctrl=2, Shift=4, Win=8
    public uint HotkeyModifiers { get; set; } = 2 | 1;
    public uint HotkeyVirtualKey { get; set; } = 0x20; // VK_SPACE

    // 録音入力デバイス
    /// <summary>録音に使う入力デバイスの MMDevice.ID。空文字なら Windows の既定（現行挙動）。</summary>
    public string InputDeviceId { get; set; } = string.Empty;
    /// <summary>選択時のデバイス表示名。ID が見つからないときの名前一致フォールバックと、未接続表示に使う。</summary>
    public string InputDeviceName { get; set; } = string.Empty;

    // UI・フィードバック・プライバシー・自動ペースト
    public bool AutoPasteAfterCopy { get; set; } = true;
    public int OverlayOpacityPercent { get; set; } = 90; // tokens.css --glass-default (60〜100)
    public int OverlayFadeDurationMs { get; set; } = 180; // tokens.css --dur-swap (80〜400, 0で最小)
    public bool PlayStartSound { get; set; } = false;
    public bool ExcludeFromClipboardHistory { get; set; } = false;

    // ウィンドウ位置の記憶（表示時にマルチモニタ作業領域内へ必ず補正する）
    public int? WindowLeft { get; set; }
    public int? WindowTop { get; set; }

    public AppSettings Clone() => (AppSettings)MemberwiseClone();
}

public static class AppPaths
{
    public static string AppDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuickVoice");

    public static string SettingsFilePath => Path.Combine(AppDataDirectory, "settings.json");
    public static string SecretsFilePath => Path.Combine(AppDataDirectory, "secrets.dpapi.json");
    public static string UsageFilePath => Path.Combine(AppDataDirectory, "usage.json");
    public static string WebView2UserDataDirectory => Path.Combine(AppDataDirectory, "WebView2Data");
    public static string DiagnosticLogFilePath => Path.Combine(AppDataDirectory, "diagnostic.log");

    /// <summary>直近の LoadSettings の読込結果（"loaded" / "missing" / "error"）。</summary>
    public static string LastSettingsLoadStatus { get; private set; } = "unloaded";

    public static AppSettings LoadSettings()
    {
        AppSettings settings;
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                string json = File.ReadAllText(SettingsFilePath);
                var deserialized = JsonSerializer.Deserialize<AppSettings>(json);
                if (deserialized != null)
                {
                    settings = deserialized;
                    LastSettingsLoadStatus = "loaded";
                }
                else
                {
                    settings = new AppSettings();
                    LastSettingsLoadStatus = "error";
                }
            }
            else
            {
                settings = new AppSettings();
                LastSettingsLoadStatus = "missing";
            }
        }
        catch
        {
            settings = new AppSettings();
            LastSettingsLoadStatus = "error";
        }

        ResolveDefaultRuntimePaths(settings);
        return settings;
    }

    public static void SaveSettings(AppSettings settings)
    {
        Directory.CreateDirectory(AppDataDirectory);
        string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(SettingsFilePath, json);
    }

    public static void ResolveDefaultRuntimePaths(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.WhisperServerPath) || !File.Exists(settings.WhisperServerPath))
        {
            string? found = FindUpwards(AppContext.BaseDirectory,
                Path.Combine("runtime", "whisper", "Release", "whisper-server.exe"),
                Path.Combine("runtime", "whisper", "whisper-server.exe"));
            if (found != null) settings.WhisperServerPath = found;
        }

        if (string.IsNullOrWhiteSpace(settings.WhisperModelPath) || !File.Exists(settings.WhisperModelPath))
        {
            string? found = FindUpwards(AppContext.BaseDirectory,
                Path.Combine("runtime", "models", "ggml-small-q5_1.bin"));
            if (found != null) settings.WhisperModelPath = found;
        }
    }

    private static string? FindUpwards(string startDir, params string[] relativeCandidates)
    {
        var dir = new DirectoryInfo(startDir);
        for (int depth = 0; depth < 8 && dir != null; depth++, dir = dir.Parent)
        {
            foreach (string rel in relativeCandidates)
            {
                string candidate = Path.Combine(dir.FullName, rel);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }
}
