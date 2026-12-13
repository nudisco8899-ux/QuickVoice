# Antigravity 実装指示書：QuickVoice 翻訳モード（日本語→英語・確認表示つき）

この文書をそのまま Antigravity に渡して実装させるための指示書です。
設計判断は発注者との協議で確定済みです。判断に迷う箇所は、この文書の決定事項に従ってください。
既存の設計資料（`docs/design/`）と矛盾する場合は、この文書を優先し、最後に `docs/design/implementation.md` へ追記してください。

**前提ブランチ**：`feature/translation`（作成済み）。このブランチ上で実装すること。commit / push は発注者の指示があるまで行わないこと。

---

## 1. 目的

QuickVoice に「話した日本語を整形し、英語に翻訳し、両方を確認してから貼り付ける」モードを追加する。

通常モード（現行動作）は一切変えない。翻訳モードは、フットスイッチ等から送られる**同一ショートカットを素早く2回押す**ことで開始するセッション限定の経路とし、常時翻訳設定にはしない。

## 2. 確定事項（変更しないこと）

### 2.1 モード切替（ショートカット1回／2回）

- フットスイッチは従来どおり1つのショートカット（既定 `Ctrl+Alt+Space`、設定で変更可能）を送る。アプリ側に第2のショートカットは登録しない。
- 待機中（Idle）での1回目押し → 通常モードで録音開始（現行どおり即開始。開始を遅らせない）。
- 録音開始直後の2回目押し（既定 **500ms以内**、設定 `TranslationDoubleTapWindowMs`、範囲 250–1000ms でクランプ）→ そのセッションを翻訳モードへ切り替え、**録音は継続**する。UI表示を「翻訳モードで録音中…」に変え、経路バッジは「翻訳」とする。
- 録音中の押し（2回目押しの窓を過ぎた場合、および翻訳モードへの切替後の押し）→ 録音停止し、セッションのモードに従って後処理へ進む。
- 翻訳モードの確認表示中（後述）の押し → 確定（クリップボード保存＋貼り付け）として扱う。
- 認識中（Transcribing）／確定表示中（Commit）の押しは現行どおり無視する。
- 設定 `EnableDoubleTapTranslation`（既定 true）を false にすると、2回目押しは常に「停止」として扱い、従来動作のみになる。
- トレイ左クリック・オーバーレイクリックも同じ `ToggleRecording` 経路を通すため、同じタップ判定が適用される（この3入口の判定を分岐させない）。

### 2.2 翻訳パイプライン（セッションが翻訳モードの場合のみ）

```
認識（既存ハイブリッド経路）
→ LocalRuleTextProcessor（フィラー除去・空白正規化）
→ DictionaryReplaceProcessor（CorrectionDictionary）
→ LLM整形（翻訳前用に強化した版。下記 2.3）
→ DictionaryReplaceProcessor 再適用（LLMが正表記を戻していないか機械的に保証）
→ 差分チェック（整形前後を比較し、変更箇所のハイライト情報と変更率を出す。モデルを呼ばない機械処理。下記 2.4）
→ LLM翻訳（日本語→英語。下記 2.4）
→ 用語チェック（辞書由来の英数字用語が訳文に残っているか。警告のみ。下記 2.4）
→ 確認表示（ハイライトつき日本語整形後と英語の両方。警告注記と「日本語で送信」の逃げ道つき。2.5）
→ 確定操作があった場合のみ、選択されたテキスト（既定は英語）でクリップボード書込 → 自動貼り付け
```

- 差分チェックと用語チェックは追加のモデル呼び出しなしの機械処理であり、結果は確認表示のハイライトと警告注記にのみ使う（処理を止めたり棄却したりしない）。
- 翻訳に失敗・スキップされた場合は日本語整形後テキストにフォールバックし、その旨の注記つきで確認表示を出す（確定すれば日本語のままコピー＆貼り付け）。録音を取り直させるエラーにはしない。
- 通常モードのパイプライン・確定タイミングは現行のまま（認識後ただちにコピー＆貼り付け、確認表示なし）。

### 2.3 翻訳前のLLM整形の強化

現行 `LlmRefineTextProcessor` を再利用し、翻訳モード用として次の変更を行う（通常モードの最小整文プロンプトとガードは変えない）。

- プロパティ `ForTranslation`（bool）を追加する。true のときは専用システムプロンプトを使い、内容は次を必須とする：
  - 「文脈から明らかな誤変換（同音異義語・誤った漢字変換・助詞の誤り等）を文脈に合う正しい表記に直すこと」を主目的とする
  - 言い回し・内容・語順・数字・URLの変更は禁止。固有名詞・技術用語は保持する
  - 発話にない情報の追加、要約、説明、前置きは禁止。判断がつかない曖昧な箇所は原文のまま残す
  - 出力は補正後の日本語本文のみ
- プロパティ `CorrectionDictionaryText`（string）を追加し、翻訳モード時にプロンプトへ「確定表記（これらを元に戻さない）」として追記する。`UserDictionary` の追記（現行の表記参考）は両モード共通で維持する。
- **Gemini `gemini-transcribe-1` の smart モードでも、翻訳モードのセッションではLLM整形を省略しない**（現行は smart 時に整形をスキップしている。通常モードのスキップは維持する）。
- 安全性ガード `ValidateCandidate` は現行のまま共用する（数字・URLの不変、メタ発話混入の棄却、書き換え量の上限）。数字の誤認識をLLMが直せない制約は、このガードによる意図的な安全側のトレードオフとして受け入れる。
- 予算ガード（上限の80%で自動停止）、ローカル専用・未同意時のスキップ、タイムアウト時の原文フォールバックは現行どおり。

### 2.4 翻訳プロセッサ

新規ファイル `src/QuickVoice.Core/Services/TranslationTextProcessor.cs` を作成し、`ITranscriptProcessor` を実装する。

- プロンプト：短文の日本語を英語へ忠実に翻訳する。文脈から明らかな誤変換は静かに直してから訳す。説明・前置き・引用符は付けない。数字は桁表記のまま保持し、URL・固有名詞・技術用語・コード識別子は原語のまま保持する。内容の追加・要約・言い回しの美化はしない。
- プロバイダー解決・payload生成・応答パース・`BudgetGuard.RecordLlmCall` への計上は `LlmRefineTextProcessor` のパターンを踏襲する（Gemini は Interactions API `v1`、Groq / OpenAI は Chat Completions、gpt-oss の特殊payload含む）。共通化できる場合は既存テストを通る範囲でのみ行う。
- モデル設定は既存のLLM用設定（`GroqLlmModel` / `OpenAiLlmModel` / `GeminiLlmModel`）を共用する。新規のモデル設定欄は作らない。タイムアウトと予算カットオフ率も既存のLLM整文用設定（`LlmTimeoutMs` / `LlmBudgetCutoffRatio`）を共用する。
- 公開APIは `LlmRefineTextProcessor` に揃える：`ProcessAsync`（インターフェース実装）に加え、`TranslationOutcome` レコード（`FinalText`, `Translated`, `SkipOrRejectReason`）を返す `ProcessWithOutcomeAsync` と、検証用に使える `static ValidateTranslation(source, candidate)` を公開する。結果（`LastOutcome`）は本文をログに残さず保持のみとする。
- `ValidateTranslation` の棄却条件：
  - 空応答
  - AIのメタ発話・前置きの混入（例：`Translation:`、`訳文:`、`Here is the translation` 等、日英両方のマーカー）
  - 元文が単一行なのに改行が追加された応答
  - 数字列（`\d+`）の列が元文と一致しない応答
  - URLの列が一致しない応答
  - 元文と同一文字列（翻訳されなかった応答。元文に日本語を含む場合）
  - 元文の6倍を超える長さの応答（説明のダンプ検出用）
- 用語チェック用に `static IReadOnlyList<string> FindMissingTerms(string sourceJapanese, string translationEnglish, string correctionDictionary, string userDictionary)` を公開する：
  - 対象用語は、置換辞書（`誤り=>正しい`）の右辺のうち英数字を含むものと、ユーザー辞書の項目のうち英数字を含むもの
  - 整形後日本語に含まれているのに英語訳に含まれていない用語（大文字小文字を区別しない）を「欠落用語」として返す
  - これは棄却条件ではなく警告用。音訳などで正当に消える用語もあるため、訳文を棄却せず確認表示の注記にのみ使う
- ローカル専用モード・未同意・予算カットオフ到達・APIキー未設定・タイムアウト・HTTPエラーの場合は、例外を上げず元文（整形後日本語）を返し、`Translated=false` と理由を記録する。
- 対象言語は v1 では英語固定（`en`）。設定UIは作らない。

### 2.4.1 差分チェック（新規 `TextDiffHelper`）

新規ファイル `src/QuickVoice.Core/Services/TextDiffHelper.cs` を作成する（入力は短文前提）。

- `TextSegment` レコード（`string Text`, `bool Changed`）を定義する。
- `static IReadOnlyList<TextSegment> Segment(string before, string after)`：文字単位の最長共通部分列（LCS）による差分で、`after` 側を「変更なし」と「追加・置換された」セグメントに分割して返す。削除だけの部分は `after` に現れないため含めない。
- `static double ChangeRatio(string before, string after)`：編集距離（文字単位のレーベンシュタイン）を `max(before.Length, after.Length)` で割った値を返す（同一文は 0）。
- どちらか一方でも1000文字を超える場合は、差分計算を諦めて `after` 全文を単一の変更なしセグメントとして返し、変更率は 0 とする（短文前提の上限ガード）。
- この差分の基準は「LLM整形直前（ローカル整形と置換辞書の適用後）」のテキストとし、比較対象は「整形＋置換辞書の再適用後」のテキストとする。LLMによる変更箇所だけをハイライトするためである。
- 変更率が **0.30超** のときは「整形で大きく変わっています」という警告注記を出す（棄却はしない）。

### 2.5 確認表示と確定（人間による最終チェック）

翻訳モードでは、整形・翻訳が終わったら**クリップボードを上書きせず**、`Confirming` 状態で以下を表示する。

```
翻訳を確認してください（Enterで送信 / Escでキャンセル）
日本語（整形後）            <整形で変わった箇所をハイライト>
<整形後日本語テキスト>
English（翻訳）
<英語テキスト>
<警告注記（あれば）>          差分の大きさ・欠落用語・翻訳フォールバック理由
[英語で送信] [日本語で送信]
```

- 日本語側は `TextDiffHelper` のセグメントでハイライト表示し、LLM整形がどこを変えたかを利用者が確認できるようにする。整形がスキップされた場合はハイライトしない。
- 翻訳がフォールバックした場合は、英語側の代わりに注記（例：「翻訳を利用できませんでした（予算上限）。日本語のまま送信します」）を表示する。差分警告と欠落用語の警告も同じ注記領域に併記する。
- 確定操作（下記のいずれか）があった場合のみ、既存の確定処理（クリップボード書込リトライ → 成功確認 → 自動貼り付け → 1400ms表示して非表示）を選択されたテキストで実行する。確定は各セッション1回だけ（既存の `_sessionCommitted` ガードを共用する）。
  - **英語で送信**（既定）：Enterキー、メインショートカットの再押下、画面上の「英語で送信」ボタン。翻訳がフォールバックしている場合は日本語整形後テキストが送られる。
  - **日本語で送信**（逃げ道）：画面上の「日本語で送信」ボタンのみ。英語訳に問題があっても録り直さずに日本語整形後を送れるようにする。翻訳が存在するときだけこのボタンを表示する。
- `Esc` キャンセル時は無効化済みセッションとして扱い、クリップボード書込・貼り付けを絶対に行わない（既存のセッション無効化の規律をそのまま使う）。
- 確定操作は次の入口をすべて受け付ける：
  1. **Enterキー**（英語で送信）：オーバーレイ表示中は `Esc` と同じくホスト（`VoiceOverlayForm`）が `RegisterHotKey` で横取り登録する（`MOD_NOREPEAT` 付き）。`Confirming` 状態の間だけ登録し、確定・キャンセル・非表示・Dispose で解除する。登録に失敗しても他の入口で確定できるようにし、失敗通知は出さない。
  2. **メインショートカットの再押下**（英語で送信）：`ToggleRecording` の `Confirming` 分岐で確定する。
  3. **画面上の送信ボタン**（英語で送信／日本語で送信）：WebView から `postHost('confirm')` / `postHost('confirmJapanese')` → ホストの `HandleWebMessage` の各ケースで確定する。ボタンへのメッセージにテキスト本文を含めない（本文はホスト側の保留変数でのみ保持する）。
- 確認表示にタイムアウトは設けない（明示操作かキャンセルまで保留する）。

### 2.6 プライバシーとキー管理（既存規律の維持）

- APIキーをWebViewへ渡さない。確認表示は本文のみであり、`postMessage('confirm')` / `postMessage('confirmJapanese')` に本文を含めない。
- 整形・翻訳は既存の同意フローとローカル専用モードに従う。ローカル専用ではクラウドLLMを呼ばず、翻訳はフォールバック表示になる。
- 認識テキスト・整形後テキスト・翻訳テキストをファイルやログに保存しない。

## 3. 変更対象ファイル

| ファイル | 変更内容 |
|---|---|
| `src/QuickVoice.Core/Models/SttModels.cs` | `AppState.Confirming` と enum `DictationMode { Normal, Translation }` を追加 |
| `src/QuickVoice.Core/Models/AppSettings.cs` | `EnableDoubleTapTranslation`（既定 true）、`TranslationDoubleTapWindowMs`（既定 500）を追加 |
| `src/QuickVoice.Core/Services/DictationModeDecider.cs`（新規） | タップ判定の純粋ロジック（テスト可能にするため） |
| `src/QuickVoice.Core/Services/LlmRefineTextProcessor.cs` | `ForTranslation` / `CorrectionDictionaryText` と翻訳前用プロンプト |
| `src/QuickVoice.Core/Services/TranslationTextProcessor.cs`（新規） | 2.4 の翻訳プロセッサ（用語チェック `FindMissingTerms` 含む） |
| `src/QuickVoice.Core/Services/TextDiffHelper.cs`（新規） | 2.4.1 の差分セグメントと変更率 |
| `src/QuickVoice.Host/Services/VoiceSessionController.cs` | セッションモード保持、タップ判定適用、翻訳パイプライン、差分・用語チェック、確認保留と確定（英語／日本語の選択）、snapshot拡張、確定処理の共通化 |
| `src/QuickVoice.Host/Forms/VoiceOverlayForm.cs` | Enterホットキー登録・解除、`confirm` / `confirmJapanese` メッセージ処理、snapshotの新フィールド送信 |
| `src/QuickVoice.Host/Win32/NativeMethods.cs` | `VK_RETURN = 0x0D` 定数を追加 |
| `src/QuickVoice.Host/ui/index.html` | `confirm` 状態の追加（ハイライトつき2テキスト表示、警告注記、2つの送信ボタン） |
| `src/QuickVoice.Host/Forms/SettingsForm.cs` | 「ショートカット2回押しで翻訳モード」のチェックボックス（タブ3、ホットキー行の近く）のみ追加。対象言語・窓時間のUIは作らない |
| `src/QuickVoice.Tests/CoreRequirementsTests.cs` | 4章のテスト追加 |
| `docs/design/implementation.md` | 翻訳モードと Confirming 状態の短い追記 |

## 4. 詳細仕様

### 4.1 タップ判定（`DictationModeDecider`）

Coreプロジェクトに置き、入出力は enum のみとする（テストプロジェクトはCoreのみ参照するため）。

```
enum TapAction { StartNormal, StopRecording, UpgradeToTranslation, ConfirmPending, Ignore }

static TapAction Decide(AppState state, DictationMode currentMode, double elapsedMs, bool doubleTapEnabled, int windowMs)
```

判定表：

| 状態 | 条件 | 結果 |
|---|---|---|
| Idle | — | StartNormal |
| Recording | currentMode=Normal かつ doubleTapEnabled かつ elapsedMs ≤ windowMs | UpgradeToTranslation |
| Recording | 上記以外 | StopRecording |
| Confirming | — | ConfirmPending |
| Transcribing / Commit | — | Ignore |

`VoiceSessionController.ToggleRecording` は状態と経過時間（録音開始時刻からの経過）を対象にこの判定を使い、`StartRecording` のシグネチャへ初期モード（既定 Normal）を渡す。`StartRecording` はセッションモードを保持変数に記録する。

### 4.2 コントローラ側の状態保持

`VoiceSessionController` に次を追加する（いずれも既存の `_sync` ロックでガードする）。

- `_dictationMode`：現在のセッションのモード
- `_pendingRefinedText`：確認表示中の整形後日本語
- `_pendingTranslationText`：確認表示中の英語（フォールバック時は null）
- `_pendingTranslationNote`：確認表示の注記文字列（フォールバック理由・差分警告・欠落用語警告を連結した表示文。理由コードではなく表示文そのものを持つ）
- `_pendingSourceSegments`：確認表示の日本語ハイライト用セグメント（`IReadOnlyList<TextSegment>`、整形がスキップされた場合は null）

処理の要点：

- 録音停止後のパイプラインでは、セッションのモードをローカル変数に取り直して以降の分岐に使う。
- `handledByGeminiSmart` による整形スキップは「通常モードのときだけ」適用する。翻訳モードでは、整形の有効・ローカル専用・同意の既存条件を満たせば smart でも整形する。整形プロセッサにはセッションごとに `ForTranslation` と `CorrectionDictionaryText` を設定してから呼ぶ。
- 翻訳モードでは整形後に置換辞書を再適用する。整形の直前テキスト（ローカル整形と置換辞書の適用後）を控えておき、LLM整形が実際に実行された場合に限り、再適用後のテキストとの差分セグメントと変更率を `TextDiffHelper` で算出する。変更率が0.30超なら注記へ「整形で大きく変わっています。原文と見比べてください」を加える。
- 翻訳が成功した場合は `FindMissingTerms` で欠落用語を確認し、あれば注記へ「訳文に含まれていない用語があります: <用語一覧>」を加える。注記はフォールバック理由・差分警告・用語警告を連結して `_pendingTranslationNote` に持つ。
- 翻訳結果が出たら、正当なセッションであることを再確認したうえで保留変数へ入れ、状態を `Confirming` に遷移させて `EmitState` する。この時点でセッション（`_activeSessionId` / `_sessionCts`）は無効化せず、自動非表示も予約しない。
- 確定処理は既存の「最終テキスト確定 → クリップボード書込 → 成功確認 → 表示 → 自動非表示」の一節を `CommitFinalTextAsync(sessionId, ct, finalText)` として共通化し、通常経路と確認経路の両方から呼ぶ。`ConfirmPendingTranslationAsync(bool useJapanese = false)` は状態が `Confirming` で保留テキストがある場合のみこれを呼ぶ。送るテキストは `useJapanese` が true のとき整形後日本語、そうでなければ英語（フォールバック時は整形後日本語）とする。貼り付け先は録音開始時に記録した前面HWNDのまま使う。
- `InvalidateCurrentSession` では保留変数と `_dictationMode` をクリアする。設定変更による経路切替時の無効化（既存の `routeChanged` 判定）も `Confirming` を含む非Idle全状態に効くこと。
- 進行中ステータス文：切替時「翻訳モードで録音中…」（経路バッジは「翻訳」）、翻訳モードの整形時「翻訳前に文章を整えています…」、翻訳時「英語に翻訳しています…」、確認時「翻訳を確認してください（Enterで送信 / Escでキャンセル）」。
- `UiStateSnapshot` へ `SourceText`, `TranslationText`, `TranslationNote`, `IsTranslationMode`, `AwaitingConfirmation`, `SourceSegments` を追加し、`UiState` の `AppState.Confirming` 対応は `"confirm"` とする。既存フィールド（`CopyText` 等）の意味は変えない。

### 4.3 ホスト側（`VoiceOverlayForm`）

- ホットキーIDを新規に割り当てる（例：`HotkeyConfirmEnterId = 0x5158`）。
- `ApplyUiSnapshot` で snapshot が `Confirming` のときだけ Enter を登録し、それ以外および `HideOverlayOnly` / `Dispose` では解除する。登録・解除は bool フラグで冪等にする。`Esc` の既存の登録・解除方式と対にする。
- `WndProc` の `WM_HOTKEY` に新IDの分岐を追加し、`ConfirmPendingTranslationAsync` を呼ぶ。
- `PushStateToWebView` と表示ハンドシェイクの `enter` payload に `sourceText` / `translationText` / `translationNote` / `isTranslationMode` / `awaitingConfirmation` / `sourceSegments`（各要素は `text` と `changed`）を含める。
- `HandleWebMessage` に `confirm`（英語で確定）と `confirmJapanese`（日本語で確定）の2ケースを追加する。

### 4.4 オーバーレイUI（`ui/index.html`）

- ウィンドウは現行どおり **520×200固定・リサイズなし**。`confirm` 状態のシェル高さはキャンバス内に収まる範囲（下端固定で概ね172px以内）とし、本文がはみ出す場合は各ボックス内でスクロールさせること。実装後に目視で確認すること。
- 状態マップに `confirm` を追加する。ステータス行は確認文言を表示し、結果領域には「日本語（整形後）」と「English（翻訳）」のラベルつきボックスを縦に並べる。通常の確定（commit）表示は現行の単一結果ボックスのまま共存させ、状態で出し分ける。
- 日本語ボックスは `sourceSegments` を使って描画する：changed なセグメントだけを `<mark>` 相当のハイライト装飾（既存のデザイントークンの範囲で）で囲う。本文は `textContent`／DOMノードで組み立て、`innerHTML` へ本文を流し込まないこと（エスケープ事故の防止）。`sourceSegments` が無い場合は現行どおり本文をそのまま表示する。
- 注記（`translationNote`）がある場合は警告色で小さく表示する。
- 末尾領域に「英語で送信」と「日本語で送信」の2ボタンを置き、`confirm` 状態でのみ表示する（日本語ボタンは英語訳が存在するときだけ表示する）。クリック時は `postHost('confirm')` / `postHost('confirmJapanese')` のみ送る（ボタンにも本文を持たせない）。
- `confirm` 状態でシェル本体をクリックしても確定・トグルしない（現行のクリック処理は idle/recording のトグルのみ。変更しない）。
- reduced-motion の扱いは現行に従う。

### 4.5 設定UI

タブ3に「ショートカット2回押しで翻訳モード」のチェックボックスを1つ追加し、`EnableDoubleTapTranslation` の読み書きを行う。`TranslationDoubleTapWindowMs` はUIを作らず、JSON直接編集用とする（コントローラ側で 250–1000 にクランプする）。

## 5. テスト（`src/QuickVoice.Tests/CoreRequirementsTests.cs` へ追加）

既存の `StubHttpMessageHandler` パターンを踏襲する。少なくとも次を実装すること。

1. **タップ判定マトリクス**：Idle→StartNormal、Recording+Normal+窓内→Upgrade、窓外→Stop、翻訳モード中→Stop、`EnableDoubleTapTranslation=false` では窓内でも Stop、Confirming→ConfirmPending、Transcribing/Commit→Ignore。
2. **設定の既定値**：`EnableDoubleTapTranslation == true`、`TranslationDoubleTapWindowMs == 500`（既存の既定値テストへ追記）。
3. **翻訳プロセッサ**：
   - Groq Chat Completions のスタブ応答で日本語→英語に変換され、`Translated=true` となり、予算ガードへ計上される
   - ローカル専用ではHTTPを呼ばず元文を返し `Translated=false`
   - タイムアウト時は元文を返す
   - メタ前置き（例：`Translation: ...`）を含む応答は棄却され元文を返す
   - 数字が変わった応答（500→5000）は棄却され元文を返す
   - 元文と同一の応答は棄却される
4. **翻訳前整形**：`ForTranslation=true` のとき、送信bodyに「文脈から明らかな誤変換」と `CorrectionDictionaryText` の内容が含まれることを確認する（スタブで捕捉）。同音異義語の修正（例：会議の飼料→資料）が従来どおり通ることも確認する（既存テストの流用可）。
5. **差分と用語チェック**：
   - `TextDiffHelper`：同一文では変更率0かつchangedセグメントなし。同音異義語の置換（飼料→資料）では変更率が小さく、changedセグメントに「資料」が含まれる。大きく書き換えた場合は変更率が0.30を超える
   - `FindMissingTerms`：整形後日本語に `DPAPI` を含み英語訳に含まない場合は欠落として返る。含まれていれば空を返し、日本語の固有名詞は対象外として返さない

コントローラ本体はWASAPI録音に依存するため単体テストの対象外とし、判定ロジックをCore側の純粋関数に切り出すことで上記1を担保する。

## 6. 受け入れ条件（動作確認チェックリスト）

自動テストに加え、実機で次を確認すること。

- [ ] `dotnet test` が全件パスし、`dotnet build`（ソリューション）が成功する（`dotnet` がPATHに無い環境ではフルパスで実行する）
- [ ] 通常モード：1回押しで録音開始、話して（窓を過ぎてから）もう1回押しで停止すると、従来どおり確認表示なしで日本語がコピー＆貼り付けされる
- [ ] 翻訳モード：素早く2回押しで表示が翻訳モードに変わり録音が続く。話して停止すると、整形ステータス→翻訳ステータスを経て、確認表示に整形後日本語と英語が並ぶ。**この時点でクリップボードが書き換わっていないこと**
- [ ] 確認表示中に `Esc`：クリップボード未変更・貼り付けなしで待機に戻り、Enterホットキーが解除されていること（その後、前面アプリでEnterが通常どおり効く）
- [ ] 確認表示中の確定が、Enter／メインショートカット再押下／「英語で送信」ボタンの3通りすべてで効き、英語がコピー＆貼り付けされること
- [ ] 「日本語で送信」ボタンで、英語ではなく整形後日本語がコピー＆貼り付けされること（このボタンは英語訳があるときだけ表示されること）
- [ ] LLM整形で単語が変わった場合に、日本語ボックスの変更箇所がハイライト表示されること（変更率の警告の有無は単体テストで担保し、実機では注記表示欄が出ることを確認）
- [ ] 翻訳失敗時（ローカル専用モード等）：確認表示で注記が出て、確定すると日本語整形後がコピーされること
- [ ] Gemini smart を使用する通常セッションでは従来どおり整形がスキップされ、翻訳セッションでは整形が実行されること（ステータス表示とLLM呼び出し回数で確認）
- [ ] 極短文（例「はい」）を通常モードで1回押し→発話→窓の後の1回押しで正しく確定できること（回帰確認）
- [ ] 長い発話で確認ボックスのスクロールを確認し、520×200キャンバスからシェルがはみ出さないこと

## 7. やらないこと（v1の範囲外）

- 対象言語の選択UI（英語固定）、英語→日本語の方向
- 確認画面でのテキスト編集（表示と確定／キャンセルのみ）
- 第2のショートカットや別ペダルの割当て（同一ショートカットのタップ回数のみ）
- ストリーミング翻訳、履歴・ログへの保存
- STTプロバイダーや予算ガードの計算式の変更、同意フローの変更
- self-contained 発行（検証はビルドまで。発行は発注者が行う）

## 8. 既知の制約（設計として受け入れるもの）

- モデル内部での「直してから訳す」は外から検証できない。機械的ガード（数字・URL・書き換え量・辞書再適用）と、最後の人間確認が精度の担保となる。
- 窓時間内に停止したい極短文は、翻訳モードへの切替として扱われてしまう。窓は500msと短く取り、無効化する設定も用意する。
- 確認表示中はEnterを横取りするため、その間の前面アプリへのEnterは確定操作として消費される。登録はConfirmingの間だけに限定する。
- 整形＋翻訳でLLM呼び出しが最大2回追加される（各タイムアウト既定2.5秒）。予算カットオフ時は両方ともスキップされ、日本語フォールバックの確認表示になる。
- 差分ハイライトは変更箇所の提示にすぎず、正しさの保証ではない。1000文字超ではハイライトを省略する。用語チェックは警告のみで、音訳などで正当に消える用語にも出ることがある。

## 9. 実装順序（推奨）

1. Core：`AppSettings` 追加、`AppState` / `DictationMode`、`DictationModeDecider`、`LlmRefineTextProcessor` 拡張、`TranslationTextProcessor` 新規、`TextDiffHelper` 新規＋テスト
2. Host：`VoiceSessionController` のモード保持・タップ適用・翻訳パイプライン・差分／用語チェック・確認保留と確定の共通化、snapshot拡張
3. Host UI：`VoiceOverlayForm` のEnter登録、`index.html` の confirm 表示、設定チェックボックス
4. 検証：`dotnet test` / build、6章のチェックリスト、`docs/design/implementation.md` へ翻訳モードと Confirming 状態を追記

各段階でビルドが通る状態を保つこと。コミットメッセージの形式は既存に倣い、例：`feat: add tap-count translation mode with confirmation`。
