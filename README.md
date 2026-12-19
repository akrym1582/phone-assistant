# 電話アシスタント

電話をかけた人の用件を AI が日本語で聞き取り、登録済みの案内を答えたり、転送可能な回線で発信者の確認を取って担当部署へつないだりするシステムです。発信者は設定された Twilio または NTT CPaaS の番号に電話をかけるだけで利用できます。社内担当者は管理画面から応対内容を変更し、対応中の電話や終了した通話を確認できます。

[Twilio と NTT CPaaS の違い](docs/line-comparison.md) で、音声形式、割り込み、転送、録音、復旧の条件を比較できます。

**NTT CPaaS を利用中の方へ**　この版から部署への電話転送は既定で有効です。設定を追加せずに更新した場合も、公開済みの部署と個人別の許可条件がそろうと発信者の了承後に部署へ発信し、通話料がかかる場合があります。受電だけで運用する場合や契約を確認中の場合は、更新前に `Phone__NttCpaasTransferEnabled=false` を指定してください。[回線設定と確認手順](#ntt-cpaas-で受電する場合)

動作や連携の詳細は [システム仕様書](docs/README.md) を参照してください。

## コールセンターを設定する

新規構築時は [業務機能の導入手順](docs/center.md) を参照してください。管理画面の **業務機能設定** では、未設定時に **業務管理** の7項目がすべてオンになります。保存済みの設定は維持します。メール送信には通知先の登録が必要です。通話制御と分析・言語の機能は既定でオフです。NTT CPaaS の電話転送はアプリ設定で制御します。新しいデータ領域を使用してください。

以下の機能はアプリ設定で個別に有効化します。既定はすべて無効です。まず検証環境で[段階導入の手順](docs/center.md#段階導入と切り戻し)に従ってください。

| 設定 | 有効にしたときの動作 |
| --- | --- |
| `Phone__TransferSignalsEnabled` | [NTT CPaaS の転送処理と復帰](docs/transfer-monitoring.md)を保存直後に通知します。定期照合も続けます。 |
| `Phone__TwilioWebRtcEnabled` / `Phone__NttCpaasWebRtcEnabled` | [ブラウザー直接受電](docs/web-operator.md)。既定はオフです。Web 受電部署に公開済みの有効な番号があれば、オフの間は発信者の了承後に有料の外線転送を行います。 |
| `Phone__HandoffEnabled` | [担当者への引き継ぎ](docs/web-operator.md)を表示します。 |
| `Phone__HandoffSummaryEnabled` | 引き継ぎ有効時に、発話から補足情報を非同期で抽出します。 |
| `Phone__KnowledgeProposalsEnabled` | 通話から[ナレッジ改善候補](docs/knowledge-proposals.md)を集計します。公開には編集者の操作が必要です。 |

## 管理画面を使う

[画面付きガイド](docs/admin-screens.md)で、ダッシュボードの読み方、受電履歴から AI 通話要約を開く手順、着信制限と休業日の設定を確認できます。

運用担当者から管理画面の URL を受け取り、**Entra ID でサインイン**を選んで社内アカウントで入ります。アクセスを拒否された場合は、社内の Entra 管理者にアプリへの割り当てを確認してください。

Release 発行後は Vite を起動せず、ASP.NET Core がサインイン画面の HTML と JS・CSS を未認証でも配信します。サインイン前の `/api/identity` は 401 を返します。

| 画面 | できること |
| --- | --- |
| ダッシュボード | 現在受電中の件数（AI 会話テストを含む）と、今日・7日間・30日間の実際の着信数、完結率、転送率、平均通話時間、時間外・拒否件数と日別推移を表示します。 |
| ライブ監視 | 進行中の電話、経過時間、話者別の文字起こし、部署への転送状況を確認できます。[通話中の分析](docs/insights.md)を有効にすると、一覧にリスク・感情・用件、詳細に判定理由や対応案も表示します。 |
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

**個人別設定 → 個人を追加** で氏名、本人が着信を転送する元の番号、報告先メールアドレスを入力します。日本の国内番号と国際形式に対応します。登録済みの行を開くと編集・削除できます。新規登録では伝言受付とメール報告が有効です。QAと部署転送は必要なものだけオンにしてください。挨拶と追加指示は任意です。**公開する** を押すと次の着信から適用されます。無効にすると「転送元が不明な場合」の設定が適用されます。

回線によっては Twilio の着信通知に転送元番号（`ForwardedFrom`）が含まれません。試験着信の履歴で転送元と担当者を確認してください。NTT CPaaS で転送履歴が届かない場合もあります。発信者番号で転送元を代用しません。

**個人別設定 → 転送元が不明な場合** で、未通知・未登録・無効など、有効な登録者を一人に特定できない着信の応対を設定します。たとえば質問には回答せず部署へ取り次ぎ、共通窓口に報告する場合は、QA 対応をオフ、部署転送とメール報告をオンにし、報告先メールアドレスを1件入力して **公開する** を押します。転送には回線と部署の設定、発信者の了承も必要です。

未設定時は QA 対応がオン、メール報告がオフです。部署転送は個人設定が一件もないときだけオンです。設定変更後は個人設定の件数が変わっても指定値が維持されます。**既定に戻す** を押して公開すると、専用の報告先を解除して既定の動作に戻せます。

個人の挨拶が空欄の場合、共通の挨拶に `{name}` があればそれを使い、なければ「{name}はただいま電話に出られません。ご用件をお聞かせください。」と案内します。`{name}` は転送元の氏名で、挨拶、カスタムプロンプト、共通 YAML に使えます。転送元不明時は共通 YAML の `{name}` を「担当者」に置換します。

**受電履歴** のリスクは転送元の特定可否にかかわらず、文字起こしに基づく AI の参考判定を表示します。通常業務は低、不審な勧誘や強い苦情は中、詐欺や重大な被害の疑いは高とします。情報不足・失敗・過去の未評価は区別します。電話転送後など記録されない区間は判定できません。理由と推奨対応は詳細画面で確認できます。

### Azure OpenAI v1 から GPT-Live に接続する

App Service の環境変数に次の値を設定します。Live API と Responses API が利用できるリソースを選んでください。

| 環境変数 | 設定値 |
| --- | --- |
| `Phone__AzureOpenAIEndpoint` | `https://<resource>.openai.azure.com/openai/v1/` |
| `Phone__LiveModel` | GPT-Live のデプロイ名 |
| `Phone__ResponsesModel` | 委任と通話後の分析に使う Responses 対応モデルのデプロイ名 |
| `Phone__AzureOpenAIApiKey` | キー認証時だけ Key Vault 参照などで指定。省略時は Entra 認証 |
| `Phone__ManagedIdentityClientId` | ユーザー割り当てマネージド ID のクライアント ID（GUID）。システム割り当ての場合は省略 |

`Phone__AzureOpenAIEndpoint` の下の `responses` に直接接続します。委任、通話後の分析、会話中の支援、YAML 採点には `Phone__ResponsesModel`、音声接続には `Phone__LiveModel` のデプロイ名を指定します。

設定公開時にはアプリ内に版を保存し、着信時に [Live API](https://developers.openai.com/api/docs/guides/live/) の `/openai/v1/live/sessions` に WebSocket で接続します。設定公開時には外部エージェントを作成しません。接続確認には会話テストを使ってください。

ユーザー割り当て ID は事前に App Service に関連付け、利用する Cosmos DB、Blob、Speech、Graph、AI への権限を付与します。既存の Bicep はシステム割り当て用です。キー認証は Live と Responses にのみ適用されます。開発時にクライアント ID を省略すると Graph 以外は DefaultAzureCredential を使います。

### 分析とメールの環境設定

- 分析には同じ接続先の OpenAI v1 Responses API と `Phone__ResponsesModel` を使います。Entra 認証時は実行 ID にアカウントでの推論権限（Cognitive Services OpenAI User など）を付与し、JSON モード対応モデルを指定します。
- メールは Microsoft Graph の `POST /v1.0/users/{送信元}/sendMail` で送ります。Graph 認証は Development を含む全環境でマネージド ID（既定はシステム割り当て） を使用します。ローカルの Azure CLI サインインでは送信できません。App Service で選択したマネージド ID に Graph のアプリケーション権限 `Mail.Send` を付与し、Exchange Online で送信対象のメールボックスに権限を限定してください。管理画面のサインイン権限とは別です。
- 固定の送信元を使う場合は `Phone__EmailSender`（appsettings の `Phone.EmailSender`）に送信元メールボックスの UPN を設定します。空なら個人別設定の報告先を送信元にも使います。この場合は報告先メールアドレスが送信可能な Microsoft 365 メールボックスの UPN と一致する必要があります。外部宛ては固定の送信元を指定してください。詳細リンクには `Phone__PublicOrigin` を使います。
- 終了後に録音復元と文字起こしを最大5分待ち、分析は最大3回試みます。分析できない場合も報告が有効なら指定先に着信情報を送ります。宛先は着信時の公開版に固定されます。メールには要約・折り返し・応対結果を含め、録音やリスク判定は添付しません。「送信受付済」は Graph が要求を受け付けた状態です。結果不明時には自動再送せず、運用担当者がサービス側の履歴を確認してください。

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

**受電履歴**で対象の通話を開き、「録音・接続状況」で再生します。左チャンネルは発信者、右チャンネルは AI またはブラウザーの担当者です。通話終了直後は断片を再生用ファイルに組み立てている場合があります。

「部分録音」が表示されたら「保存範囲と再生確認」を開きます。Twilio では再生確認の有無を、NTT CPaaS では送信した音声を確認できます。部署の電話を呼び出している間と、部署の電話につながった後の会話は録音・文字起こしの対象外です。不通で AI に戻ると、同じ受電履歴に新しい録音区間ができます。保管期間の初期値は30日です。[録音範囲と保存期限](docs/recording-and-runtime.md)

## 運用担当者向けの初期導入

[ストレージ一覧](docs/recording-and-runtime.md#ストレージ一覧) で、Cosmos DB と Blob のコンテナー名、Table・Queue の使用状況、権限、保存期限を確認できます。

次のサービスを設定できる社内担当者が作業します。アカウントの秘密値は Azure Key Vault に登録します。

- **Twilio / NTT CPaaS**。受電番号、着信通知、AI との双方向音声接続を提供します。NTT CPaaS の部署転送は既定で有効です。導入前に契約と実回線の動作を確認してください。
- **Azure OpenAI**。Live が音声で応対し、Responses がナレッジや部署の選択、応対の分析を担当します。
- **Microsoft Entra ID**。社内利用者を認証し、管理画面の閲覧と編集を分けます。
- **Azure App Service、Cosmos DB、Blob Storage**。アプリを起動し、設定、履歴、録音を保存します。初期インフラ定義は [infra/main.bicep](infra/main.bicep) にあります。

1. Azure OpenAI で Live と Responses の対応モデルをそれぞれデプロイし、デプロイ名を控えます。
2. Entra で単一テナントの Web アプリを登録します。`Phone.Viewer` と `Phone.Editor` のアプリロールを作って利用者またはグループに割り当てます。App Service のホスト名が決まったら、`https://<ホスト名>/signin-oidc` を Web のリダイレクト URI に登録します。
3. Bicep を使って Azure リソースを作成します。必要な入力値は Azure OpenAI のアカウント名とモデルのデプロイ名と Entra のアプリ ID です。作業者には対象リソースグループでのデプロイ権限とロール割り当て権限が必要です。
4. 作成した Key Vault に `entra-client-secret`、`twilio-account-sid`、`twilio-auth-token`、`twilio-number` を登録します。番号には日本の国内形式または E.164 形式を使えます。App Service がシークレット参照を解決できたことを確認します。Azure への実行時アクセスには App Service のマネージド ID を使います。
5. 下記の「配信用にビルドする」で生成した出力を App Service に配置し、管理画面にサインインして初期設定を公開します。
6. Twilio の着信通知を `https://<ホスト名>/twilio/incoming` に、ステータス通知を `https://<ホスト名>/twilio/status` に設定します。どちらも POST を選びます。Twilio の署名は公開 URL を含むので、アプリ設定の `Phone__PublicOrigin` と同じオリジンを指定します。

[Twilio の音声接続の自動復旧](docs/twilio-recovery.md) は既定で有効です。停止する場合は `Phone__TwilioRecoveryEnabled=false` を指定します。元の着信が継続し、Twilio から署名付きの復旧要求が届くことが再開の条件です。複数台では共有 Cosmos DB と Blob Storage を使用してください。

Twilio の導入時は実番号から、初回案内、質問への回答、発話による再生の中断、転送先での応答、話中・無応答からの復帰を試します。切断後に部分録音と文字起こしが残ることも確認してください。自動テストには模擬接続を使います。実際の電話と Azure 上での確認はこの導入試験で行います。

## NTT CPaaS で受電する場合

上記の Twilio 用シークレットと通知先の代わりに、次の設定を使います。Azure OpenAI と管理画面の初期公開は共通です。

1. [NTT CPaaS の Voice API](https://docs.nttcpaas.com/api/voice.html) で `POST /calls/1/media-stream-configs` を実行します。`type` は `WEBSOCKET_ENDPOINT`、`name` は任意、`url` は `wss://<ホスト名>/ntt/media`、`sampleRate` は文字列の `"8000"` とし、応答の `id` を控えます。
2. 受電番号を Calls API に関連付けます。イベント通知先を `https://<ホスト名>/ntt/events`（POST）に設定し、Basic 認証のユーザー名を `phone`、パスワードを専用のランダムな秘密値にします。`CALL_RECEIVED`、`CALL_ESTABLISHED`、`SAY_FINISHED`、`CALL_FINISHED`、`CALL_FAILED` を通知してください。
3. App Service のアプリ設定に次の値を入れて再起動します。ローカルの `appsettings.json` では `Phone` セクション内で `Phone__` を除いた名前を使います。秘密値には Key Vault 参照や環境変数を使い、リポジトリに保存しないでください。

| アプリ設定 | 値 |
| --- | --- |
| `Phone__NttCpaasApiKey` | Calls API キー本体（`App ` を除く） |
| `Phone__NttCpaasBaseUrl` | 通話操作用の契約先 HTTPS オリジン（パスなし） |
| `Phone__NttCpaasNumber` | 国内形式または国番号付きの受電番号（先頭の + は任意）。部署転送時の発信元にも使用 |
| `Phone__NttCpaasTransferEnabled` | 部署の電話番号への転送。省略時は `true`。新規の電話転送を停止する場合は `false` |
| `Phone__NttCpaasRecoveryEnabled` | [既存会議への音声の再追加](docs/ntt-recovery.md)。既定は `true`。共有 Cosmos DB・Blob と契約回線での事前検証が必要 |
| `Phone__NttCpaasWebhookSecret` | 手順 2 のパスワード |
| `Phone__NttCpaasWebsocketEndpointConfigId` | 手順 1 の id |

Twilio の公開 URL、アカウント SID、認証トークン、番号がそろうと Twilio を優先します。NTT に切り替える際は `Phone__TwilioAuthToken` を空にしてください。Bicep は `nttBaseUrl` が空なら Twilio、指定時は NTT の Key Vault 参照を設定します。どちらも設定不足なら受電を無効にして起動します。資格情報の有効性は起動時には照会しません。

[NTT CPaaS の通知仕様](https://docs.nttcpaas.com/openapi_voice.json) に従い、`CALL_RECEIVED` の `properties.forwardedFrom[].number` と個人設定を照合します。国内番号と国番号付き（+ の有無は任意）の両方に対応します。経由した番号のうち有効な登録者が一人に絞れる場合のみ本人向けの応対・報告を行います。回線によっては履歴が通知されないため、試験着信で転送元番号と担当者を確認してください。

NTT では AI 応答と録音に対応します。AI からの[ブラウザー転送](docs/web-operator.md)は電話発信を無効にしても利用できます。送信済み音声の取り消しと再生確認は利用できません。[WebSocket の仕様](https://ib.nttcpaas.com/docs/voice-and-video/calls/use-websocket-streaming) に合わせ、音声は 8 kHz の L16 を 20 ms 単位で送受信します。

NTT の音声接続の自動復旧も既定で有効です。共有ストレージがない環境や契約回線で再参加を検証する前は、起動前に `Phone__NttCpaasRecoveryEnabled=false` を指定してください。

### NTT CPaaS で部署の電話を呼び出す

1. 契約番号からの外線発信、発信者番号、三者分の同時通話枠、会議と発信の課金を確認します。部署側と WebSocket 側の `CALL_ESTABLISHED`、`CALL_FAILED`、`CALL_FINISHED` も同じ通知先に届けます。
2. **部署**で「転送を有効にする」をオン、「Web 受電」をオフにします。「転送先番号」には自局以外の番号を国内形式（`03-1234-5678` など）または国際形式で入力します。公開時に `+81312345678` のように正規化されます。担当業務や問い合わせ例も登録して公開します。
3. **個人別設定**を使う場合は、対象者の「部署転送」をオンにして公開します。新規の個人設定ではオフです。登録者を特定できない着信では転送できません。個人設定が一件もない共通窓口では、この照合を省略します。
4. 検証用の番号で、AI が転送先を伝え、発信者の了承後にだけ呼び出すことを確かめます。20秒は呼び出しの目安です。応答がなければ部署側の終話を確認してから、同じ着信で AI が用件を引き継ぎます。

[実回線の試験と停止手順](docs/ntt-transfer.md) · [接続の仕組み](docs/telephony.md#ntt-cpaas-の部署転送) · [ブラウザーでの手動介入](docs/web-operator.md#ライブ監視から引き取る)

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
2. 上記の直接接続設定で Azure OpenAI のエンドポイント、Live と Responses のデプロイ名、認証方法を設定します。
3. リポジトリ直下で `dotnet run --project PhoneAssistant` を実行します。管理画面が不要な場合だけ末尾に ` -- --Phone:LaunchVite=false` を追加します。起動と同時に会話テストを開始します。公開済みの設定があればその版を使います。未公開の場合は組み込みの設定を使います。
4. 接続すると AI が公開済みの挨拶で電話に出ます。最初にこちらから話しかける必要はありません。第一声を待つ間（最大 3 秒）はマイクの音声を送りません。挨拶が聞こえたら用件を話してください。Enter で会話を終了し、もう一度 Enter を押すと再開します。Ctrl+C でアプリを終了します。

[ライブ監視](http://localhost:5173/#live) を開くと「AI 会話テスト」に経過時間と双方の文字起こしが表示されます。マイク側は「発信者」と表示されます。閲覧権限を持つ利用者には会話中の内容が見えます。終了すると一覧から消え、受電履歴には残りません。

会話中はコンソールに「あなた」「AI」の文字起こし、委任の状態、関数名・引数・結果・処理時間を時刻付きで表示します。発話内容やナレッジの検索結果が含まれるので、ログを共有する前に個人情報や社内情報を確認してください。

音声は設定した AI 接続先に送信されます。テスト会話ではナレッジ検索を使えます。アプリの履歴、録音、部署転送、報告メールは対象外です。標準入力をリダイレクトした起動ではマイクは開きません。

### サインインを省略して全権限で試す

上記の起動手順では `appsettings.Development.json` の `Phone:LocalTestAdmin` が既定で有効です。Development 環境のループバック接続で、全員が同じ「テスト管理者」として閲覧・編集・公開ができ、有効な全部署の受電担当者として扱われます。電話回線を設定しない AI 会話テスト中はブラウザー受電を停止します。公開操作は接続先に反映されるのでテスト用のデータとサービスを使い、管理画面を外部に転送しないでください。通常の認証に戻すには`Phone__LocalTestAdmin=false` を指定して再起動します。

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

Twilio または NTT CPaaS でブラウザーに AI からの転送を受ける場合は、担当者登録と受電待機の手順を参照してください。 [ブラウザー受電](docs/web-operator.md)

## YAML で AI 会話を自動テストする

[新形式のサンプル](scenario.yaml) と [一括実行用の台本](scenarios) を参照してください。発行先にはテスト用のファイルを別途用意します。開発時はリポジトリ直下で `dotnet run --project PhoneAssistant -- --scenario ../scenario.yaml` を実行できます。

```powershell
PhoneAssistant.exe --scenario scenario.yaml
PhoneAssistant.exe --scenario ./scenarios --report ./results
```

[シナリオの書き方と合否判定](docs/scenarios.md) に沿って、架空の発言を `steps` に並べます。音声デバイスは不要です。旧形式の文字列配列を使う場合は、各発言を `say` に移してください。
