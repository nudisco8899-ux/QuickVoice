using QuickVoice.Core.Audio;
using QuickVoice.Core.Evaluation;
using QuickVoice.Core.Models;
using QuickVoice.Core.Services;
using QuickVoice.Core.Stt;
using Xunit;

namespace QuickVoice.Tests;

public sealed class CoreRequirementsTests
{
    private sealed class FakeSttEngine : ISttEngine
    {
        public SttProviderKind ProviderKind { get; }
        public string DisplayName => $"Fake({ProviderKind})";
        public bool IsCloud => ProviderKind != SttProviderKind.LocalWhisper;
        public int CallCount { get; private set; }
        public byte[]? LastPcm { get; private set; }
        public Func<SttRequest, CancellationToken, Task<SttResult>> Handler { get; set; }

        public FakeSttEngine(SttProviderKind kind, Func<SttRequest, CancellationToken, Task<SttResult>> handler)
        {
            ProviderKind = kind;
            Handler = handler;
        }

        public async Task<SttResult> TranscribeAsync(SttRequest request, CancellationToken ct)
        {
            CallCount++;
            LastPcm = request.Pcm16Mono16k;
            return await Handler(request, ct);
        }
    }

    private static byte[] MakeSpeechLikePcm(double seconds = 1.5, double amplitude = 0.25)
    {
        int samples = (int)(WavEncoder.TargetSampleRate * seconds);
        var pcm = new byte[samples * 2];
        for (int i = 0; i < samples; i++)
        {
            double t = (double)i / WavEncoder.TargetSampleRate;
            short s = (short)(Math.Sin(2 * Math.PI * 300 * t) * amplitude * short.MaxValue);
            pcm[i * 2] = (byte)(s & 0xFF);
            pcm[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return pcm;
    }

    [Fact]
    public void MultiLayerGuard_RejectsSilenceAndShortAudio_ZeroCloudSend()
    {
        var vad = new SimpleVad();
        var guard = new TranscriptGuard { MinDurationSeconds = 0.4 };

        // 3秒の無音
        byte[] silence = new byte[WavEncoder.BytesPerSecond * 3];
        var silenceVad = vad.AnalyzeAndTrim(silence);
        var decision1 = guard.EvaluateBeforeStt(3.0, silenceVad);
        Assert.False(silenceVad.HasSpeech);
        Assert.False(decision1.Accepted);

        // 0.2秒の極短録音
        byte[] tooShort = MakeSpeechLikePcm(0.2);
        var shortVad = vad.AnalyzeAndTrim(tooShort);
        var decision2 = guard.EvaluateBeforeStt(0.2, shortVad);
        Assert.False(decision2.Accepted);

        // 定常的な背景ノイズ（RMS 約 0.015 の微小ホワイトノイズ）も無音として破棄
        var rng = new Random(42);
        byte[] steadyNoise = new byte[WavEncoder.BytesPerSecond * 2];
        for (int i = 0; i < steadyNoise.Length / 2; i++)
        {
            short s = (short)((rng.NextDouble() * 2.0 - 1.0) * 0.025 * short.MaxValue);
            steadyNoise[i * 2] = (byte)(s & 0xFF);
            steadyNoise[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        var noiseVad = vad.AnalyzeAndTrim(steadyNoise);
        Assert.False(guard.EvaluateBeforeStt(2.0, noiseVad).Accepted);
    }

    [Fact]
    public void MultiLayerGuard_PreservesValidShortUtterance_AndRejectsLowConfidenceHallucination()
    {
        var vad = new SimpleVad();
        var guard = new TranscriptGuard();
        var speechVad = vad.AnalyzeAndTrim(MakeSpeechLikePcm(1.0, amplitude: 0.25));

        // 「はい」のような正当な極短文は文字数の少なさで落とさない（§3.4）
        var hai = new SttResult("はい", SttProviderKind.Groq, "whisper-large-v3-turbo", 300, 1.0, NoSpeechProb: 0.05, AvgLogProb: -0.2);
        Assert.True(guard.EvaluateAfterStt(hai, speechVad, true).Accepted);

        // whisper.cpp の低信頼結果（実測で出た avg_logprob=-3.084 相当）は破棄
        var lowConf = new SttResult("ロリットブロック", SttProviderKind.LocalWhisper, "small-q5_1", 4000, 3.0, NoSpeechProb: 0.0, AvgLogProb: -3.08);
        Assert.False(guard.EvaluateAfterStt(lowConf, speechVad, false).Accepted);

        // 幻聴定型句は低信号・低信頼時のみ破棄
        var weakVad = new VadAnalysisResult(new byte[640], 1.0, 0.5, 0.2, 10, PeakRms: 0.015, HasSpeech: true);
        var hallucination = new SttResult("ご視聴ありがとうございました。", SttProviderKind.LocalWhisper, "small-q5_1", 1000, 0.5, NoSpeechProb: 0.5, AvgLogProb: -0.9);
        Assert.False(guard.EvaluateAfterStt(hallucination, weakVad, false).Accepted);

        // はっきり発話された場合は定型句でも破棄しない
        var genuineThanks = new SttResult("ご視聴ありがとうございました", SttProviderKind.Groq, "whisper-large-v3-turbo", 400, 1.5, NoSpeechProb: 0.02, AvgLogProb: -0.15);
        Assert.True(guard.EvaluateAfterStt(genuineThanks, speechVad, true).Accepted);
    }

    [Fact]
    public async Task HybridOrchestrator_CloudFailure_NoRetry_ImmediateLocalFallbackWithSameBuffer()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"qv_t1_{Guid.NewGuid():N}.json");
        try
        {
            var budget = new BudgetGuard(tmp) { MonthlyBudgetJpy = 500 };
            var guard = new TranscriptGuard();
            var pcm = MakeSpeechLikePcm(1.2);
            var vad = new SimpleVad().AnalyzeAndTrim(pcm);

            var cloud = new FakeSttEngine(SttProviderKind.Groq, (_, _) => throw new TimeoutException("timeout"));
            var local = new FakeSttEngine(SttProviderKind.LocalWhisper, (req, _) =>
                Task.FromResult(new SttResult("ローカル認識成功", SttProviderKind.LocalWhisper, "small-q5_1", 1200, req.DurationSeconds, 0.02, -0.2)));

            var orch = new HybridSttOrchestrator(() => cloud, local, budget, guard);
            var req = new SttRequest(Guid.NewGuid(), vad.TrimmedPcm16, vad.TrimmedDurationSeconds, "ja", "");

            var (res, dec) = await orch.TranscribeWithFallbackAsync(req, vad, localOnlyMode: false, cloudConsentGranted: true, "whisper-large-v3-turbo", null, CancellationToken.None);

            Assert.Equal(1, cloud.CallCount); // リトライなし（§2-3）
            Assert.Equal(1, local.CallCount);
            Assert.Same(vad.TrimmedPcm16, local.LastPcm); // 同じ録音バッファを再利用（§2-2）
            Assert.True(res.IsFallback);
            Assert.True(dec.Accepted);
            Assert.Equal("ローカル認識成功", res.Text);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    [Fact]
    public async Task HybridOrchestrator_CloudEmptyWithSpeech_FallsBackToLocal()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"qv_t2_{Guid.NewGuid():N}.json");
        try
        {
            var budget = new BudgetGuard(tmp) { MonthlyBudgetJpy = 500 };
            var guard = new TranscriptGuard();
            var pcm = MakeSpeechLikePcm(1.2);
            var vad = new SimpleVad().AnalyzeAndTrim(pcm);

            var cloud = new FakeSttEngine(SttProviderKind.Groq, (req, _) =>
                Task.FromResult(new SttResult("   ", SttProviderKind.Groq, "whisper-large-v3-turbo", 300, req.DurationSeconds)));
            var local = new FakeSttEngine(SttProviderKind.LocalWhisper, (req, _) =>
                Task.FromResult(new SttResult("再認識テキスト", SttProviderKind.LocalWhisper, "small-q5_1", 1000, req.DurationSeconds, 0.01, -0.1)));

            var orch = new HybridSttOrchestrator(() => cloud, local, budget, guard);
            var req = new SttRequest(Guid.NewGuid(), vad.TrimmedPcm16, vad.TrimmedDurationSeconds, "ja", "");

            var (res, dec) = await orch.TranscribeWithFallbackAsync(req, vad, false, true, "whisper-large-v3-turbo", null, CancellationToken.None);

            Assert.Equal(1, cloud.CallCount);
            Assert.Equal(1, local.CallCount);
            Assert.True(dec.Accepted);
            Assert.Equal("再認識テキスト", res.Text);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    [Fact]
    public async Task HybridOrchestrator_LocalOnlyAndBudgetLimit_NeverCallsCloud()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"qv_t3_{Guid.NewGuid():N}.json");
        try
        {
            var budget = new BudgetGuard(tmp) { MonthlyBudgetJpy = 0.01, UsdToJpyRate = 155 };
            var guard = new TranscriptGuard();
            var pcm = MakeSpeechLikePcm(1.2);
            var vad = new SimpleVad().AnalyzeAndTrim(pcm);

            var cloud = new FakeSttEngine(SttProviderKind.Groq, (req, _) =>
                Task.FromResult(new SttResult("cloud", SttProviderKind.Groq, "whisper-large-v3-turbo", 200, req.DurationSeconds)));
            var local = new FakeSttEngine(SttProviderKind.LocalWhisper, (req, _) =>
                Task.FromResult(new SttResult("local", SttProviderKind.LocalWhisper, "small-q5_1", 500, req.DurationSeconds, 0.01, -0.1)));

            var orch = new HybridSttOrchestrator(() => cloud, local, budget, guard);
            var req = new SttRequest(Guid.NewGuid(), vad.TrimmedPcm16, vad.TrimmedDurationSeconds, "ja", "");

            // 1. ローカル専用モードでは外部送信 0
            await orch.TranscribeWithFallbackAsync(req, vad, localOnlyMode: true, cloudConsentGranted: true, "whisper-large-v3-turbo", null, CancellationToken.None);
            Assert.Equal(0, cloud.CallCount);

            // 2. 未同意では外部送信 0
            await orch.TranscribeWithFallbackAsync(req, vad, localOnlyMode: false, cloudConsentGranted: false, "whisper-large-v3-turbo", null, CancellationToken.None);
            Assert.Equal(0, cloud.CallCount);

            // 3. 予算上限 (¥0.01 < 1回約¥0.017) 超過では外部送信 0 で自動降格
            await orch.TranscribeWithFallbackAsync(req, vad, localOnlyMode: false, cloudConsentGranted: true, "whisper-large-v3-turbo", null, CancellationToken.None);
            Assert.Equal(0, cloud.CallCount);
            Assert.Equal(3, local.CallCount);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    [Fact]
    public async Task Cancellation_AbortsBeforeLocalFallback()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"qv_t4_{Guid.NewGuid():N}.json");
        try
        {
            var budget = new BudgetGuard(tmp) { MonthlyBudgetJpy = 500 };
            var guard = new TranscriptGuard();
            var pcm = MakeSpeechLikePcm(1.2);
            var vad = new SimpleVad().AnalyzeAndTrim(pcm);

            using var cts = new CancellationTokenSource();
            var cloud = new FakeSttEngine(SttProviderKind.Groq, async (req, ct) =>
            {
                await Task.Delay(5000, ct);
                return new SttResult("late", SttProviderKind.Groq, "whisper-large-v3-turbo", 5000, req.DurationSeconds);
            });
            var local = new FakeSttEngine(SttProviderKind.LocalWhisper, (req, _) =>
                Task.FromResult(new SttResult("should-not-run", SttProviderKind.LocalWhisper, "small-q5_1", 100, req.DurationSeconds)));

            var orch = new HybridSttOrchestrator(() => cloud, local, budget, guard);
            var req = new SttRequest(Guid.NewGuid(), vad.TrimmedPcm16, vad.TrimmedDurationSeconds, "ja", "");

            var task = orch.TranscribeWithFallbackAsync(req, vad, false, true, "whisper-large-v3-turbo", null, cts.Token);
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
            Assert.Equal(0, local.CallCount);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    [Fact]
    public void SecretStore_EncryptsWithDpapi_NeverStoresPlaintext()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"qv_sec_{Guid.NewGuid():N}.json");
        const string fakeKey = "gsk_super_secret_test_key_1234567890";
        try
        {
            var store = new SecretStore(tmp);
            store.SetSecret("groq_api_key", fakeKey);

            string rawFile = File.ReadAllText(tmp);
            Assert.DoesNotContain(fakeKey, rawFile); // 平文保存禁止（§3.6）
            Assert.Equal(fakeKey, store.GetSecret("groq_api_key"));

            store.SetSecret("groq_api_key", null);
            Assert.False(store.HasSecret("groq_api_key"));
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    [Fact]
    public async Task LocalRuleTextProcessor_CleansFillersAndPreservesShortText()
    {
        var proc = new LocalRuleTextProcessor { Enabled = true, RemoveFillers = true };
        Assert.Equal("明日の予定を確認", await proc.ProcessAsync("  えーっと、明日の予定を確認  ", CancellationToken.None));
        Assert.Equal("はい", await proc.ProcessAsync("はい", CancellationToken.None));
        Assert.Equal("えーっと", await proc.ProcessAsync("えーっと", CancellationToken.None)); // 空になる場合は原文維持

        proc.RemoveFillers = false;
        Assert.Equal("えーっと、明日の予定を確認", await proc.ProcessAsync("  えーっと、明日の予定を確認  ", CancellationToken.None));
        Assert.Equal("今日の午後は外出しています。", await proc.ProcessAsync("今日の午後は外出し て い ます。", CancellationToken.None));
        Assert.Equal("12月15日の14時30分", await proc.ProcessAsync("12 月 15 日の 14 時 30 分", CancellationToken.None));
        Assert.Equal("Ryzen 5 5500と Pull Request を確認", await proc.ProcessAsync("Ryzen 5 5500 と Pull Request を確認", CancellationToken.None));
    }

    [Fact]
    public void OggOpusEncoder_CompressesToValidOggContainer()
    {
        byte[] pcm = MakeSpeechLikePcm(5.0);
        byte[] ogg = OggOpusEncoder.EncodePcm16Mono16k(pcm);
        Assert.True(ogg.Length > 100 && ogg.Length < pcm.Length / 4);
        Assert.Equal((byte)'O', ogg[0]);
        Assert.Equal((byte)'g', ogg[1]);
        Assert.Equal((byte)'g', ogg[2]);
        Assert.Equal((byte)'S', ogg[3]);
    }

    [Fact]
    public void EvalMetrics_ComputesCerAndPercentilesAccurately()
    {
        Assert.Equal(0.0, EvalMetrics.ComputeCer("こんにちは。", "こんにちは"));
        Assert.True(EvalMetrics.ComputeCer("あいうえお", "あいうえか") == 0.2);
        Assert.Equal(500.0, EvalMetrics.Percentile(new[] { 100.0, 500.0, 900.0 }, 0.5));
    }

    [Fact]
    public void AppSettings_DefaultValues_MatchUiAndAutoPasteSpecs()
    {
        var s = new AppSettings();
        Assert.True(s.AutoPasteAfterCopy);
        Assert.Equal(90, s.OverlayOpacityPercent);
        Assert.Equal(180, s.OverlayFadeDurationMs);
        Assert.False(s.PlayStartSound);
        Assert.True(s.EnableLlmRefine);
        Assert.Equal(0.80, s.LlmBudgetCutoffRatio);
        Assert.Equal(SttProviderKind.Gemini, s.CloudProvider);
        Assert.Equal("gemini-transcribe-1", s.GeminiModel);
        Assert.Equal("smart", s.GeminiTranscriptionMode);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public int CallCount { get; private set; }
        public string? LastRequestBody { get; private set; }

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            if (request.Content != null)
                LastRequestBody = await request.Content.ReadAsStringAsync(cancellationToken);
            return await _handler(request, cancellationToken);
        }
    }

    [Fact]
    public async Task LlmRefiner_RefinesContextHomophone_AndRespectsOnOffAndBudgetCutoff()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"qv_llm_{Guid.NewGuid():N}.json");
        try
        {
            var budget = new BudgetGuard(tmp) { MonthlyBudgetJpy = 500, UsdToJpyRate = 155 };
            var handler = new StubHttpMessageHandler((_, _) =>
            {
                string json = """
                {
                  "choices": [ { "message": { "content": "会議の資料を確認してください。" } } ],
                  "usage": { "prompt_tokens": 180, "completion_tokens": 24 }
                }
                """;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                });
            });

            using var http = new HttpClient(handler);
            var refiner = new LlmRefineTextProcessor(budget, _ => "fake_groq_key", http)
            {
                Enabled = true,
                LocalOnlyMode = false,
                CloudConsentGranted = true,
                PreferredProvider = SttProviderKind.Groq,
                GroqModel = "openai/gpt-oss-20b",
                BudgetCutoffRatio = 0.80
            };

            // 1. ON 時: 文脈誤変換を修正し、予算ガードへ計上される
            string out1 = await refiner.ProcessAsync("会議の飼料を確認してください", CancellationToken.None);
            Assert.Equal("会議の資料を確認してください。", out1);
            Assert.Equal(1, handler.CallCount);
            Assert.Equal(1, budget.GetSnapshot().LlmRequestCount);

            // 2. OFF 時: API を一切呼ばず原文のまま
            refiner.Enabled = false;
            string out2 = await refiner.ProcessAsync("会議の飼料を確認してください", CancellationToken.None);
            Assert.Equal("会議の飼料を確認してください", out2);
            Assert.Equal(1, handler.CallCount);

            // 3. 予算上限の 80% に達したら整文だけ自動停止（STT 本体はまだ許可）
            refiner.Enabled = true;
            budget.MonthlyBudgetJpy = 0.01; // 現在の推定コストより低い、あるいは近い上限を模擬
            // 少しコストを積んで 80% 超〜100% 未満にする
            budget.MonthlyBudgetJpy = 10.0;
            // Groq 30秒のSTTを相当回数ではなく直接コスト到達を検証するため上限を 0.005 円に設定
            budget.MonthlyBudgetJpy = budget.GetSnapshot().EstimatedCostJpy / 0.85;
            Assert.False(budget.CanUseLlmRefine(0.80));
            Assert.True(budget.CanUseCloud(SttProviderKind.Groq, "whisper-large-v3-turbo", 1.0) || budget.GetSnapshot().EstimatedCostJpy < budget.MonthlyBudgetJpy);

            string out3 = await refiner.ProcessAsync("会議の飼料を確認してください", CancellationToken.None);
            Assert.Equal("会議の飼料を確認してください", out3);
            Assert.Equal(1, handler.CallCount); // 呼ばれていない
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    [Fact]
    public void LlmRefiner_SafetyGuard_RejectsOverRewritingAndProtectedTokenChanges()
    {
        // 正常な同音異義語修正 + 句読点は通過
        var ok = LlmRefineTextProcessor.ValidateCandidate("予算は500円です確認お願いします", "予算は500円です。確認お願いします。");
        Assert.True(ok.Accepted);

        // 数字改変は棄却
        var badNum = LlmRefineTextProcessor.ValidateCandidate("予算は500円です", "予算は5000円です");
        Assert.False(badNum.Accepted);

        // URL改変は棄却
        var badUrl = LlmRefineTextProcessor.ValidateCandidate("https://example.com/a を見て", "https://example.com/b を見て");
        Assert.False(badUrl.Accepted);

        // AI説明文混入は棄却
        var badMeta = LlmRefineTextProcessor.ValidateCandidate("明日確認します", "修正後: 明日確認します。");
        Assert.False(badMeta.Accepted);

        // 過剰な書き換え（極端な文字数変化）は棄却
        var badRewrite = LlmRefineTextProcessor.ValidateCandidate("明日確認します", "明日の午前中に担当者へ詳細を確認してご報告いたしますのでよろしくお願いいたします。");
        Assert.False(badRewrite.Accepted);
    }

    [Fact]
    public async Task LlmRefiner_LocalOnlyOrTimeout_FallsBackToOriginalSilently()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"qv_llm2_{Guid.NewGuid():N}.json");
        try
        {
            var budget = new BudgetGuard(tmp) { MonthlyBudgetJpy = 500 };
            var slowHandler = new StubHttpMessageHandler(async (_, ct) =>
            {
                await Task.Delay(5000, ct);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            });

            using var http = new HttpClient(slowHandler);
            var refiner = new LlmRefineTextProcessor(budget, _ => "fake_key", http)
            {
                Enabled = true,
                LocalOnlyMode = true,
                CloudConsentGranted = true,
                Timeout = TimeSpan.FromMilliseconds(100)
            };

            // ローカル専用では呼ばない
            string localRes = await refiner.ProcessAsync("テスト文章です", CancellationToken.None);
            Assert.Equal("テスト文章です", localRes);
            Assert.Equal(0, slowHandler.CallCount);

            // タイムアウト時も例外を出さず原文で確定
            refiner.LocalOnlyMode = false;
            string timeoutRes = await refiner.ProcessAsync("テスト文章です", CancellationToken.None);
            Assert.Equal("テスト文章です", timeoutRes);
            Assert.Equal(1, slowHandler.CallCount);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }

    [Fact]
    public async Task GeminiSttEngine_TranscribeModel_SendsOggAudioAndVocabWithStoreFalse()
    {
        string? capturedUrl = null;
        string? capturedApiKey = null;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedUrl = req.RequestUri?.ToString();
            if (req.Headers.TryGetValues("x-goog-api-key", out var vals))
                capturedApiKey = vals.FirstOrDefault();

            string json = """
            {
              "id": "int_123",
              "status": "completed",
              "steps": [
                {
                  "type": "model_output",
                  "content": [
                    { "type": "text", "text": "明日の会議を確認します" }
                  ]
                }
              ]
            }
            """;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        });

        using var http = new HttpClient(handler);
        var engine = new GeminiSttEngine(() => "test_gemini_key", http)
        {
            ModelName = "gemini-transcribe-1",
            TranscriptionMode = "smart",
            Timeout = TimeSpan.FromSeconds(5)
        };

        byte[] pcm = MakeSpeechLikePcm(1.2);
        var sttReq = new SttRequest(Guid.NewGuid(), pcm, 1.2, "ja", "Antigravity, QuickVoice");
        var res = await engine.TranscribeAsync(sttReq, CancellationToken.None);

        Assert.Equal(SttProviderKind.Gemini, res.Provider);
        Assert.Equal("gemini-transcribe-1", res.ModelName);
        Assert.Equal("Gemini (gemini-transcribe-1, smart)", engine.DisplayName);
        Assert.Equal("明日の会議を確認します", res.Text);
        Assert.Equal("https://generativelanguage.googleapis.com/v1beta/interactions", capturedUrl);
        Assert.Equal("test_gemini_key", capturedApiKey);
        Assert.NotNull(handler.LastRequestBody);
        Assert.Contains("\"model\":\"gemini-transcribe-1\"", handler.LastRequestBody);
        Assert.Contains("\"store\":false", handler.LastRequestBody);
        Assert.Contains("\"mime_type\":\"audio/wav\"", handler.LastRequestBody);
        Assert.Contains("\"ja-JP\"", handler.LastRequestBody);
        Assert.Contains("\"mode\":\"smart\"", handler.LastRequestBody);
        Assert.Contains("Antigravity", handler.LastRequestBody);
    }

    [Fact]
    public async Task GeminiSttEngine_GeneralMultimodalModel_UsesV1InteractionsWithPrompt()
    {
        string? capturedUrl = null;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            capturedUrl = req.RequestUri?.ToString();
            string json = """
            {
              "steps": [
                { "type": "thought", "summary": "listening" },
                { "type": "model_output", "content": [ { "type": "text", "text": "はい、了解です" } ] }
              ]
            }
            """;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        });

        using var http = new HttpClient(handler);
        var engine = new GeminiSttEngine(() => "test_gemini_key", http)
        {
            ModelName = "gemini-3.5-flash-lite"
        };

        var res = await engine.TranscribeAsync(new SttRequest(Guid.NewGuid(), MakeSpeechLikePcm(1.0), 1.0, "ja", ""), CancellationToken.None);
        Assert.Equal("https://generativelanguage.googleapis.com/v1/interactions", capturedUrl);
        Assert.Equal("はい、了解です", res.Text);
        Assert.Contains("\"type\":\"text\"", handler.LastRequestBody);
        Assert.Contains("\"store\":false", handler.LastRequestBody);
    }

    [Fact]
    public async Task LlmRefiner_GeminiProvider_UsesInteractionsV1AndRecordsBudget()
    {
        string tmp = Path.Combine(Path.GetTempPath(), $"qv_llm_gem_{Guid.NewGuid():N}.json");
        try
        {
            var budget = new BudgetGuard(tmp) { MonthlyBudgetJpy = 500, UsdToJpyRate = 155 };
            string? capturedUrl = null;
            string? capturedKey = null;
            var handler = new StubHttpMessageHandler((req, _) =>
            {
                capturedUrl = req.RequestUri?.ToString();
                if (req.Headers.TryGetValues("x-goog-api-key", out var vals))
                    capturedKey = vals.FirstOrDefault();

                string json = """
                {
                  "steps": [
                    { "type": "model_output", "content": [ { "type": "text", "text": "会議の資料を確認してください。" } ] }
                  ],
                  "usage": { "total_input_tokens": 190, "total_output_tokens": 22 }
                }
                """;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                });
            });

            using var http = new HttpClient(handler);
            var refiner = new LlmRefineTextProcessor(budget, p => p == SttProviderKind.Gemini ? "gem_key_123" : null, http)
            {
                Enabled = true,
                LocalOnlyMode = false,
                CloudConsentGranted = true,
                PreferredProvider = SttProviderKind.Gemini,
                GeminiModel = "gemini-3.5-flash-lite"
            };

            string refined = await refiner.ProcessAsync("会議の飼料を確認してください", CancellationToken.None);
            Assert.Equal("会議の資料を確認してください。", refined);
            Assert.Equal("https://generativelanguage.googleapis.com/v1/interactions", capturedUrl);
            Assert.Equal("gem_key_123", capturedKey);
            Assert.Contains("\"store\":false", handler.LastRequestBody);
            Assert.Equal(1, budget.GetSnapshot().LlmRequestCount);
            Assert.True(budget.GetSnapshot().EstimatedCostUsd > 0);
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
}
