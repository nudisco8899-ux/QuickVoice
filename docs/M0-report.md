# M0 技術スパイク・調査レポート（QuickVoice）

作成日: 2026-11-30  
対象環境: Windows 11 / Ryzen 5 5500 (6C/12T) / RAM 16GB / GTX 1660 Super (6GB)

---

## 1. クラウド STT プロバイダー比較（最新料金・モデル・データ取り扱い）

利用前提: **1日 50 回 × 平均 5 秒 × 30 日 = 月 1,500 回（実発話 7,500 秒 = 125 分 ≒ 2.08 時間）**  
為替換算目安: 1 USD = ¥155

| プロバイダー | 推奨モデル | 単価 | 最低課金 / 端数処理 | 月間推定コスト（上限想定: 1,500回/月） | 学習利用 | データ保持 | 用語ヒント |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| **Groq** | `whisper-large-v3-turbo` | $0.04 / 音声時間（$0.000667 / 分） | **1リクエスト最低10秒課金** | 1,500回 × 10秒 = 4.17時間 → **$0.17（約 ¥26/月）** | なし（API既定） | 推論データ保持なし（障害/不正監視で最大30日の一時ログ例外あり） | `prompt` パラメータ |
| **OpenAI** | `gpt-4o-mini-transcribe` / `gpt-4o-transcribe`（※新 `gpt-transcribe` 移行可） | トークン課金: mini ≒ $0.003/分、通常 ≒ $0.006/分 | トークン従量（秒単位最低課金なし） | mini: **$0.38（約 ¥58/月）**<br>4o: **$0.75（約 ¥116/月）** | なし（API既定） | 不正監視ログ最大30日（ZDR対象契約で0日） | `prompt` パラメータ |
| **Google Cloud STT V2** | `short` / `chirp_2` / `chirp_3` | $0.016 / 分（標準V2、無料枠なし） | 1秒単位切り上げ | 125分 → **$2.00（約 ¥310/月）** | なし（データロギング既定OFF） | インメモリ処理（ロギングOFF時保持なし） | `adaptation` (`phrase_sets`) |

### コスト面の結論
- いずれのプロバイダーも、1日50回・平均5秒の短文利用では **月額 ¥26〜¥310** となり、上限目標（**月 ¥500**）内に十分収まる。
- **Groq (`whisper-large-v3-turbo`)** は 10 秒最低課金を織り込んでも **月約 ¥26** と最も低コストかつ低遅延であり、既定クラウド候補として設定。OpenAI / Google V2 も `ISttEngine` 抽象化により設定画面から切替可能。
- 各プロバイダー側でもハードリミット（月額利用上限）設定を併用する。

---

## 2. ホスト UI フレームワーク決定（M0-5）

**決定: C# / .NET 8 WinForms (`net8.0-windows`) + Microsoft.Web.WebView2**

- `NotifyIcon` が標準組み込みで軽量。
- `ShowWithoutActivation => true` + `WS_EX_NOACTIVATE` + `WM_MOUSEACTIVATE(MA_NOACTIVATE)` + `ShowWindow(SW_SHOWNOACTIVATE)` により、前面アプリからフォーカスを奪わない表示が確実。
- `Form.WndProc` で `WM_HOTKEY` / `TaskbarCreated`（Explorer再起動復帰）/ `WM_WTSSESSION_CHANGE`（PCロック）/ `WM_POWERBROADCAST`（スリープ復帰）/ `WM_DPICHANGED` を一元処理可能。

---

## 3. ローカル ASR ワーカー方式決定（M0-6）

**決定: `whisper-server.exe` 子プロセス方式（`127.0.0.1` 動的ポート、HTTP `/inference`）**

- 遅延ロード（通常待機時は未起動 → RAM/VRAM 0）、起動中はモデル常駐再利用。
- アイドル5分・PCロック・スリープ復帰・全画面アプリ・ハング時に `Process.Kill(entireProcessTree: true)` で確実にメモリ解放。
- `verbose_json` で `no_speech_prob` / `avg_logprob` を取得し、多層ガードに活用。

---

## 4. 実機スパイク実測結果（M0-5 / M0-6 / M0-7）

### 4.1 音声圧縮 & ローカル whisper.cpp 実測 (`QuickVoice.Bench smoke`)
- **Ogg/Opus 圧縮（5秒 16kHz mono PCM）**: WAV 160,044 B → **OGG 11,683 B（7.3% / 約 1/14 に圧縮）**
- **`whisper-server.exe` (`b5907`, `ggml-small-q5_1.bin`, CPU 6スレッド `--no-gpu`)**:
  - 遅延起動時間: **6,087 ms**（WorkingSet: **295.8 MB**）
  - 常駐後の推論（5秒音声）: **5,889 ms**（WorkingSet: **423.8 MB**）
  - `ReleaseNow()` プロセス終了後: `IsRunning = False`, WorkingSet **0 MB**
  - 無音入力時の観測: 無音を直接渡すと幻聴出力が生じるが、`avg_logprob = -3.084`（多層ガード閾値 `-1.25` 未満）かつ送信前 VAD で 100% 遮断されることを確認。

### 4.2 C# ホスト + WebView2 セルフテスト実測 (`QuickVoice.exe --m0-selftest`)
- **WebView2 先行生成**: `True`（約 460 ms）
- **グローバルホットキー (`RegisterHotKey`, `MOD_NOREPEAT`, `Ctrl+Alt+Space`)**: `True`（Win32Error = 0）
  - ※ `Ctrl+Shift+Space` は Windows IME 等と競合しやすいため、既定値を `Ctrl+Alt+Space` に変更。
- **非アクティブ表示**: `NoActivateFocusPreserved = True`（前面 HWND のフォーカスを奪わない）
- **WebView2 休止／復帰 (`TrySuspend` / `Resume`)**: 初期休止・表示時復帰・非表示時再休止の動作を実機確認。
- **常駐時メモリ（ホストプロセス）**: **約 67〜75 MB**（目標 300 MB 以下を大幅にクリア）、待機中ローカルワーカー未起動（VRAM 0）。

### 4.3 M0-7 経路判定
- ローカル CPU (`small-q5_1`) 単体では推論に約 5.9 秒（初回ロード含め約 12 秒）かかるため、短文入力の目標レイテンシ（**p50 ≤ 1 秒、p95 ≤ 2 秒**）を満たすには **クラウド主経路（既定 Groq `whisper-large-v3-turbo`）＋ローカル `whisper.cpp` 自動フォールバック** のハイブリッド構成が妥当と判断。
- 本人の声による 35 発話評価セット（`eval/prompts_ja.json`）は `QuickVoice.Bench record` → `QuickVoice.Bench run --providers groq,local` でいつでも実測・比較可能。
