# Twilio の音声接続を復旧する

`Phone__TwilioRecoveryEnabled` は既定で `true` です。[Bicep](../infra/main.bicep) では `twilioRecoveryEnabled` で変更できます。無効にすると新規着信の TwiML に復旧用の Redirect を付けません。Live 単独の再接続と通常の部署不通時の復帰は引き続き動作します。

## 回線と状態ごとの動作

| 状況 | 動作 |
| --- | --- |
| Azure OpenAI Live だけが切断 | 電話側のストリームを維持して AI を再接続します。 |
| 音声 WebSocket が終了し、Twilio が元の通話を継続 | 署名付きの `POST /twilio/recover?attempt=…` で次の接続を発行します。同一の CallSid に新しい録音区間を追加し、部分録音と切断を記録します。 |
| アプリ停止後、別のインスタンスに通知が到着 | 共有ストレージから着信と世代を照合し、新しい接続を受けた一台だけが応対します。 |
| 部署呼び出し中、部署・ブラウザー担当者の応答中 | AI を再参加させません。部署への電話が不通なら既存の dial-result で新しい接続を発行します。部署への自動再発信は行いません。 |
| 復旧要求が続く | 30秒以内に最大2回再接続します。上限に達した後も次の継続要求が届いた場合、再入電を案内して終了します。30秒以上安定した接続では次の切断を別の障害として扱います。 |
| 親通話の終了 | ステータス通知で履歴を確定します。通知を失った場合は所有期限後に Calls API で状態を照会します。自動で折り返すことはありません。 |

再開時は着信時の公開設定・個人別の許可、保存済みの直近12発話と転送結果を引き継ぎ、初回挨拶や録音案内を繰り返さないよう AI に指示します。保存前の音声や発話は失われることがあります。

## 事前設定と確認手順

1. [README の Twilio 設定](../README.md) に従って着信先と終了通知先を登録します。リバースプロキシは `/twilio/media` の WebSocket と `/twilio/recover` の POST を通し、署名ヘッダー、公開 URL、クエリを保持してください。復旧 URL は TwiML が生成します。
2. 複数台では全台で同じ公開 URL、Twilio 設定、Cosmos DB、Blob Storage を使います。ローカルの App_Data は単一プロセスでの検証用です。ブラウザー受電と手動介入を複数台で使う場合は、[分散受電と内部中継](operator-relay.md)も構成してください。
3. 検証番号で Live 単独の切断、WebSocket の切断、プロセス強制停止、デプロイ、スケールインを別々に試します。同じ着信のまま双方向音声が再開し、録音が区間ごとに分かれることを確認します。転送の呼び出し中、応答直後、不通時にも二重発信や AI の混入がないことを確認してください。
4. [Twilio の仕様](https://www.twilio.com/docs/voice/twiml/stream) ではサーバーが WebSocket を閉じた後に後続の TwiML が実行されます。通信断や全台停止時にも Twilio が後続の Redirect を実行してアプリへ到達できるかは実回線での確認が必要です。通話が終了した場合や継続要求が届かない場合は音声を再開できません。

## 障害の調査

[復旧処理](../PhoneAssistant/Services/Telephony/TwilioRecovery.cs) は初回と部署不通後の接続に案内時間を含めて2分、復旧時には最長15秒の使い捨て署名を使います。担当権は `twiliolease` に保存し、5秒ごとに更新します。所有期限は15秒、監視周期は3秒です。[NTT CPaaS](ntt-recovery.md) と所有期限の管理、会話復元の処理を共用しています。

- `twilio_recovering` は復旧または終話通知を待っています。`twilio_alert` は担当期限が切れ、親通話の終了を確認できない状態です。ログの `Twilio recovery requires investigation` から CallSid と世代を調べ、Twilio の通話ログと Webhook の配信結果を照合してください。継続要求を確認できない間は回線の強制更新や切断を行いません。
- `Twilio bidirectional audio` は復旧時の切断検出から最初の双方向フレームまでの時間です。.NET Meter `PhoneAssistant.Twilio` の `twilio.lease.ru` と `twilio.lease.conflicts` で担当権の消費 RU と競合を確認できます。
- 二重応答、誤切断、有人応対への AI 混入があれば、全台で `Phone__TwilioRecoveryEnabled=false` を指定し、新規の自動復旧を停止します。調査資料には署名、認証情報、電話番号、会話内容を含めないでください。
