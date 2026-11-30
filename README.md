# QuickVoice — 短文入力向け音声入力アプリ（Windows 11）

ブラウザ内外を問わず、日本語の短文（メモ・下書き・指示文・検索語）を音声で素早く入力し、確定テキストをクリップボードへコピーする常駐型デスクトップアプリです。  
**クラウド STT（主経路）＋ ローカル whisper.cpp（従経路・遅延起動フォールバック）** のハイブリッド構成で、低遅延・高精度・月額数百円以内（予算ガード付き）を両立します。

---

## クイックスタート（開発環境不要の単体実行）

発行済み実行ファイルは `.NET` SDK や PATH に依存せず、そのまま起動できます。

1. `publish\win-x64\QuickVoice.exe` をダブルクリックして起動します。
2. 初回起動時に **外部音声送信に関する同意ダイアログ** が表示されます。
   - **同意してクラウド＋ローカルで開始**：Groq / OpenAI / Google V2 優先＋失敗時ローカル自動切替
   - **同意しない（ローカル専用で開始）**：外部送信を一切行わずローカル `whisper.cpp` のみで動作
3. タスクトレイのアイコンを右クリック → **「設定...」** → **「API キー (暗号化保管)」** タブで、お使いの Groq API キー（または OpenAI / Google）を登録します（Windows DPAPI で暗号化保管され、平文保存や WebView への受け渡しは一切行いません）。
4. **`Ctrl + Alt + Space`**（設定で変更可能）を押すと、前面アプリのフォーカスを奪わずに録音開始します。話し終わったらもう一度 **`Ctrl + Alt + Space`** で録音停止 → 認識 → クリップボードへコピー → 自動で非表示になります。
5. 途中でやめたいときは **`Esc`** を押すと即キャンセルされます（キャンセル後にクリップボードが書き換わることはありません）。

---

## 主な機能と設計

- **非アクティブ表示**: `WS_EX_NOACTIVATE` / `SW_SHOWNOACTIVATE` / `WM_MOUSEACTIVATE(MA_NOACTIVATE)` により、ブラウザやエディタからフォーカスを奪いません。
- **WebView2 省リソース常駐**: 起動後アイドル時に先行生成して即 `TrySuspend`、表示時のみ `Resume`。非表示中は JS の `requestAnimationFrame` も停止します。録音開始は WebView の準備に依存しません。
- **ハイブリッド STT & 予算ガード**:
  - 送信前に 16kHz モノラル PCM を Ogg/Opus へメモリ圧縮（生 WAV の約 7〜15%）。
  - クラウドは短タイムアウト（既定 3 秒）・リトライなし。失敗／タイムアウト／通信断時は **同じ録音バッファ** で即座にローカル `whisper.cpp`（`ggml-small-q5_1.bin` CPU）へフォールバックします（録り直し不要）。
  - 月間の送信秒数・推定コストをローカル累計し、上限（既定 **¥500/月**）に達したら自動でローカル経路へ降格し、トレイ通知を出します。
  - **二重防衛の推奨**: 各プロバイダー側の管理画面でも月額上限（ハードリミット）を設定してください（Groq Console: Settings → Limits / OpenAI Platform: Organization → Limits / Google Cloud: Billing → Budgets）。
- **ローカルワーカーの自動解放**: 通常待機時は未起動（RAM/VRAM 0）。初回ローカル認識時に遅延ロードし、既定 **5 分** アイドル・PC ロック・スリープ復帰・全画面アプリ検出時にプロセスごと終了してメモリを完全に解放します。
- **多層空入力・誤爆ガード**: 録音長下限（0.4秒）・VAD 発話判定（無音はクラウド送信しない）・信頼度（`no_speech_prob` / `avg_logprob`）・空白除去後チェック。「はい」などの正当な極短文は落としません。
- **クリップボード安全確定**: 20ms × 5 回リトライ。最終失敗時は結果テキストと「再コピー」ボタンを表示して黙って消えません。設定で Windows クリップボード履歴（Win+V）やクラウド同期からの除外も選べます。

---

## M0 評価セット録音＆ベンチマーク（自分の声で実測する）

`eval/prompts_ja.json` に日本語短文・固有名詞・製品名・日英混在・数字・無音/雑音の計 35 発話を用意しています。

```powershell
# 1. 自分の声で 35 発話を録音（eval/recordings/ へ保存）
C:\Users\sonic\.dotnet\dotnet.exe run --project src\QuickVoice.Bench -- record

# 2. Groq とローカル whisper.cpp を同一 WAV で比較計測（CER・無修正率・p50/p95・無音誤確定・推定月額）
$env:GROQ_API_KEY = "gsk_..."
C:\Users\sonic\.dotnet\dotnet.exe run --project src\QuickVoice.Bench -- run --providers groq,local
```

---

## プロジェクト構成

- `src/QuickVoice.Core` — WASAPI 録音・リサンプル・VAD・Ogg/Opus 圧縮・`ISttEngine`（Groq / OpenAI / Google V2 / whisper-server）・多層ガード・後処理パイプライン・予算ガード・DPAPI シークレット保管・CER 計測
- `src/QuickVoice.Host` — WinForms + WebView2 常駐ホスト（トレイ・ホットキー・非アクティブ表示・状態機械・セッション競合制御・クリップボード書込）
- `src/QuickVoice.Bench` — M0 評価セット録音・マルチプロバイダー比較・スモーク検証 CLI
- `src/QuickVoice.Tests` — xUnit 自動テスト（10 テスト）
- `runtime/` — `whisper-server.exe`（CPU x64）および `ggml-small-q5_1.bin`
- `publish/win-x64/` — self-contained 発行物（開発環境不要で単独起動可能）
- `docs/M0-report.md` — M0 調査・技術スパイク・実測レポート
