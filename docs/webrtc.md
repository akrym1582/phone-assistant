# WebRTC 直接受電

回線別に明示的に有効化した場合だけ、担当者ブラウザーから回線事業者へ接続します。音声中継機、有人のライブ字幕、CPaaS 録音は使いません。AI 区間の音声接続は従来どおりです。

- Web 受電部署は、対象回線の設定がオフのときだけ公開済みの有効な外線番号を使えます。転送許可、発信者の了承、自局除外、NTT の電話転送設定を適用します。設定不足・無応答・通信障害で外線を自動発信しません。
- 待機通知と一人だけの受話権を共有し、通常転送・手動介入・障害時の代替応答で同じ接続を使います。担当者による通常終了は先にサーバーで記録します。予期せぬ切断時は顧客側の通話が続いていれば AI 復帰を試みます。
- 録音を有効にした通話ではブラウザーで発信者と担当者を左右に分けて保存します。音声取得失敗は受話を妨げず、欠落を明示します。終話後の Azure Speech 認識を経て要約します。

## 回線別設定

App Service のアプリ設定名を示します。appsettings.json では Phone 配下の同名項目を使います。設定を全台でそろえ、再起動してください。

| 設定 | 用途 |
| --- | --- |
| Phone__TwilioWebRtcEnabled | 既定 false。通常のアカウント SID、Auth Token、番号、公開 HTTPS URL に加えて Voice SDK 受信を有効化 |
| Phone__TwilioApiKeySid / Phone__TwilioApiKeySecret | Twilio API Key の SID とシークレット。Bicep では twilioWebRtcEnabled を true にして Key Vault に twilio-api-key-sid と twilio-api-key-secret を登録 |
| Phone__NttCpaasWebRtcEnabled | 既定 false。Bicep は nttWebRtcEnabled。国内 Voice 契約で WebRTC を有効化し、既存の API キーにトークン発行と Calls API の権限を設定 |
| Phone__OperatorSpeechEndpoint | Azure AI Foundry の Speech 対応リソースの HTTPS オリジン。例は https://example.cognitiveservices.azure.com/ 。未設定なら担当者区間の文字起こしを「記録欠落」として確定し、認識を待たずに要約へ進む。録音は再生可能 |
| Phone__OperatorSpeechApiVersion | 既定 2025-10-15。Bicep では operatorSpeechEndpoint と operatorSpeechApiVersion を指定 |

Azure の実行 ID に Speech リソースの Cognitive Services Speech User 権限を付与します。Speech の高速文字起こし API に WAV とチャンネル 0、1 を送り、応答を発信者と担当者に分けます。Responses のモデル設定は要約などのテキスト処理用です。文字起こし失敗時も録音を保持します。

## 接続と切断

1. 管理画面のサインインと最新の部署所属を確認し、SignalR の /operator/hub で通知します。Cosmos DB の calls コンテナで operatorPresence、operatorLease、operatorSlot を共有します。複数台では同じデータベースと録音ストレージが必要です。
2. 最初に受電権を取得した担当者が /operator/token/{id} にチケットを POST します。サーバーは試行ごとの宛先に有効期間 5 分の資格情報を発行します。Twilio は受信のみの Voice Grant、NTT は契約先の POST /webrtc/1/token を使用します。API キーはブラウザーに渡しません。
3. SDK 登録後に /operator/ready/{id} でチケットを消費します。受電と登録の期限は招待から 20 秒です。Twilio は Dial Client、NTT は会議に WEBRTC 参加者を追加します。音声の通り道に App Service は入りません。
4. 終話ボタンは /operator/hangup/{call}/{id} に終了意思を保存して SDK を切断します。予期せぬ切断時は Twilio の Dial action、NTT の子通話終了イベントと状態照会で復帰を試みます。親通話終了、通知未達、会議消滅、NTT の復旧無効時には復帰できない場合があります。

## 接続事前診断

受電画面の「接続を診断」で、マイクの利用、ブラウザーの WebRTC 対応、選択中の回線事業者への SDK 登録を確認します。手動診断ではマイクに向かって話すと、端末内で最大 3 秒間、入力音量も確認します。無音の場合は注意を表示します。診断だけでは待機しません。待機開始時と手動介入前にも確認し、失敗時は受電を開始せず対処方法を表示します。診断後は一時登録を解放します。実際の発信、会議への参加、マイク音声の送信は行いません。診断で確認できるのは認証とシグナリングまでです。TURN の疎通と双方向の音声は実回線で別途確認してください。

POST /operator/preflight は WebRTC が有効で、公開中の Web 受電部署に所属する本人だけが利用できます。診断専用のランダムな識別子と短時間のトークンを使い、通話の受電権は発行しません。

## 録音の保存

録音オンの場合、担当者ブラウザーが発信者と担当者の音声を 16 kHz で取り込み、WebCodecs で独立したモノラルの Opus 2 本（各 16 kbps 固定、合計 32 kbps）に圧縮します。両者の声を分離したまま 5 秒ごとに /operator/record/{call}/{id}/{連番} へ送ります。空の最終データが終了印です。既存の非公開録音 Blob に {call}/{id}/{連番}.opusbin だけを音声データとして保存し、通話の保存期限に従って削除します。専用の Table や Queue は追加しません。未送信分は同じ端末の IndexedDB に一時保存し、送信成功後に削除します。通信障害時には間隔を延ばしながら再試行し、オンライン復帰、画面再表示、同じ担当者の管理画面再起動でも再送します。終端の通知は先行する音声の送信後に届けます。5 秒分がたまる前にも約 1 秒ごとに端末内の途中データを更新します。強制終了後に残った途中データはサーバーで終話を確認してから回収します。最終データが届かない場合は欠落扱いとなり、直近の未保存分や端末の一時保存が使えない場合の復元は保証できません。10 分経過した分は次の照合時に破棄します。録音オフでは保存も送信もしません。

ブラウザーの一時保存とアップロードには Opus を使います。サーバーでは [AI 通話](recording-and-runtime.md) も同じ形式で保存し、両区間で再生処理を共用します。電話回線や AI 接続の形式は変わりません。再生要求と Azure Speech への送信時にサーバーが必要な断片を順に復号し、左が発信者、右が担当者の 16 kHz ステレオ WAV として配信します。WAV は永続保存しません。再生位置の変更には HTTP Range を使います。旧版の未送信 PCM と保存済み PCM も復元できます。WebCodecs の Opus エンコードが使えない場合は録音不可を表示して通話を継続し、欠落として記録します。

各断片は単独で復号できます。HTTP ヘッダー `X-Phone-Recording: opus-v1` で形式を識別します。本文は片側の有効サンプル数（リトルエンディアンの 32 ビット整数）、発信者、担当者の順です。各チャンネルは 20 ms ごとの 40 バイトの生 Opus パケットで、末尾は 20 ms 単位にゼロ埋めし、エンコーダーの遅延分を含む 1 パケットを追加します。復号後は先頭 104 サンプルを除いて有効長に切り詰めます。5 秒で 20,084 バイトです。`.opusbin` はアプリ内形式のため、再生には復元済み WAV を使用してください。更新時は先にサーバーを更新し、その後ブラウザーを再読み込みします。

## 導入試験

[Twilio Voice SDK](https://www.twilio.com/docs/voice/sdks/javascript) と [NTT CPaaS WebRTC](https://www.nttcpaas.com/tutorials/webrtc-1on1) の利用条件、WSS と TURN の疎通を確認します。専用番号で通常転送、同時応答、無応答、手動介入、ミュート、機器変更、担当者の終話、タブ強制終了、発信者切断を確認します。録音の左右、末尾、取得不可の表示、欠落、文字起こしと保存期限も確認します。移行時は旧版の通話がなくなってから全台を更新し、旧中継アプリとその秘密値を撤去します。
