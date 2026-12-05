---
name: phone-assistant-development
description: GPT-Live 電話アシスタントを変更・検証するときに使う。ASP.NET Core、Twilio、Foundry 接続、録音復元、React 管理画面、API 生成の開発手順を提供する。
---

# 電話アシスタントの開発

## 作業の流れ

1. ルートの `AGENTS.md` と [仕様書の目次](../../../docs/README.md) を読み、`docs/` の関連する仕様を確認する。
2. 実装に着手する前に、変更の目的、対象範囲、正常時と異常時に期待する動作、受け入れ条件を固める。既存仕様と異なる点や曖昧な点を整理し、決まった内容を `docs/` に反映してから実装とテストに進む。現行仕様にテストを追加する場合は、対象とする動作が仕様書に記載されていることを確認する。
3. `dotnet --version` と `node --version` で SDK と Node.js を確認する。ルートで `dotnet build -warnaserror` を実行する。OpenAPI が `PhoneAssistant/ClientApp/.generated/admin.json` に生成される。
4. 管理画面を変更した場合は `PhoneAssistant/ClientApp` で `npm ci`、`npm run generate`、`npm run typecheck`、`npm run lint`、`npm run format:check`、`npm test`、`npm run build` を実行する。整形は `npm run format` で適用する。
5. ルートで `dotnet test --filter 'Category!=Integration' --collect:"XPlat Code Coverage"` を実行する。本番配信用ファイルを変更した場合は `dotnet publish PhoneAssistant -c Release` も確認する。インフラを変更した場合は `az bicep build --file infra/main.bicep --stdout` で構文と参照を確認する。
6. C# の XML コメントは、利用者が判断に迷う条件やデータの意味を日本語で説明する。StyleCop がプロパティの要約に要求する定型句は、既存例にならって短い要約に使い、背景と注意点を日本語の `<remarks>` に書く。

## 変更時に確認する境界

- **受電と転送**。署名と受電番号の検証は `TwilioController` と `Telephony` にあります。署名検証には公開 URL が必要です。部署の選択・確認・二重発信の防止は `CallTools`、関数要求の確定は `Delegations` を確認します。
- **音声中継**。`Foundry` で公開版のエージェントに接続し、`CallRelay` でフレームを送受信します。Twilio と同じ形式は Base64 のまま渡し、切断や割り込みの確認状態は `RecordingWriter` が保存します。
- **公開と復元**。`SettingsService` は検証済みの内容を公開し、通話では着信時の版を読み直します。`RecordingRecovery` は永続化済みチャンクから再生ファイルを作ります。リトライで書き込みや外部サービスの実行が重複しないことを確認します。
- **管理画面**。閲覧・編集の認可は ASP.NET Core 側で行います。React のライブ画面を変更する場合は、SSE の再接続とコンポーネント終了時の購読解放を合わせて確認します。
- **React のユニットテスト**。Vitest と React Testing Library を使い、利用者が操作するボタンや入力欄、画面に表示される結果を検証します。管理 API と SSE の通信はテスト内で模擬し、実際の資格情報や通話データは使いません。
- **ストレージ結合テスト**。環境変数の設定と GitHub Actions の実行手順は [CI とストレージ結合テスト](../../../docs/ci-tests.md) を参照します。エミュレーターへ接続するテストには `Category=Integration` を付けます。
