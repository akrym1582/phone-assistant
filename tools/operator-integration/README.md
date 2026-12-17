# 分散受電のローカル結合試験

Linux で .NET 10 SDK、Bash、OpenSSL、GNU coreutils を利用します。リポジトリのルートで次を実行します。

```bash
bash tools/operator-integration/run.sh
```

CI の「Test distributed operator reception over loopback WSS」と同じ試験です。実行ごとに専用の鍵と自己署名証明書を作り、ループバックの空きポートで中継機とアプリ側の二つの Kestrel プロセスを起動します。証明書は試験プロセスの `SSL_CERT_FILE` で信頼し、システムの証明書ストアは変更しません。作業ディレクトリは試験終了時に破棄します。

1. 中継で旧世代の接続を拒否し、現行世代同士の通信が継続することを確認します。
2. 電話側 A と別プロセス B に SignalR で待機登録し、A から招待します。二人が同時に承諾しても一人だけがチケットを取得できます。
3. どちらが応答しても音声の接続先は B に固定します。他部署、応答に負けた人、チケット再利用を拒否することを確認します。
4. 双方向の合成音声と字幕を照合します。ブラウザーの通信を意図的に切るため、この段階で中継の切断警告が出ます。別の人の再接続を拒否し、同じ担当者が新しいチケットで再接続した後の双方向音声と終話を確認します。

担当者の認証情報と発話は合成データです。テスト用のファイルロックで共有ストアの条件付き更新を再現します。この構成は実際の Cosmos DB、App Service、外線の接続や遅延の合格判定には使えません。

## 音声フレームの比較

通常の競合・再接続試験とは別に、次の2回を同じホストで実行します。

```bash
OPERATOR_AUDIO_PROBE=local bash tools/operator-integration/run.sh
OPERATOR_AUDIO_PROBE=relay bash tools/operator-integration/run.sh
```

local は電話とブラウザーを A に、relay は電話を A、ブラウザーを B に接続します。各方向の合成音声を20ms単位で100フレーム流し、送信から受信までを同じ試験プロセスの単調時計で測ります。caller は発信者から担当者、mic は担当者から発信者への方向です。実機のマイク・スピーカーや通信事業者の遅延は含みません。[測定例](../../docs/transfer-monitoring.md)と比較してください。
