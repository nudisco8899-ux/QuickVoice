using System.Diagnostics;
using System.Text;
using System.Text.Json;
using QuickVoice.Core.Audio;
using QuickVoice.Core.Evaluation;
using QuickVoice.Core.Models;
using QuickVoice.Core.Services;
using QuickVoice.Core.Stt;

Console.OutputEncoding = Encoding.UTF8;

string rootDir = FindRepoRoot();
string promptsPath = Path.Combine(rootDir, "eval", "prompts_ja.json");
string recordingsDir = Path.Combine(rootDir, "eval", "recordings");
string whisperExe = Path.Combine(rootDir, "runtime", "whisper", "Release", "whisper-server.exe");
string modelPath = Path.Combine(rootDir, "runtime", "models", "ggml-small-q5_1.bin");

string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";

return cmd switch
{
    "smoke" => await RunSmokeTestAsync(whisperExe, modelPath),
    "record" => await RunRecordInteractiveAsync(promptsPath, recordingsDir, args.Skip(1).ToArray()),
    "run" => await RunBenchmarkAsync(promptsPath, recordingsDir, whisperExe, modelPath, args.Skip(1).ToArray()),
    _ => PrintHelp()
};

static int PrintHelp()
{
    Console.WriteLine("""
    QuickVoice M0 Evaluation & Benchmark CLI

    Usage:
      QuickVoice.Bench smoke
          Verify Ogg/Opus compression, VAD/guards, CER metrics, budget guard, and whisper-server lifecycle.

      QuickVoice.Bench record
          Interactively record the 35 Japanese evaluation utterances (eval/prompts_ja.json) via microphone.

      QuickVoice.Bench run [--providers local,groq,openai,google] [--groq-key KEY] [--openai-key KEY]
          Run all specified STT providers on eval/recordings/*.wav and output CER, exact match,
          silence false positives, p50/p95 latency, and estimated monthly cost.
          (Keys can also be provided via GROQ_API_KEY, OPENAI_API_KEY, GOOGLE_ACCESS_TOKEN, GOOGLE_PROJECT_ID env vars.)
    """);
    return 0;
}

static async Task<int> RunSmokeTestAsync(string whisperExe, string modelPath)
{
    Console.WriteLine("=== QuickVoice M0 Smoke Test ===");

    // 1. Ogg/Opus 圧縮テスト（5秒の440Hz疑似音声）
    byte[] syntheticSpeech = GenerateTonePcm16(seconds: 5.0, freqHz: 440, amplitude: 0.25);
    byte[] silencePcm = new byte[WavEncoder.BytesPerSecond * 3]; // 3秒無音

    var swEnc = Stopwatch.StartNew();
    byte[] wavBytes = WavEncoder.EncodePcm16Mono16k(syntheticSpeech);
    byte[] oggBytes = OggOpusEncoder.EncodePcm16Mono16k(syntheticSpeech);
    swEnc.Stop();

    double ratio = (double)oggBytes.Length / wavBytes.Length * 100.0;
    Console.WriteLine($"[1] Ogg/Opus encode: WAV={wavBytes.Length:N0}B -> OGG={oggBytes.Length:N0}B ({ratio:F1}% of WAV) in {swEnc.ElapsedMilliseconds}ms");
    if (oggBytes.Length < 100 || oggBytes[0] != (byte)'O' || oggBytes[1] != (byte)'g' || oggBytes[2] != (byte)'g' || oggBytes[3] != (byte)'S')
    {
        Console.Error.WriteLine("FAIL: Ogg header magic 'OggS' missing!");
        return 1;
    }

    // 2. VAD + 多層ガードテスト
    var vad = new SimpleVad();
    var guard = new TranscriptGuard();
    var silenceVad = vad.AnalyzeAndTrim(silencePcm);
    var silenceDecision = guard.EvaluateBeforeStt(3.0, silenceVad);
    Console.WriteLine($"[2] Silence VAD guard: HasSpeech={silenceVad.HasSpeech}, Accepted={silenceDecision.Accepted}, Reason={silenceDecision.RejectReason}");
    if (silenceDecision.Accepted)
    {
        Console.Error.WriteLine("FAIL: Silence was NOT rejected by pre-STT guard!");
        return 1;
    }

    var shortAudio = new byte[WavEncoder.BytesPerSecond / 5]; // 0.2秒
    var shortDecision = guard.EvaluateBeforeStt(0.2, vad.AnalyzeAndTrim(shortAudio));
    if (shortDecision.Accepted)
    {
        Console.Error.WriteLine("FAIL: Too-short audio (0.2s) was NOT rejected!");
        return 1;
    }

    // 「はい」のような極短文が落ちないことを確認
    var toneVad = vad.AnalyzeAndTrim(syntheticSpeech);
    var haiResult = new SttResult("はい", SttProviderKind.Groq, "whisper-large-v3-turbo", 400, 0.8, NoSpeechProb: 0.05, AvgLogProb: -0.2);
    var haiDecision = guard.EvaluateAfterStt(haiResult, toneVad, canFallbackToLocal: true);
    Console.WriteLine($"[3] Short valid utterance 'はい': Accepted={haiDecision.Accepted}");
    if (!haiDecision.Accepted)
    {
        Console.Error.WriteLine("FAIL: Valid short utterance 'はい' was falsely rejected!");
        return 1;
    }

    // ローカル整形テスト
    var proc = new LocalRuleTextProcessor { Enabled = true, RemoveFillers = true };
    string cleaned = await proc.ProcessAsync("  えーっと、明日の会議は14時からです  ", CancellationToken.None);
    Console.WriteLine($"[4] Local post-process: '{cleaned}'");
    if (cleaned != "明日の会議は14時からです")
    {
        Console.Error.WriteLine($"FAIL: Unexpected cleaned text: '{cleaned}'");
        return 1;
    }

    // 予算ガードテスト
    string tmpUsage = Path.Combine(Path.GetTempPath(), $"qv_budget_test_{Guid.NewGuid():N}.json");
    try
    {
        var bg = new BudgetGuard(tmpUsage) { MonthlyBudgetJpy = 500, UsdToJpyRate = 155 };
        var (groqBilled, groqUsd) = BudgetGuard.EstimateCost(SttProviderKind.Groq, "whisper-large-v3-turbo", 5.0);
        Console.WriteLine($"[5] Budget estimate (5s Groq): billed={groqBilled}s, cost=${groqUsd:F6} (¥{groqUsd * 155:F3}/call -> ¥{groqUsd * 155 * 1500:F1}/1500calls)");
        var (_, openaiMiniUsd) = BudgetGuard.EstimateCost(SttProviderKind.OpenAi, "gpt-4o-mini-transcribe", 5.0);
        Console.WriteLine($"    Budget estimate (5s OpenAI mini): cost=${openaiMiniUsd:F6} (¥{openaiMiniUsd * 155 * 1500:F1}/1500calls)");
        var (_, googleUsd) = BudgetGuard.EstimateCost(SttProviderKind.GoogleV2, "short", 5.0);
        Console.WriteLine($"    Budget estimate (5s Google V2): cost=${googleUsd:F6} (¥{googleUsd * 155 * 1500:F1}/1500calls)");
    }
    finally
    {
        if (File.Exists(tmpUsage)) File.Delete(tmpUsage);
    }

    // 3. whisper-server 遅延起動・推論・verbose_json・メモリ・プロセス終了解放テスト
    Console.WriteLine($"[6] Testing whisper-server lifecycle ({Path.GetFileName(modelPath)})...");
    using var worker = new WhisperWorkerManager(whisperExe, modelPath) { Threads = 6, UseGpu = false };
    var localEngine = new WhisperServerSttEngine(worker);

    var swStart = Stopwatch.StartNew();
    var uri = await worker.EnsureRunningAsync(CancellationToken.None);
    swStart.Stop();
    double memAfterLoad = worker.GetWorkingSetMb();
    Console.WriteLine($"    Startup ready at {uri} in {swStart.ElapsedMilliseconds}ms, WorkingSet={memAfterLoad}MB");

    // 1回目推論（3秒無音）
    var req1 = new SttRequest(Guid.NewGuid(), silencePcm, 3.0, "ja", "Antigravity, WebView2");
    var res1 = await localEngine.TranscribeAsync(req1, CancellationToken.None);
    Console.WriteLine($"    Inference #1 (3s silence): {res1.ElapsedMs:F0}ms, text='{res1.Text}', no_speech={res1.NoSpeechProb:F3}, avg_logprob={res1.AvgLogProb:F3}");

    // 2回目推論（常駐再利用の確認: 5秒トーン）
    var req2 = new SttRequest(Guid.NewGuid(), syntheticSpeech, 5.0, "ja", "Antigravity, WebView2");
    var res2 = await localEngine.TranscribeAsync(req2, CancellationToken.None);
    double memAfterInf = worker.GetWorkingSetMb();
    Console.WriteLine($"    Inference #2 (5s tone, warm): {res2.ElapsedMs:F0}ms, text='{res2.Text}', WorkingSet={memAfterInf}MB");

    // 即時解放テスト
    worker.ReleaseNow("smoke test cleanup");
    Console.WriteLine($"    After ReleaseNow: IsRunning={worker.IsRunning}, WorkingSet={worker.GetWorkingSetMb()}MB");
    if (worker.IsRunning)
    {
        Console.Error.WriteLine("FAIL: whisper-server process did not exit on ReleaseNow!");
        return 1;
    }

    // 4. CER メトリクステスト
    double cer0 = EvalMetrics.ComputeCer("予算上限は月額500円に設定します。", "予算上限は月額500円に設定します");
    Console.WriteLine($"[7] CER sanity check: exact={cer0:F3}");
    if (cer0 != 0.0)
    {
        Console.Error.WriteLine("FAIL: CER normalization failed!");
        return 1;
    }

    Console.WriteLine("=== ALL M0 SMOKE TESTS PASSED ===");
    return 0;
}

static async Task<int> RunRecordInteractiveAsync(string promptsPath, string recordingsDir, string[] extraArgs)
{
    Directory.CreateDirectory(recordingsDir);

    // --only 31 / --only 09,28,31 : 指定した id だけ録り直す
    var onlyIds = (GetOption(extraArgs, "--only") ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(x => x.PadLeft(2, '0'))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
    var prompts = JsonSerializer.Deserialize<List<EvalPromptItem>>(
        await File.ReadAllTextAsync(promptsPath),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();

    if (onlyIds.Count > 0) prompts = prompts.Where(x => onlyIds.Contains(x.Id)).ToList();

    if (prompts.Count == 0)
    {
        Console.Error.WriteLine("--only で指定した id が prompts_ja.json にありません。");
        return 1;
    }

    Console.WriteLine($"評価セット録音モード ({prompts.Count} 発話)"
        + (onlyIds.Count > 0 ? $"  --only {string.Join(",", onlyIds)}" : ""));
    Console.WriteLine("各発話で Enter を押して録音開始、もう一度 Enter で録音停止します。's' でスキップ、'q' で終了。\n");

    using var recorder = new WasapiRecorder { MaxDurationSeconds = 30 };

    foreach (var item in prompts)
    {
        string outPath = Path.Combine(recordingsDir, $"{item.Id}_{item.Category}.wav");
        string existsMark = File.Exists(outPath) ? " [録音済]" : "";
        Console.WriteLine($"--- [{item.Id}] ({item.Category}){existsMark} ---");
        Console.WriteLine(string.IsNullOrEmpty(item.Text)
            ? "  (無音または生活雑音を 2〜3 秒録音してください)"
            : $"  読み上げ文: {item.Text}");

        Console.Write("Enter=開始 / s=スキップ / q=終了 > ");
        string? input = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (input == "q") break;
        if (input == "s") continue;

        recorder.Start();
        Console.Write("  [録音中...] Enter で停止 > ");
        Console.ReadLine();
        var stopRes = recorder.StopAndGetPcm16Mono16k();
        byte[] wav = WavEncoder.EncodePcm16Mono16k(stopRes.Pcm16Mono16k);
        await File.WriteAllBytesAsync(outPath, wav);
        Console.WriteLine($"  保存完了: {Path.GetFileName(outPath)} ({stopRes.DurationSeconds:F2}s)\n");
    }

    Console.WriteLine($"録音フォルダ: {recordingsDir}");
    return 0;
}

static async Task<int> RunBenchmarkAsync(string promptsPath, string recordingsDir, string whisperExe, string modelPath, string[] extraArgs)
{
    if (!Directory.Exists(recordingsDir))
    {
        Console.Error.WriteLine($"録音ファイルがありません。先に `QuickVoice.Bench record` を実行してください: {recordingsDir}");
        return 1;
    }

    var prompts = JsonSerializer.Deserialize<List<EvalPromptItem>>(
        await File.ReadAllTextAsync(promptsPath),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new();

    // --gain-db 12 : 録音し直さずに、読み込んだ PCM をソフト側で持ち上げて測る
    double gainDb = double.TryParse(GetOption(extraArgs, "--gain-db"), out double gdb) ? gdb : 0.0;

    // --normalize : 製品と同じピーク正規化を VAD の後に掛ける / --no-dict : 誤変換置換表を無効にする
    bool useNormalize = extraArgs.Contains("--normalize", StringComparer.OrdinalIgnoreCase);
    bool noDict = extraArgs.Contains("--no-dict", StringComparer.OrdinalIgnoreCase);

    string providersArg = GetOption(extraArgs, "--providers") ?? "local";
    var providerNames = providersArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    var secretStore = new SecretStore(AppPaths.SecretsFilePath);
    string? groqKey = GetOption(extraArgs, "--groq-key")
                   ?? Environment.GetEnvironmentVariable("GROQ_API_KEY")
                   ?? Environment.GetEnvironmentVariable("GROQ_API_KEY", EnvironmentVariableTarget.User)
                   ?? secretStore.GetSecret("groq_api_key");
    string? openAiKey = GetOption(extraArgs, "--openai-key")
                     ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY")
                     ?? Environment.GetEnvironmentVariable("OPENAI_API_KEY", EnvironmentVariableTarget.User)
                     ?? secretStore.GetSecret("openai_api_key");
    string? geminiKey = GetOption(extraArgs, "--gemini-key")
                     ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY")
                     ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY", EnvironmentVariableTarget.User)
                     ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY")
                     ?? Environment.GetEnvironmentVariable("GOOGLE_API_KEY", EnvironmentVariableTarget.User)
                     ?? secretStore.GetSecret("gemini_api_key");
    string geminiModel = GetOption(extraArgs, "--gemini-model") ?? "gemini-transcribe-1";
    string? onlyId = GetOption(extraArgs, "--only");
    string? googleToken = GetOption(extraArgs, "--google-token")
                       ?? Environment.GetEnvironmentVariable("GOOGLE_ACCESS_TOKEN")
                       ?? secretStore.GetSecret("google_access_token");
    string? googleProj = GetOption(extraArgs, "--google-project") ?? Environment.GetEnvironmentVariable("GOOGLE_PROJECT_ID");

    using var worker = new WhisperWorkerManager(whisperExe, modelPath) { Threads = 6, UseGpu = false };
    var engines = new List<ISttEngine>();
    foreach (string p in providerNames)
    {
        switch (p.ToLowerInvariant())
        {
            case "local":
                engines.Add(new WhisperServerSttEngine(worker));
                break;
            case "groq":
                engines.Add(new GroqSttEngine(() => groqKey) { Timeout = TimeSpan.FromSeconds(15) });
                break;
            case "openai":
                engines.Add(new OpenAiSttEngine(() => openAiKey) { Timeout = TimeSpan.FromSeconds(15) });
                break;
            case "gemini":
                engines.Add(new GeminiSttEngine(() => geminiKey) { ModelName = geminiModel, TranscriptionMode = "verbatim", Timeout = TimeSpan.FromSeconds(15) });
                break;
            case "gemini-smart":
                engines.Add(new GeminiSttEngine(() => geminiKey) { ModelName = geminiModel, TranscriptionMode = "smart", Timeout = TimeSpan.FromSeconds(15) });
                break;
            case "google":
                engines.Add(new GoogleV2SttEngine(() => googleToken) { ProjectId = googleProj ?? "", Timeout = TimeSpan.FromSeconds(15) });
                break;
        }
    }

    var vad = new SimpleVad();
    var guard = new TranscriptGuard();
    var postProc = new LocalRuleTextProcessor { Enabled = true, RemoveFillers = true };
    var dictProc = new DictionaryReplaceProcessor { Enabled = !noDict, Rules = new AppSettings().CorrectionDictionary };
    const string dictHint = "Antigravity, WebView2, TrySuspend, whisper.cpp, small-q5_1, Groq, whisper-large-v3-turbo, Ryzen 5 5500, GTX 1660 Super, DPAPI, GitHub, Pull Request, README, CHANGELOG, TypeScript, Docker Compose, 西日暮里, 御徒町";

    int delayOverrideMs = int.TryParse(GetOption(extraArgs, "--delay-ms"), out int dms) ? dms : -1;

    foreach (var engine in engines)
    {
        Console.WriteLine($"\n==================== {engine.DisplayName} ===================="
            + (gainDb != 0.0 ? $"\n  入力ゲイン: {gainDb:+0.0;-0.0} dB（録音ファイルはそのまま、測定時のみ）" : "")
            + (useNormalize ? $"\n  ピーク正規化: ON（目標 {PeakNormalizer.DefaultTargetDbFs:0.0} dBFS）" : "")
            + (dictProc.Enabled ? $"\n  誤変換置換表: {dictProc.RuleCount} 件" : "\n  誤変換置換表: OFF"));
        var metrics = new List<EvalSampleMetrics>();
        // クラウドの無料枠は 20 RPM。待たずに連投すると 21 件目から 429 になるので既定で 3.2 秒空ける。
        int throttleMs = delayOverrideMs >= 0 ? delayOverrideMs : (engine is WhisperServerSttEngine ? 0 : 3200);
        bool firstCall = true;

        foreach (var item in prompts)
        {
            if (!string.IsNullOrWhiteSpace(onlyId) && !string.Equals(item.Id, onlyId, StringComparison.OrdinalIgnoreCase))
                continue;

            string wavPath = Path.Combine(recordingsDir, $"{item.Id}_{item.Category}.wav");
            if (!File.Exists(wavPath)) continue;

            byte[] pcm = WavEncoder.ReadPcm16Mono16kFromWavFile(wavPath);
            if (gainDb != 0.0) pcm = ApplyGainDb(pcm, gainDb, out _, item.Id);
            double origDur = WavEncoder.GetDurationSeconds(pcm.Length);
            var vadRes = vad.AnalyzeAndTrim(pcm);
            var preDecision = guard.EvaluateBeforeStt(origDur, vadRes);

            bool isSilenceCase = item.Category == "silence_noise";

            if (!preDecision.Accepted)
            {
                metrics.Add(new EvalSampleMetrics(item.Id, item.Category, item.Text, "", isSilenceCase ? 0.0 : 1.0, isSilenceCase, false, 0, origDur, true, preDecision.RejectReason));
                Console.WriteLine($"[{item.Id}] ({item.Category}) PRE-REJECTED: {preDecision.RejectReason}");
                continue;
            }

            try
            {
                if (throttleMs > 0 && !firstCall) await Task.Delay(throttleMs);
                firstCall = false;

                if (useNormalize) PeakNormalizer.NormalizeInPlace(vadRes.TrimmedPcm16);

                var req = new SttRequest(Guid.NewGuid(), vadRes.TrimmedPcm16, vadRes.TrimmedDurationSeconds, "ja", dictHint);
                SttResult res;
                try
                {
                    res = await engine.TranscribeAsync(req, CancellationToken.None);
                }
                catch (Exception rateEx) when (rateEx.Message.Contains("429"))
                {
                    // レート上限。計測の取りこぼしを防ぐため一度だけ待って再試行する
                    // （製品側は仕様どおり再試行せず、同じ録音バッファでローカルへ落とす）
                    Console.WriteLine($"[{item.Id}] 429: 10 秒待って再試行します");
                    await Task.Delay(10_000);
                    res = await engine.TranscribeAsync(req, CancellationToken.None);
                }
                var postDecision = guard.EvaluateAfterStt(res, vadRes, canFallbackToLocal: false);
                string finalText = postDecision.Accepted ? await postProc.ProcessAsync(res.Text, CancellationToken.None) : "";
                if (finalText.Length > 0) finalText = await dictProc.ProcessAsync(finalText, CancellationToken.None);

                double cer = EvalMetrics.ComputeCer(item.Text, finalText);
                bool exact = EvalMetrics.NormalizeForCer(item.Text) == EvalMetrics.NormalizeForCer(finalText);
                bool silenceFp = isSilenceCase && !string.IsNullOrWhiteSpace(finalText);

                metrics.Add(new EvalSampleMetrics(item.Id, item.Category, item.Text, finalText, cer, exact, silenceFp, res.ElapsedMs, vadRes.TrimmedDurationSeconds, true, null));
                string usageNote = engine is GeminiSttEngine ge && (ge.LastInputTokens.HasValue || ge.LastOutputTokens.HasValue)
                    ? $" [tok in={ge.LastInputTokens} out={ge.LastOutputTokens}]"
                    : "";
                Console.WriteLine($"[{item.Id}] {res.ElapsedMs,5:F0}ms CER={cer:F2} | '{finalText}' (ref: '{item.Text}'){usageNote}");
            }
            catch (Exception ex)
            {
                metrics.Add(new EvalSampleMetrics(item.Id, item.Category, item.Text, "", 1.0, false, false, 0, origDur, false, ex.Message));
                Console.WriteLine($"[{item.Id}] ERROR: {ex.Message}");
            }
        }

        var speechCases = metrics.Where(m => m.Category != "silence_noise").ToList();
        var silenceCases = metrics.Where(m => m.Category == "silence_noise").ToList();
        var properNumCases = speechCases.Where(m => m.Category is "proper_noun" or "product_tech" or "numbers").ToList();
        var latencies = speechCases.Where(m => m.Succeeded && m.ElapsedMs > 0).Select(m => m.ElapsedMs).ToList();

        // API エラーは精度ではないので平均から外す。CER=1.0 として混ぜると数字が読めなくなる
        var scored = speechCases.Where(m => m.Succeeded).ToList();
        var scoredProperNum = properNumCases.Where(m => m.Succeeded).ToList();
        int failedCount = speechCases.Count - scored.Count;

        double avgCer = scored.Count > 0 ? scored.Average(m => m.Cer) : 0;
        double exactRate = scored.Count > 0 ? scored.Count(m => m.ExactMatch) * 100.0 / scored.Count : 0;
        double properExact = scoredProperNum.Count > 0 ? scoredProperNum.Count(m => m.ExactMatch) * 100.0 / scoredProperNum.Count : 0;
        int silenceFpCount = silenceCases.Count(m => m.SilenceFalsePositive);
        double p50 = EvalMetrics.Percentile(latencies, 0.50);
        double p95 = EvalMetrics.Percentile(latencies, 0.95);
        double avgDur = speechCases.Count > 0 ? speechCases.Average(m => m.AudioDurationSeconds) : 5.0;
        var (_, estUsdPerCall) = BudgetGuard.EstimateCost(engine.ProviderKind, engine.DisplayName, avgDur);

        Console.WriteLine($"\n--- Summary: {engine.DisplayName} ---");
        Console.WriteLine($"  Samples: {scored.Count} scored speech + {silenceCases.Count} silence"
            + (failedCount > 0 ? $"   ※API エラー {failedCount} 件は平均から除外（測れていない）" : ""));
        Console.WriteLine($"  Avg CER: {avgCer:P1}");
        Console.WriteLine($"  Exact match (no-edit rate): {exactRate:F1}%");
        Console.WriteLine($"  Proper noun / Product / Numbers exact rate: {properExact:F1}%  ({scoredProperNum.Count(m => m.ExactMatch)}/{scoredProperNum.Count})");
        Console.WriteLine($"  Silence false positives: {silenceFpCount} / {silenceCases.Count}");
        Console.WriteLine($"  API failures: {failedCount}");
        Console.WriteLine($"  Latency p50={p50:F0}ms, p95={p95:F0}ms");
        Console.WriteLine($"  Est monthly cost (1,500 calls/mo @ avg {avgDur:F1}s): ¥{estUsdPerCall * 155 * 1500:F1}");

        // 数字・固有名詞の誤り詳細（発話 ID 付き）
        var digitRegex = new System.Text.RegularExpressions.Regex(@"\d+(?:[.,]\d+)*");
        var digitMismatches = scored.Where(m =>
        {
            var rDigits = digitRegex.Matches(m.Reference.Normalize(System.Text.NormalizationForm.FormKC)).Select(x => x.Value.Replace(",", "")).ToList();
            if (rDigits.Count == 0) return false;
            var hDigits = digitRegex.Matches(m.Hypothesis.Normalize(System.Text.NormalizationForm.FormKC)).Select(x => x.Value.Replace(",", "")).ToList();
            return !rDigits.SequenceEqual(hDigits);
        }).ToList();

        Console.WriteLine($"  Digit mismatches ({digitMismatches.Count}):");
        foreach (var dm in digitMismatches)
            Console.WriteLine($"    [{dm.Id}] ({dm.Category}) hyp='{dm.Hypothesis}' | ref='{dm.Reference}'");

        var properMismatches = scored.Where(m => m.Category is "proper_noun" or "product_tech" or "ja_en_mix" && !m.ExactMatch).ToList();
        Console.WriteLine($"  Proper/Tech/JaEn mismatches ({properMismatches.Count}):");
        foreach (var pm in properMismatches)
            Console.WriteLine($"    [{pm.Id}] ({pm.Category}) CER={pm.Cer:F2} hyp='{pm.Hypothesis}' | ref='{pm.Reference}'");
    }

    worker.ReleaseNow("benchmark finished");
    return 0;
}

static byte[] GenerateTonePcm16(double seconds, double freqHz, double amplitude)
{
    int sampleCount = (int)(WavEncoder.TargetSampleRate * seconds);
    byte[] pcm = new byte[sampleCount * 2];
    for (int i = 0; i < sampleCount; i++)
    {
        double t = (double)i / WavEncoder.TargetSampleRate;
        // 音声っぽく少し振幅変調
        double env = 0.5 + 0.5 * Math.Sin(2.0 * Math.PI * 3.0 * t);
        short sample = (short)(Math.Sin(2.0 * Math.PI * freqHz * t) * amplitude * env * short.MaxValue);
        pcm[i * 2] = (byte)(sample & 0xFF);
        pcm[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
    }
    return pcm;
}

static byte[] ApplyGainDb(byte[] pcm16, double db, out int clipped, string id)
{
    double factor = Math.Pow(10.0, db / 20.0);
    var outBytes = new byte[pcm16.Length];
    clipped = 0;
    for (int i = 0; i + 1 < pcm16.Length; i += 2)
    {
        short sample = (short)(pcm16[i] | (pcm16[i + 1] << 8));
        double v = sample * factor;
        if (v > 32767.0 || v < -32768.0) clipped++;
        short c = (short)Math.Clamp(v, -32768.0, 32767.0);
        outBytes[i] = (byte)(c & 0xFF);
        outBytes[i + 1] = (byte)((c >> 8) & 0xFF);
    }
    if (clipped > 0)
        Console.WriteLine($"[{id}] 警告: ゲインで {clipped} サンプルが振り切れました（歪んでいる可能性があります）");
    return outBytes;
}

static string? GetOption(string[] args, string name)
{
    for (int i = 0; i < args.Length - 1; i++)
    {
        if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
            return args[i + 1];
    }
    return null;
}

static string FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    for (int i = 0; i < 8 && dir != null; i++, dir = dir.Parent)
    {
        if (File.Exists(Path.Combine(dir.FullName, "QuickVoice.sln")))
            return dir.FullName;
    }
    return @"C:\All_AI_works\Speach_input";
}
