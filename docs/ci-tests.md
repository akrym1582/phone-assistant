# CI とストレージ結合テスト

GitHub Actions の **Build and test** は、push、pull request、手動実行で動きます。手動で起動する場合は、リポジトリの **Actions → Build and test → Run workflow** でブランチを選択します。

| ジョブ              | 実行内容                                                                                                                                           |
| ------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------- |
| Unit and build      | 外部ストレージを起動せず、C# のユニット・模擬サーバーテストと React のテストを実行します。既存のビルド、型検査、Lint、カバレッジの集計も行います。 |
| Storage integration | Cosmos DB Emulator と Azurite をサービスコンテナとして起動し、本体の保存アダプターを SDK 経由で検証します。                                        |

結合テストは、Cosmos に設定を公開し、通話履歴を保存・検索・更新します。Azurite に保存した Opus と文字起こしの断片から再生索引と履歴を復元し、WAV を永続化せずに読み出せることを確認します。Azurite 単独でも、別の通話のファイルを残したまま、対象の録音を一覧取得して削除できることを確認します。各実行は固有名のデータベースとコンテナを使い、処理後に削除します。CI ではテスト結果を成果物として取得できます。

## ローカルで実行する場合

ユニット・模擬サーバーテストだけを実行する場合は、リポジトリのルートで次を実行します。

```sh
dotnet test PhoneAssistant.slnx --filter 'Category!=Integration'
```

### NTT CPaaS の模擬テスト

```sh
dotnet test PhoneAssistant.slnx --filter 'FullyQualifiedName~Ntt'
```

[電話転送のテスト](../PhoneAssistant.Tests/NttTransferTests.cs) では、発信先と20秒の期限、音声の停止と復帰、通知の先着・重複、発信応答の消失、キャンセルと応答の競合、AI の再接続を模擬します。実際の外線発信は行いません。契約上の発信可否、双方向音声、呼出音、終話後の課金は [実回線での導入試験](ntt-transfer.md#実回線での導入試験) で確認します。

### ストレージ結合テスト

結合テストでは、Cosmos DB Emulator を HTTPS で、Azurite をローカルで起動し、次の環境変数を設定します。接続先はループバックアドレスに限ります。

| 環境変数                                    | 値                                                                                                               |
| ------------------------------------------- | ---------------------------------------------------------------------------------------------------------------- |
| `PHONE_ASSISTANT_COSMOS_CONNECTION_STRING`  | Cosmos Emulator の接続文字列。例は `AccountEndpoint=https://localhost:8081/;AccountKey=<エミュレーターのキー>`。 |
| `PHONE_ASSISTANT_COSMOS_CA_FILE`            | Cosmos Emulator が提示する証明書を PEM 形式で保存したファイル。                                                  |
| `PHONE_ASSISTANT_AZURITE_CONNECTION_STRING` | Azurite の接続文字列。既定ポートと開発用資格情報を使う場合は `UseDevelopmentStorage=true`。                      |

証明書は手元で起動したエミュレーターから取得し、結合テストの HTTPS クライアントは、指定したループバック接続先で、取得した証明書とホスト名が一致する場合だけ接続します。GitHub Actions では、サービスの起動を待ってから環境変数を設定します。手元で CI と同じ Cosmos DB vNext Emulator と Azurite を既定のポートで起動した場合は、次のコマンドで接続できます。vNext Emulator では SDK が要求するキーにテスト用の値を使えます。

```sh
export PHONE_ASSISTANT_COSMOS_CA_FILE="$(mktemp)"
openssl s_client -connect 127.0.0.1:8081 -servername localhost </dev/null 2>/dev/null |
  openssl x509 -out "$PHONE_ASSISTANT_COSMOS_CA_FILE"
export PHONE_ASSISTANT_COSMOS_CONNECTION_STRING="AccountEndpoint=https://localhost:8081/;AccountKey=$(openssl rand -base64 48)"
export PHONE_ASSISTANT_AZURITE_CONNECTION_STRING="UseDevelopmentStorage=true"
dotnet test PhoneAssistant.slnx --filter 'Category=Integration'
```

環境変数の未設定や接続失敗はテスト失敗として報告します。

[撮影用の模擬環境](admin-demo-runbook.md) · [Cosmos Emulator の公式手順](https://learn.microsoft.com/azure/cosmos-db/emulator-linux) · [Azurite の公式手順](https://learn.microsoft.com/azure/storage/common/storage-use-azurite)

## StyleCop でビルドが止まった場合

`SA1117` は、C# の呼び出しが複数行にまたがる場合に、引数を一つずつ改行していないと発生します。結合テストの件数が成功と表示されても、同じジョブのビルドでエラーがあればジョブ全体は失敗します。該当する引数を1行にまとめるか、呼び出し開始の次の行から引数ごとに改行し、`dotnet build -c Release -warnaserror` で確認します。
