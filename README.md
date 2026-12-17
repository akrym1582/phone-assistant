# 電話アシスタント

電話をかけた人の用件を AI が日本語で聞き取り、登録済みの案内を答えたり、Twilio で受電した場合は確認を取って担当部署へつないだりするシステムです。発信者は設定された Twilio または NTT CPaaS の番号に電話をかけるだけで利用できます。社内担当者は管理画面から応対内容を変更し、対応中の電話や終了した通話を確認できます。

動作や連携の詳細は [システム仕様書](docs/README.md) を参照してください。

## コールセンターを設定する

新規構築時は [業務機能の導入手順](docs/center.md) を参照してください。管理画面の **業務機能設定** で案件管理、通知、手動介入、AI 分析、多言語応対などを個別に有効化します。初期状態ではすべて無効です。新しいデータ領域を使用してください。

## 管理画面を使う

[画面付きガイド](docs/admin-screens.md)で、ダッシュボードの読み方、受電履歴から AI 通話要約を開く手順、着信制限と休業日の設定を確認できます。

運用担当者から管理画面の URL を受け取り、**Entra ID でサインイン**を選んで社内アカウントで入ります。アクセスを拒否された場合は、社内の Entra 管理者にアプリへの割り当てを確認してください。

Release 発行後は Vite を起動せず、ASP.NET Core がサインイン画面の HTML と JS・CSS を未認証でも配信します。サインイン前の `/api/identity` は 401 を返します。

| 画面 | できること |
| --- | --- |
| ダッシュボード | 現在受電中の件数（AI 会話テストを含む）と、今日・7日間・30日間の実際の着信数、完結率、転送率、平均通話時間、時間外・拒否件数と日別推移を表示します。 |
| ライブ監視 | 進行中の電話、経過時間、話者別の文字起こし、部署への転送状況を確認できます。 |
| 受電履歴 | 文字起こし・要約を全文検索し、電話番号、日時、結果、転送先、担当者、リスクで絞り込み、詳細で AI 通話要約・録音・文字起こし・判定理由を確認できます。 |
| ナレッジ | 質問と回答を検索・編集し、通話中のやり取りから下書きを作成できます。 |
| 操作監査ログ | 編集者は過去90日間の設定公開、履歴検索、通話詳細、録音取得、監査ログ閲覧を確認できます。 |
| 個人別設定 | 転送元番号と本人の連絡先、応対方法、メール報告を設定します。 |
| 部署 | 部署名、業務範囲、問い合わせ例、転送先番号を登録します。 |
| 設定 | AI の案内文、検索資料、営業時間、録音と保存期間を編集します。 |

閲覧には `Phone.Viewer` または `Phone.Editor` が必要です。設定の編集・公開は `Phone.Editor` の担当者が行います。

### 通話からナレッジを作る

1. **受電履歴 → 全文検索** で「見積書 納期」のように空白で区切って入力し、「絞り込む」を押します。すべての語を含む通話が対象です。
2. 「開く」で詳細に進み、文字起こしの下の **ナレッジ化支援** で質問と回答の候補を選びます。要約だけがある場合は、要約をもとに質問を書き直して回答を補えます。
3. **ナレッジの下書きを作成** を押し、一意の ID を入力します。個人情報や特定のお客様だけに当てはまる条件を取り除き、回答の根拠を確認します。
4. **下書きに反映** で一覧を確認し、**公開する** で次の着信に反映します。編集と公開には `Phone.Editor` が必要です。

[操作監査ログ](docs/administration.md#操作監査ログ) では公開版の ID と変更した項目名を確認できます。テスト管理者モードでは利用者を区別できません。

### 個人宛ての電話を受ける

**個人別設定 → 個人を追加** で氏名、本人が着信を転送する元の番号、報告先メールアドレスを入力します。日本の国内番号と国際形式に対応します。登録済みの行を開くと編集・削除できます。新規登録では伝言受付とメール報告が有効です。QAと部署転送は必要なものだけオンにしてください。挨拶と追加指示は任意です。**公開する** を押すと次の着信から適用されます。無効にすると共通設定で応対し、報告しません。

回線によっては Twilio の着信通知に転送元番号（`ForwardedFrom`）が含まれません。試験着信の履歴で転送元と担当者を確認してください。転送元を特定できない場合（未通知・未登録・無効など）は、発信者番号で代用せず質問を受け付け、メールを送らずに**高リスク**として記録します。NTT CPaaS で転送履歴が届かない場合も対象です。個人設定が登録された環境では、不明な転送元からの部署転送はできません。

個人の挨拶が空欄の場合、共通の挨拶に `{name}` があればそれを使い、なければ「{name}はただいま電話に出られません。ご用件をお聞かせください。」と案内します。`{name}` は転送元の氏名で、挨拶、カスタムプロンプト、共通 YAML に使えます。転送元不明時は共通 YAML の `{name}` を「担当者」に置換します。既存の Foundry エージェントを使う場合は更新後に設定を再公開してください。

**受電履歴** のリスクは転送元が不明なら「高」に固定し、特定できた場合は文字起こしに基づく AI の参考判定を表示します。通常業務は低、不審な勧誘や強い苦情は中、詐欺や重大な被害の疑いは高とします。情報不足・失敗・過去の未評価は区別します。電話転送後など記録されない区間は判定できません。理由と推奨対応は詳細画面で確認できます。

### Azure OpenAI v1 から GPT-Live に接続する

App Service の環境変数に次の値を設定します。Live API と Responses API が利用できるリソースを選んでください。

| 環境変数 | 設定値 |
| --- | --- |
| `Phone__AzureOpenAIEndpoint` | `https://<resource>.openai.azure.com/openai/v1/` |
| `Phone__LiveModel` | GPT-Live のデプロイ名 |
| `Phone__ResponsesModel` | 委任と通話後の分析に使う Responses 対応モデルのデプロイ名 |
| `Phone__AzureOpenAIApiKey` | キー認証時だけ Key Vault 参照などで指定。省略時は Entra 認証 |
| `Phone__ManagedIdentityClientId` | ユーザー割り当てマネージド ID のクライアント ID（GUID）。システム割り当ての場合は省略 |

`Phone__FoundryProject` は省略できます。省略時は `Phone__AzureOpenAIEndpoint` の下の `responses` を使い、委任、通話後の分析、会話中の支援、YAML 採点にはすべて `Phone__ResponsesModel` のデプロイ名を指定します。音声接続には別途 `Phone__LiveModel` が必要です。

`AzureOpenAIEndpoint` は `FoundryProject` より優先されます。設定公開時にはアプリ内に版を保存し、着信時に [Live API](https://developers.openai.com/api/reference/resources/live/primary-websocket/) の `/openai/v1/live/sessions` に WebSocket で接続します。公開だけでは接続確認はできません。接続方式を切り替えたら設定を再公開し、テスト会話で確認してください。直接接続を使わない場合はエンドポイントとキーを両方省略し、従来の Foundry プロジェクトを指定します。

ユーザー割り当て ID は事前に App Service に関連付け、利用する Cosmos DB、Blob、Speech、Graph、AI への権限を付与します。既存の Bicep はシステム割り当て用です。キー認証は Live と Responses にのみ適用されます。開発時にクライアント ID を省略すると Graph 以外は DefaultAzureCredential を使います。

### 分析とメールの環境設定

- 分析には直接接続先または `Phone__FoundryProject` と同じアカウントの OpenAI v1 Responses API と `Phone__ResponsesModel` を使います。Entra 認証時は実行 ID にアカウントでの推論権限（Cognitive Services OpenAI User など）を付与し、JSON モード対応モデルを指定します。
- メールは Microsoft Graph の `POST /v1.0/users/{送信元}/sendMail` で送ります。Graph 認証は Development を含む全環境でマネージド ID（既定はシステム割り当て） を使用します。ローカルの Azure CLI サインインでは送信できません。App Service で選択したマネージド ID に Graph のアプリケーション権限 `Mail.Send` を付与し、Exchange Online で送信対象のメールボックスに権限を限定してください。管理画面のサインイン権限とは別です。
- 固定の送信元を使う場合は `Phone__EmailSender`（appsettings の `Phone.EmailSender`）に送信元メールボックスの UPN を設定します。空なら個人別設定の報告先を送信元にも使います。この場合は宛先本人のメールアドレスが送信可能な Microsoft 365 メールボックスの UPN と一致する必要があります。外部宛ては固定の送信元を指定してください。詳細リンクには `Phone__PublicOrigin` を使います。
- 終了後に録音復元と文字起こしを最大5分待ち、分析は最大3回試みます。分析できない場合も本人宛てに着信情報を送ります。宛先は着信時の公開版に固定されます。メールには要約・折り返し・応対結果を含め、録音やリスク判定は添付しません。「送信受付済」は Graph が要求を受け付けた状態です。結果不明時には自動再送せず、運用担当者がサービス側の履歴を確認してください。

### 着信許可・拒否と休業日

**設定 → 着信許可・拒否** に発信元を1行ずつ登録します。拒否リストは常に適用され、許可リストに番号があるとリスト外と非通知も拒否します。国内形式と国際形式の同じ番号は重複扱いです。拒否した着信は履歴に残り、メール報告は行いません。

**設定 → 休日・臨時休業** で祝日や連休を開始日から終了日まで登録します。曜日の営業時間よりも優先されます。期間別の案内が空なら時間外の案内を読み上げます。両設定とも「公開する」で次の着信から適用されます。

### 最初に公開する設定

1. **設定**で着信時の案内、営業時間、営業時間外の案内、録音と保存期間を確認します。曜日は営業を開始する曜日です。開始と終了が同じ時刻の場合、その曜日は終日営業です。日本の営業時間ならタイムゾーンは `Asia/Tokyo` を指定します。
2. **部署**で転送先を追加します。「総務」などの名前に加えて、「在職証明書の発行」「入退館カードの再発行」のように業務を具体的に書くと、AI が候補を区別しやすくなります。電話番号には国番号を含めます。たとえば東京の `03-1234-5678` は `+81312345678` です。
3. **設定**の YAML と CSV を編集するか、ファイルをアップロードします。内容を確認し、各画面の編集を **公開する** で保存します。部署画面と設定画面は編集内容をそれぞれ公開するため、移動する前に変更を保存してください。最初の公開で AI 応答を開始するためのエージェント版が作られます。
4. 運用担当者が用意したテスト用の電話で、営業時間内と時間外の案内、登録した質問への回答、部署への転送を試します。公開が通話中に行われた場合、新しい設定は次の着信に適用されます。

[YAML の初期テンプレート](PhoneAssistant/prompts.yaml) には `system`、`greeting`、`routing`、`fallback` の4項目があります。それぞれ、全体の応対方針、最初の挨拶、転送の判断、回答が見つからないときの応対を指定します。

管理画面の **ナレッジ** で質問や回答を検索し、カテゴリで絞り込めます。編集者は「ナレッジを追加」または各項目の「編集」「削除」で下書きを変更し、**公開する** を押すと次の着信から反映されます。画面を移動する前に公開してください。一括登録は **設定 → プロンプトとナレッジ** の `knowledge.csv` から行います。

[ナレッジ CSV の初期テンプレート](PhoneAssistant/knowledge.csv) は UTF-8 で保存します。たとえば、次の行を追加すると、受付時間を尋ねられた際に検索できる資料になります。

```csv
id,category,question,answer,keywords
hours-01,受付,電話受付は何時までですか,平日の17時までです。,営業時間 受付時間
```

`id` は行ごとに変えます。カンマや改行を含むセルは二重引用符で囲み、セル内の二重引用符は2つ重ねます。CSV の検索候補から AI が回答に採用した項目は、通話詳細の「参照ナレッジ」で確認できます。

### 録音を見る

**受電履歴**で対象の通話を開き、「録音・接続状況」で再生します。左チャンネルは発信者、右チャンネルは AI です。通話終了直後は断片を再生用ファイルに組み立てている場合があります。

「部分録音」が表示されたときは、通話切断や音声の欠落、割り込みで再生を確認できなかった区間を「保存範囲と再生確認」で確認できます。AI 音声は区間ごとに再生を確認するため、区間内で発信者が聞いた長さまでは分かりません。部署へ転送した後は転送結果を記録します。録音の対象は AI が応答した区間です。通話データの保存期間は初期設定で30日です。

## 運用担当者向けの初期導入

次のサービスを設定できる社内担当者が作業します。アカウントの秘密値は Azure Key Vault に登録します。

- **Twilio / NTT CPaaS**。受電番号、着信通知、AI との双方向音声接続を提供します。部署への転送には Twilio を使います。
- **Azure AI Foundry**。GPT-Live Voice Agent が音声で応対し、Responses モデルがナレッジや部署の選択を支援します。Voice Agent は対応リソースで利用できるプレビュー機能です。
- **Microsoft Entra ID**。社内利用者を認証し、管理画面の閲覧と編集を分けます。
- **Azure App Service、Cosmos DB、Blob Storage**。アプリを起動し、設定、履歴、録音を保存します。初期インフラ定義は [infra/main.bicep](infra/main.bicep) にあります。

1. Foundry プロジェクトに GPT-Live と Responses 用モデルをデプロイし、モデルのデプロイ名を控えます。
2. Entra で単一テナントの Web アプリを登録します。`Phone.Viewer` と `Phone.Editor` のアプリロールを作って利用者またはグループに割り当てます。App Service のホスト名が決まったら、`https://<ホスト名>/signin-oidc` を Web のリダイレクト URI に登録します。
3. Bicep を使って Azure リソースを作成します。必要な入力値は Foundry のアカウント・プロジェクト・デプロイ名と Entra のアプリ ID です。作業者には対象リソースグループでのデプロイ権限とロール割り当て権限が必要です。
4. 作成した Key Vault に `entra-client-secret`、`twilio-account-sid`、`twilio-auth-token`、`twilio-number` を登録します。番号は E.164 形式です。App Service がシークレット参照を解決できたことを確認します。Azure への実行時アクセスには App Service のマネージド ID を使います。
5. 下記の「配信用にビルドする」で生成した出力を App Service に配置し、管理画面にサインインして初期設定を公開します。
6. Twilio の着信通知を `https://<ホスト名>/twilio/incoming` に、ステータス通知を `https://<ホスト名>/twilio/status` に設定します。どちらも POST を選びます。Twilio の署名は公開 URL を含むので、アプリ設定の `Phone__PublicOrigin` と同じオリジンを指定します。

Twilio の導入時は実番号から、初回案内、質問への回答、発話による再生の中断、転送先での応答、話中・無応答からの復帰を試します。切断後に部分録音と文字起こしが残ることも確認してください。自動テストには模擬接続を使います。実際の電話と Azure 上での確認はこの導入試験で行います。

## NTT CPaaS で受電する場合

上記の Twilio 用シークレットと通知先の代わりに、次の設定を使います。Foundry と管理画面の初期公開は共通です。

1. [NTT CPaaS の Voice API](https://docs.nttcpaas.com/api/voice.html) で `POST /calls/1/media-stream-configs` を実行します。`type` は `WEBSOCKET_ENDPOINT`、`name` は任意、`url` は `wss://<ホスト名>/ntt/media`、`sampleRate` は文字列の `"8000"` とし、応答の `id` を控えます。
2. 受電番号を Calls API に関連付けます。イベント通知先を `https://<ホスト名>/ntt/events`（POST）に設定し、Basic 認証のユーザー名を `phone`、パスワードを専用のランダムな秘密値にします。`CALL_RECEIVED`、`CALL_ESTABLISHED`、`SAY_FINISHED`、`CALL_FINISHED`、`CALL_FAILED` を通知してください。
3. App Service のアプリ設定に次の値を入れて再起動します。ローカルの `appsettings.json` では `Phone` セクション内で `Phone__` を除いた名前を使います。秘密値には Key Vault 参照や環境変数を使い、リポジトリに保存しないでください。

| アプリ設定 | 値 |
| --- | --- |
| `Phone__NttCpaasApiKey` | Calls API キー本体（`App ` を除く） |
| `Phone__NttCpaasBaseUrl` | 通話操作用の契約先 HTTPS オリジン（パスなし） |
| `Phone__NttCpaasNumber` | 国番号付き受電番号（先頭の + は任意） |
| `Phone__NttCpaasWebhookSecret` | 手順 2 のパスワード |
| `Phone__NttCpaasWebsocketEndpointConfigId` | 手順 1 の id |

Twilio の公開 URL、アカウント SID、認証トークン、番号がそろうと Twilio を優先します。NTT に切り替える際は `Phone__TwilioAuthToken` を空にしてください。既存の Bicep は Twilio の Key Vault 参照を設定するため、再デプロイ時にも確認してください。どちらも設定不足なら受電を無効にして起動します。資格情報の有効性は起動時には照会しません。

[NTT CPaaS の通知仕様](https://docs.nttcpaas.com/openapi_voice.json) に従い、`CALL_RECEIVED` の `properties.forwardedFrom[].number` と個人設定を照合します。国内番号と国番号付き（+ の有無は任意）の両方に対応します。経由した番号のうち有効な登録者が一人に絞れる場合のみ本人向けの応対・報告を行います。回線によっては履歴が通知されないため、試験着信で転送元番号と担当者を確認してください。

NTT では AI 応答と録音に対応します。部署への電話転送、ブラウザー受電、送信済み音声の取り消しと再生確認は利用できません。[WebSocket の仕様](https://ib.nttcpaas.com/docs/voice-and-video/calls/use-websocket-streaming) に合わせ、音声は 8 kHz の L16 を 20 ms 単位で送受信します。

NTT CPaaS の導入試験では、実番号への着信、初回案内、AI との双方向音声、切断後の履歴と録音を確認します。営業時間外の案内と切断も確認してください。実回線を使う試験は運用担当者と対象番号を確認してから行います。

## 開発者向け

### ローカルでビルドして起動する

.NET 10 SDK と Node.js 24 を用意します。Git で取得したリポジトリのルートから次を実行します。

```sh
dotnet build -warnaserror
npm --prefix PhoneAssistant/ClientApp ci
npm --prefix PhoneAssistant/ClientApp run generate
dotnet run --project PhoneAssistant
```

Windows では開発サーバーの自動起動時に PATH 上の `node.exe` で Vite を直接実行します。初回の依存関係の取得と API クライアント生成には引き続き npm が必要です。

ブラウザーで `http://localhost:5173` を開くと Vite の管理画面にアクセスできます。ASP.NET Core は `http://localhost:5080` で動作し、開発画面が API とライブ通知を転送します。通常は管理画面の操作に Entra 設定とロールが必要です。ローカルの Web リダイレクト URI は `http://localhost:5173/signin-oidc` です。外部からの電話をローカル環境で試す場合は、WebSocket を通せる公開 HTTPS オリジンが別途必要です。

環境設定は `Phone__<項目名>` の環境変数で渡せます。ソース中の設定ファイルへ秘密値を書き込まないでください。Cosmos と Blob の接続先を省略した開発環境では、データを `PhoneAssistant/App_Data` に保存します。実際の着信や顧客データを開発用の保存先へ持ち込まないでください。

### コンソールで AI と会話する

`Phone__TwilioAuthToken` と `Phone__NttCpaasApiKey` を両方空にして起動すると、電話とブラウザーの受電が停止し、対話端末から会話できます。**ライブ監視も使う場合**は上記のローカル開発手順で管理画面を準備し、次の手順で起動します。

1. Windows では NAudio.WinMM を NuGet で自動取得するため、SDL2.dll の配置は不要です。既定のマイクとスピーカーを確認し、Windows のプライバシー設定でデスクトップアプリのマイク使用を許可してください。Ubuntu は `libsdl2-2.0-0`、macOS は `brew install sdl2` で SDL2 を用意します。
2. Azure OpenAI v1 の場合は上記の直接接続設定を使います。Foundry の場合は `Phone__FoundryProject` にプロジェクト URL、`Phone__LiveModel` と `Phone__ResponsesModel` にデプロイ名を設定します。開発環境では `az login` などで Foundry にアクセスできるアカウントにサインインします。
3. リポジトリ直下で `dotnet run --project PhoneAssistant` を実行します。管理画面が不要な場合だけ末尾に ` -- --Phone:LaunchVite=false` を追加します。起動と同時に会話テストを開始します。公開済みの設定があればその版を使います。未公開の場合、Azure OpenAI 直接接続では組み込みの設定を使い、Foundry では初回の公開時だけ Y で確認します。
4. 接続すると AI が公開済みの挨拶で電話に出ます。最初にこちらから話しかける必要はありません。第一声を待つ間（最大 3 秒）はマイクの音声を送りません。挨拶が聞こえたら用件を話してください。Enter で会話を終了し、もう一度 Enter を押すと再開します。Ctrl+C でアプリを終了します。

[ライブ監視](http://localhost:5173/#live) を開くと「AI 会話テスト」に経過時間と双方の文字起こしが表示されます。マイク側は「発信者」と表示されます。閲覧権限を持つ利用者には会話中の内容が見えます。終了すると一覧から消え、受電履歴には残りません。

会話中はコンソールに「あなた」「AI」の文字起こし、委任の状態、関数名・引数・結果・処理時間を時刻付きで表示します。発話内容やナレッジの検索結果が含まれるので、ログを共有する前に個人情報や社内情報を確認してください。

音声は設定した AI 接続先に送信されます。テスト会話ではナレッジ検索を使えます。アプリの履歴、録音、部署転送、報告メールは対象外です。標準入力をリダイレクトした起動ではマイクは開きません。

### サインインを省略して全権限で試す

上記の起動手順では `appsettings.Development.json` の `Phone:LocalTestAdmin` が既定で有効です。Development 環境のループバック接続で、全員が同じ「テスト管理者」として閲覧・編集・公開できます。公開操作は接続先に反映されるのでテスト用のデータとサービスを使い、管理画面を外部に転送しないでください。通常の認証に戻すには`Phone__LocalTestAdmin=false` を指定して再起動します。

ブラウザー受電は初期状態でオフです。受電を試す場合は [担当者を部署に登録](docs/web-operator.md) し、「受電」で「受電待機中」をオンにします。着信ごとに「応答」を押すと通話が始まります。

### 検査を実行する

```sh
dotnet build -warnaserror
dotnet test --filter 'Category!=Integration' --collect:"XPlat Code Coverage"
cd PhoneAssistant/ClientApp
npm run generate
npm run typecheck
npm run lint
npm run format:check
npm test
npm run build
```

本体とテストに StyleCop が適用され、XML ドキュメントが生成されます。管理画面には React と Hooks を含む ESLint と Prettier が適用されます。React のユニットテストは Vitest と React Testing Library を使い、外部サービスに接続せずに実行できます。`npm test -- --coverage` で生成 API クライアントを除いた行・分岐のカバレッジを計測できます。整形をファイルに反映する場合は `npm run format` を実行します。型検査は TypeScript 7 を使い、ESLint のパーサー用には互換性のある TypeScript 6 を別途用意しています。

GitHub Actions の手動起動と、Cosmos DB Emulator・Azurite を使った結合テストの実行方法は [CI とストレージ結合テスト](docs/ci-tests.md) を参照してください。

### 配信用にビルドする

```sh
dotnet publish PhoneAssistant -c Release -o ./publish
```

`publish/` に ASP.NET Core と管理画面のファイルがそろいます。本番では同じ App Service が API と管理画面を配信します。

ブラウザーで AI からの転送を受ける場合は、担当者登録と受電待機の手順を参照してください。 [ブラウザー受電](docs/web-operator.md)

## YAML で AI 会話を自動テストする

[新形式のサンプル](scenario.yaml) と [一括実行用の台本](scenarios) を参照してください。発行先にはテスト用のファイルを別途用意します。開発時はリポジトリ直下で `dotnet run --project PhoneAssistant -- --scenario ../scenario.yaml` を実行できます。

```powershell
PhoneAssistant.exe --scenario scenario.yaml
PhoneAssistant.exe --scenario ./scenarios --report ./results
```

[シナリオの書き方と合否判定](docs/scenarios.md) に沿って、架空の発言を `steps` に並べます。音声デバイスは不要です。旧形式の文字列配列を使う場合は、各発言を `say` に移してください。
