# 電話アシスタント

Twilio の番号で受電し、Azure AI Foundry の GPT-Live Voice Agent が日本語で応答する ASP.NET Core アプリです。管理画面では設定の公開、部署の編集、ライブ監視、通話履歴の確認ができます。

## ローカル起動

.NET 10 SDK と Node.js 24 を使用します。

```sh
dotnet build
npm --prefix PhoneAssistant/ClientApp ci
npm --prefix PhoneAssistant/ClientApp run generate
dotnet run --project PhoneAssistant
```

ASP.NET Core は `http://localhost:5080`、自動起動する Vite は `http://localhost:5173` で待ち受けます。開発時の管理画面は Vite 側を利用します。`/api`、SSE、サインインは ASP.NET Core にプロキシされます。開発用コールバック URL は `http://localhost:5173/signin-oidc` です。外部から Twilio を接続する場合は、ASP.NET Core に WebSocket を通せる公開 HTTPS オリジンを用意します。

`Phone` の設定は環境変数 `Phone__<項目名>` または .NET の user secrets で上書きできます。開発時の Azure 接続は `DefaultAzureCredential` を使います。Cosmos と Blob の接続先を省略すると、開発用メタデータと音声の保存先は `PhoneAssistant/App_Data` になります。管理 API は Entra のアプリロールを必須とします。

## Azure と Twilio

1. Foundry で GPT-Live と Responses 用モデルをデプロイします。GPT-Live Voice Agent のプレビューに対応したリソースを使用します。
2. Entra で単一テナントの Web アプリを登録します。アプリロール値 `Phone.Viewer` と `Phone.Editor` を作成し、社内ユーザーまたはグループを割り当てます。App Service のオリジンに `/signin-oidc` を付けた URL を Web リダイレクト URI に登録します。
3. `infra/main.bicep` をデプロイします。既存の Foundry アカウント、プロジェクト、モデルのデプロイ名、Entra のアプリ ID をパラメーターに渡します。デプロイする主体にはロール割り当ての作成権限が必要です。
4. 作成された Key Vault に `entra-client-secret`、`twilio-account-sid`、`twilio-auth-token`、`twilio-number` を登録します。Twilio 番号は E.164 形式です。App Service の設定が各シークレット参照を解決できたことを確認します。
5. `dotnet publish PhoneAssistant -c Release -o ./publish` で本体と Vite の成果物をまとめ、出力ディレクトリの内容を App Service にデプロイします。
6. 管理画面で初期設定を公開します。YAML の変更時と初回公開時に Foundry Agent のバージョンを作成します。CSV・部署・営業時間だけの更新は既存の Agent バージョンを再利用します。着信時の公開版は転送からの復帰後も維持されます。
7. Twilio 番号の着信 Webhook を `{PublicOrigin}/twilio/incoming`、通話ステータスコールバックを `{PublicOrigin}/twilio/status` に設定します。両方とも POST です。署名検証用の `Phone__PublicOrigin` と Twilio に設定したオリジンを一致させます。

初期テンプレートは [prompts.yaml](PhoneAssistant/prompts.yaml) と [knowledge.csv](PhoneAssistant/knowledge.csv) にあります。営業時間で開始と終了が同時刻の場合は、曜日ごとの終日営業を表します。

## 通話データ

音声は発信者と AI のトラックを短い区間で保存し、通話終了後にステレオ WAV に復元します。左が発信者、右が AI です。再生済み部分と Twilio が再生を確認できなかった部分を履歴に記録します。割り込み時はマーク単位の記録になるため、個別マーク内で実際に聞こえた長さには幅があります。人間への転送後は結果と終了時刻を保存します。保存期間は既定で30日です。Cosmos の TTL と Blob の期限処理を併用します。

`CallSid`、委任 ID、関数呼び出し ID、転送試行 ID を保存して同一要求の再実行を防ぎます。Twilio 通話更新の応答を受け取れなかった場合は接続結果を未確定とし、コールバックを待ちます。復元処理は同じキーの区間と WAV を再利用します。

## テストと実機確認

```sh
dotnet test --collect:"XPlat Code Coverage"
cd PhoneAssistant/ClientApp
npm run generate
npm run typecheck
npm run lint
npm run format:check
npm run build
```

TypeScript 7 で型検査します。typescript-eslint のパーサーが宣言するピア依存を満たすため、ESLint 用に TypeScript 6 もインストールします。CI は OpenAPI からのクライアント生成、テスト、行・分岐カバレッジ、配信用ビルド、Bicep のコンパイルを実行します。

実機では、無音での日本語案内、双方向音声、発話による再生中断、部署を確認してからの転送、話中・無応答からの復帰、Foundry 切断後の同一着信内での再接続を順に確認します。通話中に App Service を再起動し、部分録音と文字起こしの復元も確認します。想定同時通話数で発信者の発話から応答開始までの遅延、切断率、区間書き込み頻度、復元までの時間を計測します。
