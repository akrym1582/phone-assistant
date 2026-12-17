# 管理画面の模擬環境・再撮影手順

[画面仕様とスクリーンショット](admin-screens.md)

## ダッシュボード・受電履歴・AI 通話要約・ナレッジ化支援・操作監査ログ・着信制限と休業日

Node.js 24 以上、日本語フォント、Chromium を用意し、リポジトリのルートで実行します。ブラウザーのパスは環境に合わせて変更してください。

```bash
npm ci --prefix PhoneAssistant/ClientApp
npm run build --prefix PhoneAssistant/ClientApp
npm ci --prefix tools/admin-demo
PHONE_DEMO_BROWSER=/usr/bin/chromium PHONE_DEMO_SCREENSHOTS=docs/images/admin \
  node tools/admin-demo/capture-reception.mjs
PHONE_DEMO_BROWSER=/usr/bin/chromium PHONE_DEMO_SCREENSHOTS=docs/images/admin node tools/admin-demo/capture-live.mjs
```

capture-live.mjs は架空の4通話とイベント接続を再現し、live-insights.png と live-insights-mobile.png を保存します。

capture-reception.mjs では Playwright がビルド済みの管理画面を 1440 × 900 で開き、`dashboard.png`、`summary-list.png`、`ai-summary.png`、`knowledge-draft.png`、`audit.png`、`reception.png` を上書きします。出力先の指定を省くと `.artifacts/admin-demo` に保存します。API 応答はスクリプト内の固定データです。外部サービスへの接続、設定の公開、AI 分析、メール送信は行いません。

## 模擬ホストを使う画面

撮影用の ASP.NET Core ホストが本体の管理 API、Cosmos・Blob のアダプター、録音復元処理を使います。撮影ごとに架空の部署、進行中の通話、通話履歴、欠落のある録音を投入します。Twilio はローカルの署名付きコールバックを使います。Azure OpenAI Live の設定公開は代替実装を使い、文字起こしはサンプルを投入します。受電画面の撮影では、ブラウザーのテスト機能で SignalR 通知と音声 WebSocket を差し替え、模擬着信から終話までの UI を確認します。通話中の画像では、音声機器の選択欄、再生音声の波形、話者ごとの確定字幕と認識途中の字幕を表示します。撮影用ホストはループバックに限定され、編集権限のある架空の利用者を使います。

## 用意するもの

- Linux または WSL 上の Bash、.NET 10 SDK、Node.js 24、Docker、curl、OpenSSL、GNU `timeout`
- Chromium、または Playwright が利用できるブラウザーと日本語フォント。Debian では `chromium` と `fonts-noto-cjk` が利用できます。
- Cosmos Emulator イメージを配置できるディスクの空き容量。既定イメージは Linux の x86-64 向けです。別のアーキテクチャを使う場合は `PHONE_DEMO_COSMOS_IMAGE` に対応する公式イメージを指定します。

## 実行と成果物

リポジトリのルートで実行します。アプリのビルド、エミュレーターの起動、データ投入、画面操作、停止まで行います。既定では `.artifacts/admin-demo/` に PNG 9枚とログを出力します。

```sh
bash tools/admin-demo/run.sh
```

ブラウザーにはインストール済みの `chromium` を使います。Playwright のブラウザーを使う場合は、初回だけ下記を実行します。ブラウザーを明示する場合は `PHONE_DEMO_BROWSER` に実行ファイルのパスを指定します。

```sh
npm --prefix tools/admin-demo ci
npm --prefix tools/admin-demo exec -- playwright-core install chromium
bash tools/admin-demo/run.sh
```

仕様書の画像を更新する場合は、出力先に既存の画像ディレクトリを指定します。同名の PNG は、全画面の撮影と検証が成功した時点で置き換わります。

```sh
bash tools/admin-demo/run.sh --output docs/images/admin
```

実行時は設定の変更と公開、署名付き・署名なしの着信通知、終了通知、録音の範囲取得とブラウザーでの再生も確認します。終了時には、その実行のために起動したホスト、Azurite、Cosmos コンテナを停止し、模擬データを削除します。

## Cosmos が起動できない場合

Docker の `vfs` ストレージドライバーでは、イメージのレイヤーを展開する際に容量を多く使います。通常の起動がストレージ不足で失敗した環境では、[crane](https://github.com/google/go-containerregistry/releases) を利用して公式イメージのレイヤーを一つにまとめてから取り込めます。

```sh
bash tools/admin-demo/run.sh --flatten-cosmos
```

Cosmos を使わずに画面や録音を検証する場合は、通話履歴と設定の保存先をファイルに切り替えられます。録音には引き続き Azurite を使います。

```sh
bash tools/admin-demo/run.sh --disk
```

既定の撮影用ホストは `127.0.0.1:17621`、Azurite は `127.0.0.1:19000` を使います。ポートが使用中の場合は `PHONE_DEMO_APP_PORT` と `PHONE_DEMO_BLOB_PORT` で変更できます。Cosmos のポートは Docker がローカルで割り当てます。実際の Entra ID、実番号、Azure OpenAI Live の音声生成は導入環境での確認項目です。
