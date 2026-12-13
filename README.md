# Bitplane Robot I Client Windows

C#（WPF + WebView2）のデスクトップ殻。

本体（[Bitplane Robot I Server](https://github.com/AnitaSun/Bitplane-Robot-I-Server) の PWA）は **無改造**。読み込む先は live origin の `https://bitplane.info/player/`。

## 成果物

| 形態 | ファイル | サイズ | 前提 |
|---|---|---|---|
| framework-dependent 単一ファイル | `dist/fdd/BitplaneRobotI.exe` | 約 1.4 MB | .NET 8 Desktop Runtime (x64) ＋ WebView2 Runtime |
| self-contained 単一ファイル | `dist/sc/BitplaneRobotI.exe` | 約 155 MB | WebView2 Runtime のみ |

WebView2 Runtime は Windows 11 標準搭載、Windows 10 でも Edge 経由で
入っていることが多い。無い場合は起動時にその旨のダイアログを出す。

## ビルド

この VM（Linux）上で Windows 向けにクロスビルドする:

```sh
./build.sh          # 両形態を dist/ へ
./build.sh fdd      # framework-dependent のみ
./build.sh sc       # self-contained のみ
```

- .NET SDK 8 を使用（この VM では `~/dotnet/dotnet`。無ければ
  dotnet-install.sh で `--channel 8.0` を入れる。導入時、/tmp が小さい
  tmpfs だと展開に失敗するので TMPDIR をディスク側へ向けること）
- `EnableWindowsTargeting=true` で Linux から net8.0-windows をビルドする
- **XAML は使わない**（全てコードで構築）。Linux でのマークアップ
  コンパイル起因の事故を避けるための意図的な選択
- ビルド警告 WFAC010（マニフェスト内 DPI 宣言）が出るが、WPF は
  マニフェスト側を読むため実害なし

## ブリッジ契約（本体との接点）

ページが使う殻ブリッジは Electron 版 preload.js と **同じ名前・同じ形** で
提供する。実装は `AddScriptToExecuteOnDocumentCreatedAsync` で注入する
shim（`src/BridgeShim.cs`）が `chrome.webview.postMessage` 経由で
ネイティブ（`src/ShellBridge.cs`）へ中継する方式:

- `windowControls.minimize() / close()`
- `panelWindow.open(id, ctx)` — id は buy / artist / comments / media / discography
- `appShell.hardReload()` — DiskCache のみ消去して Reload（IndexedDB 不可侵）
- `bandcampSession.openLogin() / loginState() / owns(kind, id) /
  resolveUrl(url) / search(q) / fetchMusicPage(url)` — 戻り値の JSON 形は
  Electron 版 IPC と同一

送信元検証: WebMessageReceived の Source がアプリ origin
（https://bitplane.info/）で始まる場合だけ処理する。shim 自体も
アプリ origin のトップフレームでのみブリッジを定義する
（Bandcamp 埋め込み等の iframe には渡らない）。

### is-electron クラスの扱い

index.html / panel.html は UA の `/Electron\//` で `html.is-electron`
（上部 40px ドラッグ帯ぶんのレイアウト切替）を判定している。C# 殻では
UA を偽装せず、shim がページ側スクリプトより前に走る性質を使って
クラスを直接付与する。

## 設計判断

### キャッシュの確定的管理（移行の主目的）

- WebView2 のユーザーデータフォルダ（UDF）は殻バージョンごとに分離:
  `%LOCALAPPDATA%\BitplaneRobotI\WebView2\shell-<version>\`
- 起動時に `shell-state.json` のスタンプと現行バージョンを照合し、
  ズレていれば旧フォルダは使わない。旧フォルダは `trash-*` へ改名し、
  削除はベストエフォート（次回起動時にも再試行）
- これにより SW の作法に依存せず、版混在（SW は新しいのに
  HTML/CSS フラグメントが旧版のまま、という 2026-12-04 夜の実機症状）が
  構造的に起きない
- **代償**: 殻のバージョンが上がるたびにプロファイルは初期化される
  （IndexedDB のライブラリ・フォルダハンドル、Bandcamp ログイン Cookie は
  引き継がれない）。殻の更新頻度が低い前提での割り切り。引き継ぎが
  必要になったら「メジャー版のみでフォルダを切る」等への緩和を検討する
- トレイのバルーン表示済みフラグは UDF の外（shell-state.json）に置き、
  バージョンをまたいで保持する

### ウィンドウまわり

- フレームレス正方形（320〜700、既定 640、アスペクト 1:1 は
  WM_SIZING フックでライブに強制＋リサイズ後のスナップ補正）、
  最大化・フルスクリーン抑止、背景 #111111、DWM の影は全面ガラス拡張で付ける
- 上部ドラッグ帯: Electron 版と同寸法・同 z-index の透明 div を shim が置き、
  pointerdown をネイティブへ渡して OS のウィンドウ移動
  （WM_NCLBUTTONDOWN / HTCAPTION）でドラッグする。帯そのものは
  ヒット面でしかなく、ドラッグ処理はネイティブが担う
- 最小化／閉じるボタンは Electron 版の注入 HTML ボタンをそのまま複製
  （ホバーで出現、44×40px、z-index 100）
- 全面透過ウィンドウ（デスクトップが透ける形）は採らない。理由:
  WebView2 の WPF コントロールは HwndHost（エアスペース）のため部分透過が
  不安定なことと、このアプリでは帯の領域にページ自身がアートワークを
  描くため、透かす先が存在しないこと。帯の「透明」はページ内容の上に
  透明なヒット面を置く形で実現している
- パネル子ウィンドウ: 配置・追従・ドラッグ中の非表示・確定時再表示は
  Electron 版の規則を物理ピクセル（Win32 RECT）で再実装
- トレイ常駐・単一インスタンス（Mutex＋名前付きイベント）・初回バルーンは
  Electron 版 0.5.2 の仕様どおり

### Bandcamp

- 取得の高速路は HttpClient。Cookie は WebView2 プロファイルの
  CookieManager から読み出し、応答 Cookie は書き戻す（Electron の
  session.fetch が共有セッションで行っていたことの再現）
- チャレンジ検出時は画面外の使い回し WebView2 ウィンドウで実ページを
  開いて通過させる（Electron 版の隠し BrowserWindow と同じ方式・
  同じタイムアウト: 暖機 20 秒、ポーリング 500ms、期限 60 秒、
  CAPTCHA は自動で解かずエラー）
- ログインウィンドウは shim を注入しない素の WebView2（480×720、
  ポップアップも素の窓で受ける）。資格情報はアプリに渡らない
- パーサ群（tralbum / 検索結果 / /music 列挙 / fan 判定）は Electron 版
  main.js の複製を C# へ移植

### ローカルフォルダ（showDirectoryPicker）

- WebView2 は Chromium 系で File System Access API を持ち、現行ランタイム
  では `showDirectoryPicker()` がそのまま使える見込み（要実機確認）。
  そのため本体・shim ともピッカーには介入しない
- Electron 版にあったフォルダのドラッグ＆ドロップ保存（ドロップした
  ハンドルを IndexedDB `squareplayer`/`kv`/`rootHandle` へ保存して
  再読込）は shim に同等実装を入れた（getAsFileSystemHandle が無い
  環境では静かに無効）
- もし実機でピッカーが宙吊りになる場合は、WebView2 の
  `CoreWebView2Environment.CreateWebFileSystemDirectoryHandle`
  （ネイティブで選んだパスから正規の FileSystemDirectoryHandle を作って
  ページへ渡す公式 API）で受けるフォールバックを shim に足すのが次の一手

### その他

- 開発用に環境変数 `BITPLANE_SHELL_DEVTOOLS=1` で DevTools と
  既定コンテキストメニューの扱いを緩められる（DevTools のみ有効化）
- アプリ外リンクは既定ブラウザ、アプリ origin 外への遷移はブロック
  （Electron 版と同じ）

## 実機確認が必要な項目（この VM では実行不可）

1. 起動・正方形リサイズ・ドラッグ帯での移動・トレイ格納／復帰／終了
2. パネル子ウィンドウが開くこと（2026-12-13 修正: 未表示のまま
   EnsureCoreWebView2Async を await すると初期化が完了せず Show に
   到達できないため、表示を先にする順序へ変更）と追従・「ニューーン」解消
3. Bandcamp: ログイン→所有チェック、検索→マウント、/music 列挙、
   チャレンジ時の隠しウィンドウ通過（初回検索の所要時間含む）
4. showDirectoryPicker の動作と、フォルダドロップ保存→再読込での復元
5. 設定画面の「アプリを最新版に更新」（hardReload）の効き
6. 殻 1.0.0 → 次版へ上げたときの UDF 切替（旧フォルダを使わないこと）
