# 受電・音声中継・転送

[Twilio と NTT CPaaS の違い](line-comparison.md) · [仕様書の目次](README.md)

## Twilio の着信から AI 応答まで

1. Twilio から着信通知を受け、公開 URL を使ってリクエスト署名を検証します。設定されたアカウントと受電番号に一致した着信だけを受け付けます。
2. 元の着信の CallSid で履歴を作成し、着信時点の設定版、ナレッジ版、録音の有無と保存日数を記録します。着信通知が再送された場合は既存の履歴を使います。
3. 初回公開前は「現在お電話に応答できません。」と読み上げて終了します。公開済みで営業時間外の場合は設定された時間外案内を流して終了します。
4. 受付可能な場合は、録音が有効なら設定済みの着信案内を、無効なら AI が応答する旨を日本語で読み上げ、TwiML の `<Connect><Stream>` で双方向の Media Streams を開始します。接続開始時は署名に加え、Twilio のアカウントと CallSid にひも付けた照合トークンを確認します。検証に失敗した着信や音声接続では AI セッションを開始しません。
5. アプリが着信時の版を指定して Azure OpenAI Live に接続し、`session.started` で実際の音声形式を確認します。初回の挨拶は公開した YAML の `greeting` を使います。

| メソッドとパス                              | 用途                                                                      |
| ------------------------------------------- | ------------------------------------------------------------------------- |
| `POST /twilio/incoming`                     | 着信を受け付ける Webhook                                                  |
| `GET /twilio/media`                         | 署名付き WebSocket への切り替え                                           |
| `POST /twilio/recover?attempt=…` | [同じ着信の音声接続を再開する](twilio-recovery.md)ための署名付き通知 |
| `POST /twilio/dial-status?call=…&attempt=…` | 部署側の応答を受け取るコールバック                                        |
| `POST /twilio/dial-result?attempt=…`        | 転送試行の終了結果を受け取り、AI への復帰または終了を指示するコールバック |
| `POST /twilio/status`                       | 元の通話の終了通知                                                        |

着信と通話ステータスの Webhook は Twilio に登録します。音声ストリームと転送試行のコールバック先は、アプリが都度 TwiML に設定します。 [Twilio 連携コード](../PhoneAssistant/Controllers/TwilioController.cs) · [Media Streams の公式イベント仕様](https://www.twilio.com/docs/voice/media-streams/websocket-messages)

## GPT-Live と音声中継

- Azure OpenAI v1 の直接接続では、基底 URL のスキームを wss に変更し、`live/sessions` を追加します。最初の `session.start` でモデル、個人別の指示と許可された関数、Responses 委任、PCMU 8 kHz、`store=false` を指定し、`session.started` を待ちます。挨拶は `session.input` の developer メッセージで指示するため、文言や発話開始はモデルに依存します。

### Live 音声中継

- 通常経路では Twilio の `media.payload` を Azure OpenAI Live の `session.input_audio.append.audio` へ、Azure OpenAI Live の `session.output_audio.delta.delta` を Twilio の `media.payload` へ、Base64 のまま渡します。形式が異なる経路には μ-law、A-law、PCM16 の変換を使用し、対応外の形式は接続時に検出します。
- 発信者の音声は 20 ミリ秒の時間枠で送ります。フレームが途切れた時間枠には μ-law の無音を送り、録音には欠落として印を付けます。両回線とも発信者の音量を理由に新しい AI 音声の送信を止めません。発信者の音声レベルから発話を検出したとき、AI 音声の再生確認が残っていれば Twilio に `clear` を送ります。クリア済みの `mark` が後から返っても「再生確認済み」にはしません。
- Azure OpenAI Live 側だけが切断した場合は、発信者側の接続と録音を続けながら再接続します。再接続後の AI セッションは同じ着信履歴に追加します。通常終了時は `session.close` を送り、最大4秒待って `session.closed` の最終使用量を取得します。Azure OpenAI Live の1セッションの上限は30分で、アプリは29分45秒を目安に終了処理を始めます。

[音声中継コード](../PhoneAssistant/Services/Calls/CallRelay.cs) · [Live API の公式仕様](https://developers.openai.com/api/docs/guides/live/)

## 転送の判断と結果

| Responses の関数       | 動作                                                                                                                           |
| ---------------------- | ------------------------------------------------------------------------------------------------------------------------------ |
| `search_knowledge`     | 着信時に固定したナレッジから回答候補を検索します。                                                                             |
| `record_knowledge_use` | 検索で返した候補のうち、AI が回答に採用した ID を履歴へ記録します。                                                            |
| `list_departments`     | 回線と個人別の許可条件を満たす部署の名前、業務説明、問い合わせ例を返します。AI は説明を用件と照合し、判断が難しい場合は追加で質問します。              |
| `request_transfer`     | 発信者が部署名を確認し、別の委任で照会済みの部署を指定した場合に転送します。アプリは公開版の部署 ID から電話番号を解決します。 |

アプリは `response.output_item.done` で受け取った関数呼び出しを、その委任の `response.completed` が届くまで保留します。失敗、未完了、キャンセルで終わった委任は破棄します。実行結果は `response.item.create` の `function_call_output` として返し、`response.create` で続行します。

転送前に元の着信の履歴キー、委任 ID、関数呼び出し ID、転送試行 ID を履歴に保存し、同じ要求や進行中の転送があれば重ねて発信しません。

Twilio で受電したときは転送先を `<Dial>` で20秒間呼び出します。Twilio と NTT CPaaS のブラウザーへの転送では、同じ着信を維持して対象部署の待機者に通知します。 [ブラウザー受電](web-operator.md)

部署が応答したら接続時刻を記録し、その後は転送結果と終了時刻を残します。話中、無応答、失敗、キャンセルのコールバックで元の電話がつながっている場合は、案内を流して AI に復帰し、直前の用件と転送結果を引き継ぎます。通話更新の結果が不明な場合は `uncertain` として保存し、コールバックで結果を確定します。 [転送と委任の実装](../PhoneAssistant/Services/Calls/CallTools.cs) · [Twilio の Dial 仕様](https://www.twilio.com/docs/voice/twiml/dial)

### 転送と音声復旧で共有する処理

[CallProviders](../PhoneAssistant/Services/Telephony/CallProviders.cs) が着信履歴の ID から回線を選びます。形式が一致しない場合は転送や切断を行いません。転送予約の直前に [TransferPolicy](../PhoneAssistant/Services/Telephony/TransferPolicy.cs) が終話済みの通話、旧接続、同じ関数呼び出し、進行中や結果不明の転送を除外します。AI による転送の同意確認と、手動介入の権限確認は各操作の入口で行います。

| 共通インターフェース | Twilio | NTT CPaaS |
| --- | --- | --- |
| [ITransferProvider](../PhoneAssistant/Services/Telephony/ITransferProvider.cs) | [TwilioTransferProvider](../PhoneAssistant/Services/Telephony/TwilioTransferProvider.cs) が電話への Dial を実行 | [NttTransferProvider](../PhoneAssistant/Services/Telephony/NttTransferProvider.cs) が契約・自局番号・公開版を確認し、音声停止後の会議発信を予約 |
| [IRecoveryProvider](../PhoneAssistant/Services/Telephony/IRecoveryProvider.cs) | [TwilioRecovery](../PhoneAssistant/Services/Telephony/TwilioRecovery.cs) が親通話を定期照会し、署名付きの継続要求で再接続 | [NttRecovery](../PhoneAssistant/Services/Telephony/NttRecovery.cs) が定期監視と終了通知で会議の再参加条件を照合 |

[MediaRecoveryWorker](../PhoneAssistant/Services/Telephony/MediaRecoveryWorker.cs) は回線ごとに独立して動作します。期限切れの接続は最大8件ずつ並列に照合し、1件の障害が他の通話の照合を中断しないようにします。

Twilio と NTT CPaaS は [MediaRecovery](../PhoneAssistant/Services/Telephony/MediaRecovery.cs) で転送不成立時の案内、音声区間の終了処理、切断履歴と再接続の上限を共有します。転送先が応答しなかった場合は用件を引き継ぎ、自動で再発信しません。再転送には部署の再照会と発信者の明示的な同意が必要です。

音声の再接続は復旧期限までに最大2回です。接続用の認証情報は最長15秒間有効で、復旧期限を超えません。すでに終了時刻がある録音区間は、再処理しても変更しません。

両回線の音声接続は [MediaLeaseStore](../PhoneAssistant/Services/Telephony/MediaLeaseStore.cs) で担当権を管理します。担当権は15秒間有効で、5秒ごとに更新します。保存時に別のプロセスによる更新や期限切れを検出した場合は音声処理を停止します。転送先の呼び出し時間や再接続を試みる期限は、この担当権の有効期間とは別に判定します。

NTT CPaaS の部署転送と音声復旧では、[NttLegStore](../PhoneAssistant/Services/Telephony/NttLegStore.cs) で子通話の通知と API 応答を照合します。通知が先に届いた場合も応答時刻と終話結果を保持し、別の親通話や試行への紐付けを拒否します。復帰後に古い切断を反映しないよう、転送試行の状態を保存直前に確認します。

NTT CPaaS の転送と復旧では[同じ回線照会処理](../PhoneAssistant/Services/Telephony/NttCpaas.Conference.cs)を使います。接続中と確認するのは `ESTABLISHED` の場合だけです。終話状態と HTTP 404 は切断済みと扱い、遷移中や照会エラーでは確定を保留します。会議参加者の照合は NTT CPaaS、TwiML の制御は Twilio で個別に行います。

## NTT CPaaS での受電

導入時の設定項目と Webhook の登録手順は README を参照してください。 [NTT CPaaS の設定](../README.md#ntt-cpaas-で受電する場合)

Twilio の設定がそろえば Twilio を優先し、そうでなければ NTT CPaaS の設定一式で受電します。どちらも不足する場合も管理画面は起動できます。
NTT の通知は Basic 認証と着信先を照合し、`CALL_RECEIVED` で応答、`CALL_ESTABLISHED` で案内し、`SAY_FINISHED` で案内の完了を確認します。公開版があり営業時間内なら AI へ接続し、それ以外は切断します。通知の再送で同じ操作を重複させません。
WebSocket は通話別の照合値と 8 kHz L16 を確認し、公開版、録音、中継処理を共用します。認証失敗時は AI に接続しません。
認証済みの `CALL_RECEIVED` の `properties.forwardedFrom[].number` を正規化します。転送履歴のうち有効な個人設定と一致する番号が一つならその人を選びます。一致しない番号が一つだけなら番号だけ記録します。複数の登録者に一致する場合、空、不正な場合は転送元不明として扱い、リスクは通常どおり会話内容から判定します。発信者と受電番号は転送元の代用にしません。

### NTT CPaaS の部署転送

`Phone__NttCpaasTransferEnabled` の既定値は `true` です。新規発信を止める場合は明示的に `false` を指定します。発信には契約番号 `Phone__NttCpaasNumber` を使用します。AI に電話番号は渡さず、着信時に公開されていた部署の番号をサーバーで解決します。自局、無効な部署、WebRTC がオンのブラウザー受電部署は対象外です。転送元が特定された場合は本人の設定、それ以外は「転送元が不明な場合」の設定で部署転送が許可されている必要があります。部署照会とは別に発信者の了承を得てから一度だけ発信します。

| 状況 | 回線と履歴の動作 |
| --- | --- |
| 呼び出し | 着信 A と AI 音声 B を接続した会議で B の送受話を停止し、部署 C を追加します。呼出期限は20秒です。発信 API の受付だけでは成功にしません。 |
| 部署応答 | B だけを切り、A と C の通話を維持します。留守番電話も応答として扱われます。呼び出し中と部署との会話は AI・録音・文字起こしの対象外です。接続後に一方が切ると残る側を終了します。 |
| 話中・拒否・無応答・発信失敗 | 部署側の終話と A の継続を確認してから B を復帰させます。部署名と用件を引き継ぎ、伝言など利用可能な方法を一度だけ案内します。再発信には新しい部署照会と了承が必要です。 |
| 発信者が切断 | AI は復帰しません。遅れて判明した C を含め、残る通話を個別に終了します。 |
| 結果不明 | 発信要求を再送せず、試行 ID と会議参加者・個別通話・通知を照合します。接続状態が不明な間は録音と AI を再開しません。 |

[Calls API 定義](https://docs.nttcpaas.com/openapi_voice.json) の `POST /calls/1/calls/{A}/connect` で得た会議 ID と B を保存します。B の `muted` と `deaf` は `PATCH /calls/1/conferences/{conferenceId}/call/{B}` で同時に切り替えます。C は `POST /calls/1/conferences/{conferenceId}/call` で発信し、`connectOnEarlyMedia` は無効にします。会議全体の終話操作は使いません。通知の到着順に依存しないよう子通話ごとに照合し、未照合の通知は5分間保留します。復帰時に B が切れていれば、[音声接続の自動復旧](ntt-recovery.md) が有効な場合だけ既存会議への再追加を試みます。復帰できない場合は A が単独であることを確認し、可能なら再入電を案内して終了します。

#### 通知と状態の照合

元の着信 A の履歴キーは `NT` と A の通話 ID を連結した値です。Calls API には接頭辞を加えず、会議 ID、B、試行ごとの C を区別して送ります。認証した子通話の終了通知だけで元の着信を終了することはありません。

- 発信の前に試行を保存し、C の `callRequest.customData.transferId` に試行 ID を入れます。発信応答が失われたら、通知または `GET /calls/1/conferences/{conferenceId}` の参加者と `GET /calls/1/calls/{callId}` の情報から同じ試行を探します。
- 期限に達しても結果が不明なら C を照会します。呼び出しが続いていれば C だけをキャンセルし、終話を確認します。応答と競合した場合は接続の有無を優先します。個別の切断には `POST /calls/1/calls/{callId}/hangup` を使用します。
- [転送処理](../PhoneAssistant/Services/Telephony/NttTransfers.cs) と [バックグラウンド処理](../PhoneAssistant/Services/Telephony/NttTransferWorker.cs) が履歴上の試行を照合します。アプリ再起動後も保存済みの処理を再開しますが、切断された音声接続や未保存の音声を完全に復元できる保証はありません。

#### 検証番号での確認と停止

[実回線での確認項目、結果不明時の調査と停止手順](ntt-transfer.md) を参照してください。検証前に外線発信を防ぐには、対象環境のアプリ設定に `Phone__NttCpaasTransferEnabled=false` を指定します。

## コンソールでの AI 会話テスト

TwilioAuthToken と NttCpaasApiKey が両方空なら受電を停止します。対話端末では起動時に既定のマイクとスピーカーで応対を開始し、Enter を押すと切断します。未公開の場合は組み込み設定を使います。音声デバイスや Azure OpenAI Live に接続できない場合は端末に理由を表示し、再試行を受け付けます。ナレッジ検索は利用できます。転送、録音、履歴保存、報告は行いません。

## 受電制限と休業日

着信時の公開版で発信元を判定します。拒否番号または空でない許可リストの対象外（非通知を含む）は応答前に拒否し、履歴に blocked を記録します。国内番号と国際形式を照合し、両リストへの重複登録は公開時に拒否します。
休業日は営業時間のタイムゾーンで開始日から終了日までの終日とし、通常の営業時間より優先します。専用の案内が空なら時間外の案内を使います。

## コンソールでの会話テスト

対話端末での会話テストに限り、時刻付きで接続状況、双方の文字起こし、委任の状態、関数の呼び出し ID・引数・結果・処理時間を表示します。同じ話者の文字起こしは順に追記し、話者の交代や会話終了時に改行します。音声フレームと認証ヘッダーは表示しません。通常の受電ログにはこの出力を追加しません。

対話端末での起動時はキー入力を待たずに会話テストを開始します。Azure OpenAI 直接接続では未公開時に組み込みの指示とナレッジを使い、設定を保存しません。終了・接続失敗後は Enter で再試行できます。

テスト開始を電話の接続として扱い、公開済みの挨拶を AI から先に話すようにします。第一声までは最大 3 秒、マイクの代わりに 20 ms ごとの無音を送信します。Azure OpenAI 直接接続で 2 秒間 AI の音声も文字起こしもなければ、一度だけ挨拶を促します。

Windows の会話テストは NAudio.WinMM で既定の録音・再生デバイスを開きます。SDL2 は Windows では不要です。Linux と macOS は SDL2 を使います。いずれも 16 kHz・16 ビット・モノラル PCM を 20 ms 単位で読み、会話終了時にデバイスを解放します。

## YAML 会話テスト

[シナリオの入力形式、実行方法、判定条件](scenarios.md)を参照してください。
