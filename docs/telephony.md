# 受電・音声中継・転送

[仕様書の目次](README.md)

## Twilio の着信から AI 応答まで

1. Twilio から着信通知を受け、公開 URL を使ってリクエスト署名を検証します。設定されたアカウントと受電番号に一致した着信だけを受け付けます。
2. 元の着信の CallSid で履歴を作成し、着信時点の設定版、ナレッジ版、録音の有無と保存日数を記録します。着信通知が再送された場合は既存の履歴を使います。
3. 初回公開前は「現在お電話に応答できません。」と読み上げて終了します。公開済みで営業時間外の場合は設定された時間外案内を流して終了します。
4. 受付可能な場合は、録音が有効なら設定済みの着信案内を、無効なら AI が応答する旨を日本語で読み上げ、TwiML の `<Connect><Stream>` で双方向の Media Streams を開始します。接続開始時は署名に加え、Twilio のアカウントと CallSid にひも付けた照合トークンを確認します。検証に失敗した着信や音声接続では AI セッションを開始しません。
5. アプリが着信時の版を指定して Foundry に接続し、`session.started` で実際の音声形式を確認します。初回の挨拶は公開した YAML の `greeting` を使います。

| メソッドとパス                              | 用途                                                                      |
| ------------------------------------------- | ------------------------------------------------------------------------- |
| `POST /twilio/incoming`                     | 着信を受け付ける Webhook                                                  |
| `GET /twilio/media`                         | 署名付き WebSocket への切り替え                                           |
| `POST /twilio/dial-status?call=…&attempt=…` | 部署側の応答を受け取るコールバック                                        |
| `POST /twilio/dial-result?attempt=…`        | 転送試行の終了結果を受け取り、AI への復帰または終了を指示するコールバック |
| `POST /twilio/status`                       | 元の通話の終了通知                                                        |

着信と通話ステータスの Webhook は Twilio に登録します。音声ストリームと転送試行のコールバック先は、アプリが都度 TwiML に設定します。 [Twilio 連携コード](../PhoneAssistant/Controllers/TwilioController.cs) · [Media Streams の公式イベント仕様](https://www.twilio.com/docs/voice/media-streams/websocket-messages)

## GPT-Live と音声中継

- Azure OpenAI v1 の直接接続では、基底 URL のスキームを wss に変更し、`live/sessions` を追加します。最初の `session.start` でモデル、個人別の指示と許可された関数、Responses 委任、PCMU 8 kHz、`store=false` を指定し、`session.started` を待ちます。挨拶は `session.input` の developer メッセージで指示するため、文言や発話開始はモデルに依存します。

### Foundry プロジェクト経由

- Foundry の GPT-Live Voice Agent のプレビューを使用します。エージェントの定義は `kind: voice`、`sub_protocol: live`、`model_type: self_deployed` で、入出力の音声形式は `audio/pcmu`・8 kHz です。
- WebSocket は、プロジェクト URL 配下の `/agents/{agent}/endpoint/protocols/voice/live/sessions` に接続します。クエリに `api-version=v1`、`agent_version_override={version}`、`store=false` を付けます。トークンのスコープは `https://ai.azure.com/.default`、プレビューのヘッダーは `Foundry-Features: VoiceAgents=V1Preview` です。
- 通常経路では Twilio の `media.payload` を Foundry の `session.input_audio.append.audio` へ、Foundry の `session.output_audio.delta.delta` を Twilio の `media.payload` へ、Base64 のまま渡します。形式が異なる経路には μ-law、A-law、PCM16 の変換を使用し、対応外の形式は接続時に検出します。
- 発信者の音声は 20 ミリ秒の時間枠で送ります。フレームが途切れた時間枠には μ-law の無音を送り、録音には欠落として印を付けます。発信者の音声レベルから発話を検出したとき、AI 音声の再生確認が残っていれば Twilio に `clear` を送ります。クリア済みの `mark` が後から返っても「再生確認済み」にはしません。
- Foundry 側だけが切断した場合は、発信者側の接続と録音を続けながら再接続します。再接続後の AI セッションは同じ着信履歴に追加します。通常終了時は `session.close` を送り、最大4秒待って `session.closed` の最終使用量を取得します。Foundry の1セッションの上限は30分で、アプリは29分45秒を目安に終了処理を始めます。

[音声中継コード](../PhoneAssistant/Services/Calls/CallRelay.cs) · [Foundry Voice Agent の公式仕様](https://learn.microsoft.com/en-us/azure/foundry/reference/voice-agent-websocket-api-reference)

## 転送の判断と結果

| Responses の関数       | 動作                                                                                                                           |
| ---------------------- | ------------------------------------------------------------------------------------------------------------------------------ |
| `search_knowledge`     | 着信時に固定したナレッジから回答候補を検索します。                                                                             |
| `record_knowledge_use` | 検索で返した候補のうち、AI が回答に採用した ID を履歴へ記録します。                                                            |
| `list_departments`     | 有効な部署の名前、業務説明、問い合わせ例を返します。AI は説明を用件と照合し、判断が難しい場合は追加で質問します。              |
| `request_transfer`     | 発信者が部署名を確認し、別の委任で照会済みの部署を指定した場合に転送します。アプリは公開版の部署 ID から電話番号を解決します。 |

アプリは `response.output_item.done` で受け取った関数呼び出しを、その委任の `response.completed` が届くまで保留します。失敗、未完了、キャンセルで終わった委任は破棄します。実行結果は `response.item.create` の `function_call_output` として返し、`response.create` で続行します。

転送前に CallSid、委任 ID、関数呼び出し ID、転送試行 ID を履歴に保存し、同じ要求や進行中の転送があれば重ねて発信しません。電話番号への転送先は Twilio の `<Dial>` で20秒間呼び出します。ブラウザーへの転送では、同じ着信を維持して対象部署の待機者に通知します。 [ブラウザー受電](web-operator.md)部署が応答したら接続時刻を記録し、その後は転送結果と終了時刻を残します。話中、無応答、失敗、キャンセルのコールバックで元の電話がつながっている場合は、案内を流して AI に復帰し、直前の用件と転送結果を引き継ぎます。通話更新の結果が不明な場合は `uncertain` として保存し、コールバックで結果を確定します。 [転送と委任の実装](../PhoneAssistant/Services/Calls/CallTools.cs) · [Twilio の Dial 仕様](https://www.twilio.com/docs/voice/twiml/dial)

## NTT CPaaS での受電

導入時の設定項目と Webhook の登録手順は README を参照してください。 [NTT CPaaS の設定](../README.md#ntt-cpaas-で受電する場合)

Twilio の設定がそろえば Twilio を優先し、そうでなければ NTT CPaaS の設定一式で受電します。どちらも不足する場合も管理画面は起動できます。
NTT の通知は Basic 認証と着信先を照合し、`CALL_RECEIVED` で応答、`CALL_ESTABLISHED` で案内し、`SAY_FINISHED` で案内の完了を確認します。公開版があり営業時間内なら AI へ接続し、それ以外は切断します。通知の再送で同じ操作を重複させません。
WebSocket は通話別の照合値と 8 kHz L16 を確認し、公開版、録音、中継処理を共用します。認証失敗時は AI に接続しません。
認証済みの `CALL_RECEIVED` の `properties.forwardedFrom[].number` を正規化します。転送履歴のうち有効な個人設定と一致する番号が一つならその人を選びます。一致しない番号が一つだけなら番号だけ記録します。複数の登録者に一致する場合、空、不正な場合は本人を特定せず、高リスクとして処理します。発信者と受電番号は転送元の代用にしません。

NTT では部署転送を候補に出さず、再生確認と送信済み音声の取り消しは行いません。

## コンソールでの AI 会話テスト

TwilioAuthToken と NttCpaasApiKey が両方空なら受電を停止します。対話端末で Enter を押すと既定のマイクとスピーカーで公開版に接続し、もう一度 Enter を押すと切断します。未公開の場合は端末で初期設定の公開を確認します。音声デバイスや Foundry に接続できない場合は端末に理由を表示し、再試行を受け付けます。ナレッジ検索は利用できます。転送、録音、履歴保存、報告は行いません。

## 受電制限と休業日

着信時の公開版で発信元を判定します。拒否番号または空でない許可リストの対象外（非通知を含む）は応答前に拒否し、履歴に blocked を記録します。国内番号と国際形式を照合し、両リストへの重複登録は公開時に拒否します。
休業日は営業時間のタイムゾーンで開始日から終了日までの終日とし、通常の営業時間より優先します。専用の案内が空なら時間外の案内を使います。

## コンソールでの会話テスト

対話端末での会話テストに限り、時刻付きで接続状況、双方の文字起こし、委任の状態、関数の呼び出し ID・引数・結果・処理時間を表示します。同じ話者の文字起こしは順に追記し、話者の交代や会話終了時に改行します。音声フレームと認証ヘッダーは表示しません。通常の受電ログにはこの出力を追加しません。

対話端末での起動時はキー入力を待たずに会話テストを開始します。Azure OpenAI 直接接続では未公開時に組み込みの指示とナレッジを使い、設定を保存しません。Foundry の初回公開には Y で確認します。終了・接続失敗後は Enter で再試行できます。

テスト開始を電話の接続として扱い、公開済みの挨拶を AI から先に話すようにします。第一声までは最大 3 秒、マイクの代わりに 20 ms ごとの無音を送信します。Azure OpenAI 直接接続で 2 秒間 AI の音声も文字起こしもなければ、一度だけ挨拶を促します。Foundry は公開済みのテンプレートを使用します。

Windows の会話テストは NAudio.WinMM で既定の録音・再生デバイスを開きます。SDL2 は Windows では不要です。Linux と macOS は SDL2 を使います。いずれも 16 kHz・16 ビット・モノラル PCM を 20 ms 単位で読み、会話終了時にデバイスを解放します。

## YAML 会話テスト

`--scenario <ファイル>` では、電話キーの有無にかかわらず、1 ファイルを 1 回の模擬通話として実行します。Live に無音を送り、挨拶と各応答で音声または文字起こしを確認後、委任が終わり発話が 1.5 秒間途切れたら次に進みます。発信者の発言は JSON 文字列として引用し、`session.instructions.append` で応答を促します。マイク入力や音声認識は検証できません。長い間がある応答では途中で次の発言に進む場合があります。各応答は 60 秒でタイムアウトします。
