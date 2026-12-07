# モーション仕様

すべての数値は実装値。`duration` / `easing` トークンと 1:1 で対応する。

## 0. 守ること

1. **`display` を切り替えない。** 中身の出し入れは `opacity` ＋ `transform` ＋ `visibility`（遷移後に `visibility: hidden`）で行う。`display: none` ↔ `flex` は補間できないため、現行の `.result-box.visible` 方式は使わない。
2. **形は 1 要素が持つ。** モーフィングするのは `.shell` ただひとつ。`width` / `height` / `border-radius` を補間し、中の部品は `.shell` の中で位置と不透明度だけを変える。
3. **ネイティブウィンドウは動かさない。** 形が変わるたびに `SetWindowPos` でウィンドウをリサイズしてはならない（詳細は `implementation.md`）。
4. **影は変えない。** `shadow-overlay` は全状態で同一。影が動くと「別の窓が出た」ように見える。

## 1. 出現（Hidden → 待機）

| 対象 | from | to | duration | easing | delay |
|---|---|---|---|---|---|
| `.shell` opacity | 0 | 1 | `dur-swap` (180ms, 可変) | `ease-swap` | 0 |
| `.shell` transform | `translateY(12px) scale(0.94)` | `translateY(0) scale(1)` | 320ms | `ease-morph` | 0 |
| 中身（マイク・ヒント） opacity | 0 | 1 | 140ms | `ease-swap` | 60ms |

- `translateY` は **下から上へ**。画面下端から出てくる方向と一致させる。
- `scale` の起点は `transform-origin: 50% 100%`（下辺中央）。下から育つように見える。
- opacity の duration は設定の**フェード時間**スライダー（80〜400ms、既定 180ms）がそのまま入る。transform の 320ms は固定（フェードを 80ms にしても形の動きは保つ）。

## 2. 消滅（任意状態 → Hidden）

| 対象 | from | to | duration | easing |
|---|---|---|---|---|
| 中身 opacity | 1 | 0 | 100ms | `ease-exit` |
| `.shell` opacity | 1 | 0 | `dur-swap` × 0.8 | `ease-exit` |
| `.shell` transform | `translateY(0) scale(1)` | `translateY(8px) scale(0.96)` | 220ms | `ease-exit` |

消滅は出現より速く抜ける（出現 320ms / 消滅 220ms）。ネイティブ側の `Hide()` は**アニメーション完了の通知を受けてから**呼ぶ。

## 3. 形状モーフィング（状態間）

`.shell` の 3 プロパティを同時に補間する。**duration `dur-morph` 420ms / easing `ease-morph`** で全状態共通。

| 状態 | width | height | border-radius |
|---|---|---|---|
| 待機 | 196px | 44px | `radius-pill`（= 22px として描画される） |
| 録音中 | 448px | 80px | `radius-lg` 26px |
| 認識中 | 448px | 80px | `radius-lg` 26px |
| 確定 | 448px | 136px | `radius-lg` 26px |
| 失敗 | 448px | 80px | `radius-lg` 26px |

- 待機 → 録音中は**横に 2.3 倍、縦に 1.8 倍**。角丸が 22px → 26px へわずかに角張ることで「錠剤が板になった」と読める。
- 確定での縦の伸び（80 → 136px）は結果テキスト 2 行ぶん。1 行でも 2 行ぶんの高さを確保し、3 行以上は結果エリア内でスクロールさせる。`.shell` の高さは常に 136px（高さが内容で変わると毎回違う形になり、形が状態を表さなくなる）。
- `width` / `height` の補間はレイアウトを走らせるが、対象は兄弟のない単一要素なので WebView2 で 60fps を維持できる。`transform: scale()` による置き換えは角丸と内容が歪むため**使わない**。

## 4. 中身のクロスフェード

形が動いている 420ms の中で、中身は**ずらして**入れ替える。

| 段 | 内容 | delay | duration |
|---|---|---|---|
| 1 | 旧レイヤー（例：ヒント文）が `opacity 1→0`, `translateY 0→-6px` | 0 | 120ms |
| 2 | 新レイヤー（例：波形）が `opacity 0→1`, `translateY 6px→0` | 90ms | 200ms |

- 旧が消えきる前に新が出始める（90ms < 120ms）ので、途中で地が空になる瞬間がない。
- 前後で同じ役割の部品（先頭のマイク／録音ドット、末尾の秒数）は**レイヤーに入れず残す**。残った部品が動かないことで「同じものが形を変えた」ことが伝わる。
- 先頭のマイクアイコン → 録音ドットは、マイクの `scale 1→0.6` + `opacity 1→0`（100ms）と、ドットの `scale 0.6→1` + `opacity 0→1`（160ms、delay 80ms）で同じ座標上で交代する。

## 5. 待機時は何も動かさない

- マイクアイコンは静止。外周のリングは持たない。
- 常駐アプリなので、視界の端で何かが常に動いていると作業の邪魔になる。待機の呼吸ループは 2026-12-06 に廃止した（当初は 2400ms の `dur-breath` を当てていた）。
- ループするアニメーションは**録音中だけ**。録音ドットの `livePulse` と波形の2つ。

## 6. 録音中の波形

「音量に連動したバー列が右から左へ流れる」方式。左右対称のレベルメーターではなく**履歴が流れる**ことで、喋った形が残り「聞き取られている」ことが伝わる。

- バー：32 本、幅 4px、間隔 `space-1` 4px（ピッチ 8px、全幅 252px）、角丸 `radius-xs` 相当（= 2px、幅の半分）。
- 色：`voice-500`。先頭（最新）から 8 本目以降は `opacity 1 → 0.45` へ線形に落とす（古い音が薄れる）。
- 高さ：`h = 4px + level' × 44px`（最小 4px / 最大 48px）。
- レベルの平滑化：ホストから届く `level`（0〜1、約 30Hz）に指数移動平均 `level' = level' × 0.65 + level × 0.35` をかける。生の値をそのまま使うとバーが痙攣する。
- 更新：`requestAnimationFrame` で毎フレーム、リングバッファを 1 本ずつシフト。バーの高さ変化には CSS transition を**かけない**（二重の補間になって遅れる）。
- 無音時：全バーが 4px に落ち、`track` 色の 1 本線に見える（バーを消してはいけない。消えると「止まった」と読まれる）。
- 開始時：全バー 4px から始まり、最初のレベルが届いた時点から流れ出す。`scaleY` の初期アニメーション（0 → 1、180ms、`ease-morph`、1 本あたり 6ms ずつ遅延）で左から立ち上がる。

## 7. 認識中

波形は**消さずに畳む**。

- 全バーを 4px へ 180ms（`ease-swap`）で収束させ、1 本線にする。
- その線の上を 3 つのドット（直径 6px、`signal-think`）が左から右へ流れる。1 周 1200ms、ドット間 160ms 遅延、`opacity 0 → 1 → 0`、`translateX` は線の全幅。
- ラベルは「認識中」。`signal-think`。

## 8. 確定

- 認識中のドット列 → チェックアイコン：チェックのパスを `stroke-dashoffset` で 0 まで引く（260ms、`ease-morph`）。同時に `signal-done` へ色が変わる（`dur-instant`）。
- 結果エリア：`max-height 0 → 78px` ＋ `opacity 0 → 1`、`dur-reveal` 320ms、`ease-morph`、delay 80ms。`.shell` の高さ補間と同時に走らせる。
- 自動で消えるまで **1400ms** 待つ（コピーしたテキストを目で確認できる最小時間）。その後 §2 の消滅へ。クリップボード書き込みが最終失敗した場合は自動で消さず、「再コピー」が押されるか `Esc` まで出し続ける。

## 9. コントロールの動き

| 対象 | 変化 | duration | easing |
|---|---|---|---|
| ボタン・行のホバー | 背景 `glass-200 → glass-300` | `dur-instant` 90ms | `ease-swap` |
| ボタンの押下 | `transform: scale(0.97)` | 60ms | `ease-swap` |
| フォーカスリング | `box-shadow` 0 → 2px `focus-ring` | `dur-instant` 90ms | `ease-swap` |
| トグルのノブ | `translateX(0 → 18px)` | 260ms | `ease-spring`（唯一の跳ね） |
| トグルの地 | `track → voice-500` | 180ms | `ease-swap` |
| スライダーのつまみ | ドラッグ中は追従（transition なし）、離した後のスナップのみ 120ms | 120ms | `ease-swap` |
| タブ切り替え | 下線が `transform: translateX` ＋ `width` で滑って移動 | 260ms | `ease-morph` |

## 10. 省電力と中断

- 非表示中は `requestAnimationFrame` を回さない（現行実装の方針を維持）。ただし**表示の 1 フレーム前には再開していること**（`implementation.md` §2）。
- `prefers-reduced-motion: reduce` のとき：形状モーフィングは 420ms → 120ms、波形の流れは止めて高さのみ更新、呼吸とシマーは停止。**opacity のフェードは残す**（即時切り替えに戻さない）。
- 状態が遷移中に次の状態が来た場合、現在値から新しい目標値へ補間を乗せ換える（キューに積んで順番に再生しない）。CSS transition は自然にこの挙動になる。
