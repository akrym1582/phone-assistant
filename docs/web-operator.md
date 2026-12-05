# ブラウザー受電

部署の編集者は、既存のサインインを使う担当者の登録用 ID を部署設定に追加し、Web 受電を有効にします。担当者は受電画面を開いて「受電待機中」にチェックを入れます。再読み込み後は再度チェックします。対象部署で待機中の担当者のうち、最初に応答した人だけが通話できます。

SignalR は着信通知に使い、双方向音声は専用 WebSocket を使います。同じ Twilio 通話を維持し、発信者に呼出音と AI の待機案内を流します。20 秒でつながらない場合や担当者側が切断された場合は AI に戻ります。録音が有効な通話は担当者区間も別に復元できます。導入前に社内端末で音声を検証します。

## 文字起こし

Azure AI Speech を使う場合は、App Service のマネージド ID に対象の Speech リソースの `Cognitive Services User` を付与し、`Phone__OperatorSpeechEndpoint=https://<resource>.cognitiveservices.azure.com/` を設定します。復元された担当者区間を終話後に日本語で文字起こしし、発信者と担当者の発話を区別します。未設定の場合は録音だけを保存します。

## 試験導入

App Service を1インスタンスとし、はじめは1部署で Web 受電を有効にします。社内の Edge または Chrome と Twilio の実番号で10分間の双方向通話を行い、持続的な音切れがないことと、片方向の遅延の95パーセンタイルが500 ms以下であることを確認します。問題が出た場合は部署の Web 受電を外し、電話番号への転送に戻せます。

[Azure AI Speech の高速文字起こしとチャネル指定](https://learn.microsoft.com/azure/ai-services/speech-service/fast-transcription-create)
