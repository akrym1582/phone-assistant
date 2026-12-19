# 録音・通話履歴・実行環境

[仕様書の目次](README.md)

## 録音と自動復旧の設定

管理画面の「AI と担当者の応答を録音する」は既定でオンです。着信時に公開設定と保存先の両方を確認します。録音できない場合は録音案内を流さず、ブラウザーでの録音とアップロードも開始しません。保存先を追加しても過去の通話は録音されません。

| 設定 | 用途 |
|---|---|
| `Phone__BlobEndpoint` | Blob サービスの URL（例 `https://example.blob.core.windows.net/`）。空なら録音を停止し、ローカルに音声を保存しません。 |
| `Phone__BlobContainer` | 非公開コンテナー名。既定は `recordings`。空の場合も録音は無効です。 |
| `Phone__CosmosEndpoint` / `Phone__CosmosDatabase` | Cosmos DB の接続先とデータベース名（既定 `phone`）。NTT 自動復旧には全台で同じ Cosmos DB と Blob が必要です。 |
| `Phone__NttCpaasRecoveryEnabled` | 既定は `true`。共有先が未設定なら音声の自動再追加を停止して起動します。録音を手動でオフにしても共有先があれば復旧は利用できます。 |

App Service の環境変数を全台で統一し、再起動後に管理画面の「録音と保存期間」を確認します。マネージド ID にコンテナーの読み書きと削除の権限を付与してください。設定の有無は接続試験ではありません。接続障害や権限不足時は別の場所に音声を保存せず、履歴の欠落を確認してください。

録音オフでも AI 応対、履歴、AI の文字起こし、要約、設定済みのメール報告は継続します。担当者の終話後の文字起こしには録音が必要です。録音オフの通話は[ナレッジ改善提案](knowledge-proposals.md)の抽出対象からも外れます。Blob 未設定時も文字起こしの断片や Cosmos DB から参照する全文はローカルの `App_Data` に保存されます。ローカル保存は単体開発用です。保存先を変更しても既存データは自動移行されません。

## 受電履歴と録音範囲

一件の着信ごとに履歴キー（Twilio の CallSid または NTT CPaaS の元通話 ID に `NT` を付けた値）、発信元、開始・終了時刻、通話状態、着信時の設定とナレッジの版を保存します。その履歴に、録音区間、AI セッション、利用したナレッジ ID、話者別の文字起こし、転送試行と結果、切断箇所・理由を記録します。通常終了した Azure OpenAI Live セッションでは、取得できた最終使用量も保存します。

録音の対象は **AI の応答とブラウザーでの担当者応対** です。着信時の事前案内と、電話番号に転送した後の会話は記録範囲外です。録音の設定を無効にすると、この区間の音声は保存されません。Azure OpenAI Live の文字起こしは引き続き履歴に保存されるため、文字起こしの保管も含めて社内の運用方針を確認してください。 [Twilio の着信処理](../PhoneAssistant/Controllers/TwilioController.cs) · [NTT CPaaS の着信処理](../PhoneAssistant/Controllers/NttCpaasController.cs) · [通話履歴の項目](../PhoneAssistant/Repositories/Models/CallRecord.cs) · [録音の書き込み処理](../PhoneAssistant/Services/Recording/RecordingWriter.cs)

NTT CPaaS の部署転送では、AI の WebSocket が接続中でも部署を呼び出す前に録音区間を閉じます。呼び出し中と部署の電話での会話は AI に送信せず、アプリでは録音・文字起こしを行いません。不通で AI が復帰すると同じ受電履歴に新しい録音区間が始まります。区間の間隔は [転送結果と復帰時刻](ntt-transfer.md#転送結果と障害の調査) と照合してください。

## 録音のダウンロード

受電履歴の「録音・接続状況」で、再生可能な AI 応答区間・担当者区間ごとに下向き矢印の「音声ファイルダウンロード」アイコンを選べます。閲覧権限と保存期限は再生時と同じです。録音がない区間には表示しません。

左右の独立した断片は開始位置や長さが異なるため、サーバーが再生時と同じ時間軸に復元し、区間ごとにステレオの Ogg Opus（.opus、合計 32 kbps）に再エンコードします。旧 WAV も対象です。再圧縮による音質の変化があり得ます。ダウンロード用のファイルは Blob に保存しません。

## 保存内容と再生確認

| トラック      | 保存する内容                                                                                                                |
| ------------- | --------------------------------------------------------------------------------------------------------------------------- |
| 発信者        | 受信した音声フレームと時刻。フレームが欠落した時間は無音と欠落の状態を記録します。                                          |
| AI の送信音声 | 電話側に送った音声フレームと時刻。通話切断までに再生できたか未確認のフレームも保存します。                                 |
| AI の再生確認 | Twilio の `mark` で再生を確認した区間と、割り込みの `clear` により再生未確認となった区間を区別します。                      |
| 文字起こし    | Azure OpenAI Live の発信者・AI の文字起こしの差分を時刻付きで保存します。同じセッション・話者の近接する断片を画面表示用に結合します。 |

[ブラウザー直接受電](webrtc.md)では、発信者を左、担当者を右に配置し、Opus 合計 32 kbps（各 16 kbps）で 5 秒単位で送信します。音声は Opus 断片だけを保存し、再生と文字起こしの際にサーバーが必要な断片をメモリ上で 16 kHz ステレオ WAV に復号します。既存の WAV は移行・削除せず保存期限まで利用します。両者の音声を取得できなければ欠落として記録します。

AI 区間も有人区間と共通の Opus 形式（左右各 16 kbps 固定、合計 32 kbps）で保存します。Twilio と NTT CPaaS の通話経路は変更せず、録音ワーカーで 8 kHz の内部音声を圧縮します。保存間隔は既定 1 秒です。終話後に時刻・連番から再生位置を確定し、再生要求の範囲だけを 16 kHz ステレオ WAV に復号します。左は発信者、右は AI です。欠落は無音で補い、旧形式の JSON と WAV も引き続き扱います。更新をまたいで同じ区間に旧 JSON と Opus が混在する場合も、各フレームの時刻に合わせて再生します。同じ話者と連番では Opus を優先します。新規録音の音声データとして保存するのは Opus 断片だけです。パケットの遅延補正分と索引の容量は別途必要です。WAV には送信済みの AI 音声が含まれます。Twilio での再生確認は管理画面の「保存範囲と再生確認」で照合できます。NTT CPaaS の録音で確認できるのは送信音声までです。一つのマーク内で発信者が聞いた長さまでは確定できません。 [録音の復元](../PhoneAssistant/Services/Recording/RecordingRecovery.cs) · [Twilio の再生確認仕様](https://www.twilio.com/docs/voice/media-streams/websocket-messages)

## 切断・再起動・期限切れ

- **電話側の音声接続が終了した場合**、保存待ちのイベントを書き出し、区間の終了を履歴に反映します。予期しない切断では、部分録音と切断情報を記録します。
- **Azure OpenAI Live のみが切断した場合**、発信者の接続と録音を維持します。再接続後は同じ元の着信に新しい AI セッションを追加します。再生の確認が残った区間は履歴から確認できます。
- **アプリが途中で停止した場合**、バックグラウンド処理が保存済みのチャンクから録音を復元します。約15秒間隔で履歴を確認し、更新が途絶えた未終了の通話も検出します。[Twilio の自動復旧を使う通話](twilio-recovery.md) と [NTT の音声担当を管理する通話](ntt-recovery.md) は回線状態を照合し、再接続ごとに録音区間を分けます。その他の通話で終了通知が届かない場合の検出目安は通常2分、転送中・部署通話中は4時間です。保存先へ書き込まれる前の音声や文字起こしは失われる場合があります。
- **保存期限を過ぎた場合**、着信日から設定された日数で通話データが期限切れになります。既定は30日です。Cosmos DB では履歴文書の TTL を使い、アプリの期限処理が録音と文字起こしのファイルも削除します。Blob Storage のライフサイクルルールも、作成後30日を過ぎた通話ファイルを削除対象にします。

復元と書き込みが重なった場合は、後から保存されたチャンクを含めて再復元します。再生 API は復元時に確定した版の索引を使い、指定範囲の WAV を生成します。

保存済みチャンクの再処理では同じキーを使い、履歴へ反映済みのチャンク番号を保持して文字起こしの重複を避けます。 [保存と再試行](../PhoneAssistant/Services/Recording/RecordingWriter.cs) · [復元と期限処理](../PhoneAssistant/Services/Recording/RecordingRecovery.cs) · [ライフサイクル定義](../infra/main.bicep)

## 実行環境とデータの境界

| コンポーネント                   | 役割                                                                                                                                                                           |
| -------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| ASP.NET Core / Azure App Service | .NET 10 で電話、署名検証、管理 API、SSE を提供します。本番では Vite がビルドした管理画面も同じオリジンで配信します。                                                           |
| React / Vite                     | 開発時は `dotnet run` から Node.js で ClientApp 内の Vite を直接起動し、管理 API と SSE を ASP.NET Core へ中継します。管理 API の OpenAPI 3.0 から `openapi2aspida` で TypeScript クライアントを生成します。 |
| Azure OpenAI                 | GPT-Live が音声応答を担当し、検索や転送先の判断を Responses に委任します。音声セッションは `store=false` で接続し、アプリ側で録音・文字起こしを管理します。                    |
| Cosmos DB for NoSQL              | 公開済み設定、現在の公開版への参照、通話履歴、削除用の期限を保持します。                                                                                                       |
| Azure Blob Storage               | Opus 録音断片、再生索引、文字起こしの全文と復元用の断片 を非公開のコンテナーに保存します。管理画面は認可付きの管理 API から WAV を取得します。                                            |
| Key Vault / マネージド ID        | 電話サービスの資格情報と Entra のクライアントシークレットは Key Vault で管理します。Azure 上のサービス連携は App Service のマネージド ID を使います。                               |

ローカルで Cosmos DB や Blob Storage の接続先を省略した場合は、該当するデータを `PhoneAssistant/App_Data` に保存します。初期インフラは Bicep で管理します。実環境での設定・導入手順は [プロジェクトの README](../README.md) を参照してください。 [アプリの構成](../PhoneAssistant/Program.cs) · [初期インフラ](../infra/main.bicep)

### Azure OpenAI v1 を使う場合

Phone__AzureOpenAIEndpoint に HTTPS の /openai/v1/ URL を指定すると、公開版の指示と個人別権限から GPT-Live セッションを作成し、通話後の分析を同じベース URL の Responses に送ります。不正な URL は拒否します。Phone__AzureOpenAIApiKey があればこの二つの接続だけで使用し、省略時は Entra 認証を使います。Phone__ManagedIdentityClientId を指定すると Graph を含む Azure のトークン取得にそのユーザー割り当て ID を使用します。

## ストレージ一覧

Twilio と NTT CPaaS は同じ保存先を使います。[初期インフラ定義](../infra/main.bicep) で作成するリソースと、[アプリの接続設定](../PhoneAssistant/Program.cs) は次のとおりです。

| サービス | 既定の保存先 | 設定・用途 |
| --- | --- | --- |
| Azure Cosmos DB for NoSQL | データベース `phone`、固定名の5コンテナー | `Phone__CosmosEndpoint`、`Phone__CosmosDatabase`。履歴、設定、業務データ、処理状態 |
| Azure Blob Storage | 非公開コンテナー `recordings` | `Phone__BlobEndpoint`、`Phone__BlobContainer`。録音、再生確認、文字起こし |
| Azure Table Storage | 未使用 | テーブルの作成や接続設定は不要です。 |
| Azure Queue Storage | 未使用 | キューの作成や接続設定は不要です。永続ジョブの確認先は下記の `calls` です。 |

本番ではデプロイ時にデータベースと各コンテナーを作成します。アプリの起動時には作成しません。Bicep は App Service のシステム割り当てマネージド ID に、Cosmos DB アカウントで **Cosmos DB Built-in Data Contributor**、Blob コンテナーで **Storage Blob Data Contributor** を割り当てます。既存のリソースを指定する場合もアクセス権、索引、保持設定を確認してください。

## Cosmos DB の保存先

全コンテナーのパーティションキーは `/kind` です。データ エクスプローラーで文書を特定するときは、下表の `kind` と文書の `id` を組み合わせます。例として通話履歴は `phone` → `calls` で `kind = "call"`、`id = 通話ID` を指定します。旧 `records` の読み取り、移行、削除は行いません。

| コンテナー | 文書の `kind`（大文字・小文字を区別） | 保存内容 |
| --- | --- | --- |
| `calls` | `call`、`expiry`、`handoff` | 通話履歴、ファイル削除の期限、引き継ぎ |
| `calls` | `insight`、`insightJob` | 分析結果と処理待ちの分析ジョブ |
| `calls` | `operatorLease`、`operatorPresence`、`operatorSlot` | 分散受電の担当権、待機状態、担当者の確保 |
| `calls` | `twiliolease`、`nttlease`、`nttjob`、`nttleg` | 両回線の音声接続の管理、NTT の転送ジョブと子通話の照合 |
| `settings` | `publication`、`settings`、`center`、`audit` | 公開設定と現在版への参照、業務機能設定、監査記録 |
| `knowledge` | `knowledge`、`proposalSource`、`proposalReview` | 版ごとのナレッジ、改善候補、審査結果 |
| `customers` | `customer` | 顧客情報 |
| `cases` | `case`、`notification` | 対応案件と通知 |

公開時はナレッジ、設定、現在版への参照の順で保存します。ナレッジが変わらない場合は同じ版を参照します。参照先が欠けているときは読み取りエラーとして扱います。

既定 TTL は全コンテナーで `-1` です。期限を指定した文書のみ自動削除されます。例として監査記録と通知は90日、対応済み・対応不要の案件は更新から365日です。通話履歴は着信時の保存日数に従います。`calls` の履歴検索には `/data/started` と `/id` の複合索引（両方とも降順）を使います。[保存先の振り分け](../PhoneAssistant/Repositories/CosmosRecords.cs) · [文書ごとの期限](../PhoneAssistant/Repositories/RecordLifetime.cs)

## Blob コンテナーの中身

次のパスは `recordings` コンテナー内の Blob 名です。`<通話ID>` は Cosmos DB の通話履歴の `id`、`<区間ID>` は同じ通話内の録音区間、`<連番>` はゼロ埋め8桁です。

| Blob 名 | 内容 |
| --- | --- |
| `<通話ID>/<区間ID>/<連番>-<分割番号>.opusbin` | AI 通話の左右独立 Opus 断片（最長5秒） |
| `<通話ID>/<区間ID>/<連番>-frames.json` | 音声を含まない時刻・長さ・連番・状態 |
| `<通話ID>/<区間ID>/map-<版>.json` | AI 区間の再生位置と断片の対応 |
| `<通話ID>/<区間ID>/<連番>-caller.json` | 旧版の発信者の音声フレーム |
| `<通話ID>/<区間ID>/<連番>-assistant.json` | 旧版の AI または担当者から電話へ送った音声フレーム |
| `<通話ID>/<転送試行ID>/<番号>-checkpoint-<保存マーカー>.opusbin` | 終話後に回収した途中データ。確定版を優先し、通話の保存期限でまとめて削除します。 |
| `<通話ID>/<転送試行ID>/<番号>.opusbin` | WebRTC 受電の [Opus 録音断片](webrtc.md#録音の保存)。5 秒で 20,084 バイト |
| `<通話ID>/<転送試行ID>/<番号>.pcm` | 旧版の WebRTC 受電のステレオ音声。番号は 0 からの整数でゼロ埋めなし |
| `<通話ID>/<区間ID>/<連番>-playback.json` | Twilio の再生確認や取り消しの記録 |
| `<通話ID>/<区間ID>/<連番>-transcripts.json` | 録音復元用の文字起こし断片 |
| `<通話ID>/<区間ID>/playback-<版>.wav` | 旧形式の再生ファイル。Opus 区間では作成しません。版の指定がない区間は `playback.wav` |
| `<通話ID>/transcripts/<版>.json` | Cosmos DB の通話履歴から参照する文字起こし全文。録音を無効にしていても保存されます。 |

全文は更新ごとに新しい版を書き込み、通話履歴の参照先を更新してから旧版を削除します。アプリは通話の保存期限に断片や残存ファイルも削除します。Bicep のライフサイクル規則は `recordings/` 配下のブロック Blob を作成後30日が過ぎると削除対象にします。コンテナー名や保存期間を変更する際は、この規則も確認してください。

[断片の書き込み](../PhoneAssistant/Services/Recording/RecordingWriter.cs) · [再生ファイル名](../PhoneAssistant/Repositories/Models/AudioSegment.cs) · [Blob の読み書き](../PhoneAssistant/Repositories/BlobAudio.cs)

## ジョブと一時キュー

NTT の転送が進まないときは `calls` の `nttjob`（転送試行 ID）、終話後の分析が進まないときは `insightJob`（通話 ID）を確認します。[転送ワーカー](../PhoneAssistant/Services/Telephony/NttTransferWorker.cs) と [分析ワーカー](../PhoneAssistant/Services/Insights/InsightsWorker.cs) が保存済みのジョブを確認します。音声や録音イベントの一時バッファ、処理開始の通知にはプロセス内の .NET `Channel` を使います。再起動するとメモリ内の未保存データは失われます。

## ローカル開発時の保存先

接続先を省略したサービスごとに [DiskRepository](../PhoneAssistant/Repositories/DiskRepository.cs) を使います。Cosmos DB を省略すると文書は `PhoneAssistant/App_Data/records/<kind>/<id>.json`、Blob を省略するとファイルは `PhoneAssistant/App_Data/audio/<Blob名>` に保存されます。分散受電には共有 Cosmos DB、NTT CPaaS で音声の自動復旧を使う場合には共有 Cosmos DB と Blob Storage の両方が必要です。
