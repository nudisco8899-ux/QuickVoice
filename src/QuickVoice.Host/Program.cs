using QuickVoice.Core.Models;
using QuickVoice.Core.Services;
using QuickVoice.Host.Forms;
using QuickVoice.Host.Services;

namespace QuickVoice.Host;

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\QuickVoice_SingleInstance_Mutex_v1";

    [STAThread]
    private static int Main(string[] args)
    {
        bool selfTestMode = args.Any(a => string.Equals(a, "--m0-selftest", StringComparison.OrdinalIgnoreCase));
        string? pasteTargetHex = GetArgValue(args, "--paste-test");
        string? pasteText = GetArgValue(args, "--text");
        bool isAutomatedMode = selfTestMode || !string.IsNullOrWhiteSpace(pasteTargetHex);
        string? reportPath = GetArgValue(args, "--report");

        using var mutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew && !isAutomatedMode)
        {
            // 二重起動防止（§3.1）
            MessageBox.Show("QuickVoice はすでにタスクトレイで起動しています。", "QuickVoice",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        ApplicationConfiguration.Initialize();

        AppSettings settings = AppPaths.LoadSettings();
        DiagnosticLogger.LogSettings("startup", settings, AppPaths.LastSettingsLoadStatus);
        var secretStore = new SecretStore(AppPaths.SecretsFilePath);
        var budgetGuard = new BudgetGuard(AppPaths.UsageFilePath)
        {
            MonthlyBudgetJpy = settings.MonthlyBudgetJpy,
            UsdToJpyRate = settings.UsdToJpyRate
        };

        // §3.6 初回起動時の外部音声送信に関する同意取得（セルフテスト時はスキップ）
        if (!isAutomatedMode && !settings.PrivacyConsentCompleted)
        {
            using var consent = new ConsentDialog(settings.CloudProvider);
            consent.ShowDialog();
            settings.PrivacyConsentCompleted = true;
            settings.CloudConsentGranted = consent.CloudConsentGranted;
            settings.LocalOnlyMode = !consent.CloudConsentGranted;
            AppPaths.SaveSettings(settings);
        }

        using var controller = new VoiceSessionController(settings, secretStore, budgetGuard);
        using var form = new VoiceOverlayForm(controller);

        // 非表示のままメッセージループと Handle を生成し、WebView2 をバックグラウンドで先行初期化（§2-4）
        _ = form.Handle;
        controller.EmitState("待機中", isError: false);

        if (selfTestMode)
        {
            form.BeginInvoke(new Action(async () =>
            {
                string result = await form.RunSelfTestAsync();
                if (!string.IsNullOrWhiteSpace(reportPath))
                {
                    File.WriteAllText(reportPath, result);
                }
                form.ExitCompletely();
            }));
        }
        else if (!string.IsNullOrWhiteSpace(pasteTargetHex))
        {
            form.BeginInvoke(new Action(async () =>
            {
                string result = await form.RunPasteVerifyAsync(pasteTargetHex, pasteText ?? "QuickVoice_AutoPaste_OK");
                if (!string.IsNullOrWhiteSpace(reportPath))
                {
                    File.WriteAllText(reportPath, result);
                }
                form.ExitCompletely();
            }));
        }

        Application.Run();
        return 0;
    }

    private static string? GetArgValue(string[] args, string key)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], key, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
