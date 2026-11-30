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
        Assert.Equal(85, s.OverlayOpacityPercent);
        Assert.Equal(150, s.OverlayFadeDurationMs);
    }
}
