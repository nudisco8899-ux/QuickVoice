# QuickVoice UI 仕様一式（実装担当への引き継ぎ）

録音オーバーレイと設定画面のデザイン仕様。出所は Claude の design system アーティファクト「QuickVoice」。

## 読む順番

1. **`implementation.md`** — 最初にこれ。WebView2 + Win32 側の制約と、守らないと仕様が成立しない順序（特に §1 ウィンドウを固定サイズにする、§2 表示より先にアニメーションを始める）
2. **`states.md`** — 5 状態の定義と遷移表
3. **`motion.md`** — 全モーションの数値（duration・easing・px）
4. **`README.md`** — 全体の原則と色・文字の使い分けルール
5. **`tokens.json`** — 値の出どころ。**`tokens.css` はここから生成したもので、手で編集しない**

## 参照実装

- `overlay.reference.html` — 録音オーバーレイ。5 状態のモーフィング、波形のリングバッファ、クロスフェードが実際に動く
- `settings.reference.html` — 設定画面。トグル・スライダー・ペイン切り替えが実際に動く

**この 2 つは仕様書ではなく動くコードです。** CSS とスクリプトはほぼそのまま `src/QuickVoice.Host/ui/index.html` / `ui/settings.html` へ移植できます。一から書き起こすより、これを下敷きにしてください。

参照実装との違い：

- 状態切り替えのボタン列・背後のダミーデスクトップはプレビュー用。実装では不要
- 音声レベルは模擬（`raw()` 関数）。実装ではホストの `level` メッセージ（30Hz 以上）で置き換える
- `tokens.css` は実装側で `<link>` または `<style>` として読み込む（参照実装では外から注入されている前提）

## 置き場所

- `docs/design/tokens.css` と `src/QuickVoice.Host/ui/tokens.css` は同じ内容。後者が実行時に読まれるもの
