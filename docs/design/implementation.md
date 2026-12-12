# 実装ノート（WebView2 + Win32）

この仕様が成立するための、現行コード（`src/QuickVoice.Host`, `ui/index.html`）への変更点。順番に意味がある。

## 1. ネイティブウィンドウは固定サイズにする

**最重要。** 形状モーフィングをウィンドウのリサイズで実現してはならない。`SetWindowPos` を毎フレーム呼ぶと、レイヤードウィンドウでは再合成が追いつかず端がちらつき、`WS_EX_NOACTIVATE` でもフォーカス周りの副作用が出る。

- ホストウィンドウは**常に固定サイズの透明キャンバス**（論理 **520×240**、下中央に配置、下端から 32px − 余白 ぶん下げて内側で位置合わせ）。録音中・待機・確定・エラーは現行のコンパクトなシェル高さを維持し、翻訳確認（`confirm`）時のみ 204px 程度へ拡張する。
- WebView2 の背景を透明にする（`DefaultBackgroundColor = Color.Transparent`）。ウィンドウは `WS_EX_LAYERED | WS_EX_TRANSPARENT`（クリック透過は `.shell` の領域だけ除外）。
- 形は HTML 側の `.shell` が持つ。ウィンドウは一度も大きさを変えない。
- DPI 変更（`WM_DPICHANGED`）でのみキャンバスを再計算する。CSS 側は `px` のまま（WebView2 が DPI スケールを掛ける）。

## 2. 表示より先にアニメーションを始める

現行は非表示中に WebView を `TrySuspend` し、`requestAnimationFrame` も止めている。この状態で `ShowNoActivate` を先に呼ぶと、**1 フレーム目がアニメーション前の姿のまま画面に出る** ＝ まさに「バーンと出る」挙動になる。

正しい順序：

1. ホットキー受信 → `Resume()`
2. WebView に `{type:"prepare", state:"idle"}` を送る
3. WebView 側で初期姿勢（`opacity:0`, `translateY(12px) scale(.94)`）を適用し、`requestAnimationFrame` を 2 回待ってから `{type:"ready-to-show"}` を返す
4. ホストが `ShowNoActivate`
5. ホストが `{type:"enter"}` を送る → WebView がフェード＋モーフィング開始

消滅も対称に。`{type:"leave"}` → WebView がアニメーション完了後に `{type:"left"}` を返す → ホストが `Hide()`。**完了通知を待たずに `Hide()` を呼ばない。**

`Resume` から `ready-to-show` までが遅い場合（初回など）のために、300ms のタイムアウトで強制表示へ落とす。ただし録音開始は WebView の準備に依存させない（現行方針を維持）。録音は 1 で始めてよく、UI はあとから追いつく。

## 3. 設定画面も WebView2 に移す

現行の設定は WinForms のタブダイアログ（「API キー (暗号化保管)」タブなど）。オーバーレイと同じデザイン言語で統一するには、設定も WebView2 の別ページ（`ui/settings.html`）にする必要がある。これは新規の作業で、工数は小さくない。

- **API キーの扱いは変えない。** DPAPI 保管のまま、WebView には平文を渡さない。設定画面では `****` のマスク表示と「登録済み / 未登録」「検証する」だけを出し、入力した値は `postMessage` でホストへ渡して即座にホスト側で暗号化する。ページ側に保持しない。保存前に改行・空白・全角文字を弾き、伏せ字による別文章の誤貼り付けを防ぐ。
- **選択中プロバイダー以外の設定欄は出さない。** `Gemini`（Gemini API: `gemini-transcribe-1` / モード / Gemini API キー）と `GoogleV2`（Google Cloud Speech-to-Text V2: プロジェクト ID / `short` 等のモデル / Access Token）は別サービスであり、フラットに並べると利用者が混同して不要な欄を埋める原因になる。選んだプロバイダーに必要な項目だけ表示し、無関係な欄は隠す（または折り畳む）。
- 設定ウィンドウは通常のウィンドウ（`WS_EX_NOACTIVATE` なし、フォーカスを取る）。オーバーレイとは別ウィンドウ・別 WebView。
- 移行が重い場合の段階案：先にオーバーレイだけ作り、設定は WinForms のまま色とフォントをトークンに合わせる（`glass-100` 相当の背景色、`ui` 書体、14px 下限）。**これは暫定であって、「今時の設定画面」には届かない**ことを前提にする。

## 4. ホスト → WebView のメッセージ

既存の `qvUpdate` を拡張する。追加・変更点のみ：

| フィールド | 型 | 用途 |
|---|---|---|
| `type: "prepare"` | — | §2 の 2。`state` を添える |
| `type: "enter"` / `"leave"` | — | 出現・消滅の開始指示 |
| `fadeMs` | number | 設定の「フェード時間」。CSS 変数 `--dur-swap` に代入 |
| `glassOpacity` | number 0.6–1.0 | 設定の「背景の不透明度」。`--glass-alpha` に代入 |
| `level` | number 0–1 | 既存。**30Hz 以上で送る**（15Hz 以下だとバーが飛ぶ） |
| `state` | string | `idle` / `recording` / `transcribing` / `confirm` / `commit` / `error` |
| `seq` | number | 単調増加するスナップショット世代番号（古い `seq` は破棄） |
| `sourceText` / `translationText` / `translationNote` / `sourceSegments` | string / array / null | `confirm` 状態でのみ非 null。本文は `textContent` / DOM ノードで描画し、終了時は DOM を消去する |
| `isTranslationMode` / `awaitingConfirmation` | boolean | 翻訳セッション表示および確認待ち状態フラグ |
| `routeLabel`, `isLocal` | 既存 | 認識中・確認・確定の末尾バッジ（翻訳セッションは「翻訳」） |

WebView → ホストは既存の `toggle` / `cancel` / `hide` / `openSettings` / `retryCopy` に `ready-to-show` / `left` / `confirm` / `confirmJapanese` を追加。

## 5. 不透明度スライダーの実装

`glass-100` のアルファだけを差し替える。`rgb()` の 3 値は固定し、`--glass-alpha` を掛ける：

```css
.shell { background: color-mix(in srgb, var(--glass-100) calc(var(--glass-alpha) * 100%), transparent); }
```

WebView2（Chromium 111+）は `color-mix()` を解釈するが、確実を取るなら token の値を `rgb()` の 3 数値として別に持ち、`rgba(var(--glass-rgb), var(--glass-alpha))` で組む。**`opacity` プロパティで本体ごと透かしてはいけない**（文字まで透けてコントラストが崩れる）。

## 6. フェード時間スライダーの実装

`--dur-swap` を 80〜400ms の範囲で上書きする。形状モーフィング（420ms）と transform（320ms）は**固定のまま**。フェードを 80ms にしても形の動きは残るので、「速くしたら昔のプログラムに戻った」とはならない。

## 7. 確認項目

- [ ] ウィンドウサイズが全状態で一定（`SetWindowPos` の呼び出しが表示/非表示とDPI変更時のみ）
- [ ] 表示の 1 フレーム目が `opacity:0` であること（録画して 1 コマ目を確認）
- [ ] 待機→録音→認識→確定→消滅を通して、`display` の切り替えが 0 回
- [ ] 無音のまま録音した時、波形が消えずに 4px の線で残る
- [ ] クラウド→ローカルのフォールバック中、中央の 3 点が止まらない
- [ ] 不透明度 60% で `ink-70` の文字が白背景・黒背景・写真の上すべてで読める
- [ ] `prefers-reduced-motion` でフェードが残っている（即時切り替えになっていない）
- [ ] 設定画面で API キーが平文で WebView に渡っていない

## 8. 翻訳モードと `Confirming` 状態（v2 設計追記）

- **状態遷移と競合制御 (`SessionGate`)**: `Idle → Recording → Transcribing → Confirming → Commit → Idle` の遷移、3 入口（Enter / メインショートカット / 画面ボタン）の原子的確定請求（最初の `await` より前に単一ロックで 1 件のみ成功）、確定後 600ms の入力ロックアウト、自動非表示世代管理、スナップショット `Seq` 発行を Core の `SessionGate` に集約している。
- **Enter ホットキー**: ライブの `State == Confirming` かつオーバーレイ表示中のみ `RegisterHotKey(VK_RETURN | MOD_NOREPEAT)` を登録し、確定・キャンセル・非表示・設定オープン・終了時に必ず解除する。登録に失敗した場合はステータス文を「翻訳を確認してください（ボタンで送信 / Escでキャンセル）」へ切り替える。
- **確認タイムアウト・DOM 保護**: 確認画面を 90 秒放置した場合はクリップボードに触れず自動キャンセル・非表示にする。日本語ハイライト（`sourceSegments`）は Rune 単位で計算し、`textContent` と `<mark>` ノードのみで構築する（1000 Rune 超では「差分未計算」、削除のみ変更時は「整形で一部が削除されています」を注記に表示）。
- **確定・貼り付けの安全境界**: クリップボード書込成功を不可逆境界とし、書込成功前は `CancellationToken` でキャンセル可能、書込成功後の Esc は自動貼り付けのみを中止する。自動貼り付け直前に HWND・前面ウィンドウのルート・クリップボードのシーケンス番号を再確認し、不一致時はコピーのみで正常終了する。
- **予算計上の制約**: クラウド呼び出しがサーバー処理後にタイムアウトした場合、プロバイダー側で課金されてもローカル推定コストへ計上されない可能性があるため、プロバイダー管理画面側での月額ハードリミット併用を前提とする。
