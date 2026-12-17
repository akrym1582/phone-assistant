# 多言語の電話応対

業務設定で多言語を有効にし、日本語以外に受け付ける言語を選択します。会話の最初は日本語で案内し、以降は発信者の希望を優先します。英語、標準中国語、韓国語が選択可能です。言語を特定できないときは希望を確認します。AI への指示で切り替えるため、精度はモデルと音声環境に依存します。モデルに渡すナレッジ検索語は日本語とし、社内の要約も日本語です。

担当者のリアルタイム字幕と録音後の文字起こしには Azure Speech の言語候補を渡します。短い発話や固有名詞だけの場合は識別が正しくないことがあります。文字起こし原文を保存します。

## 障害時の固定音声

Resources のファイルはモノラル 8 kHz μ-law のヘッダーなし音声です。アプリに埋め込んで配信します。発信者の直近の文字起こしの文字種を手掛かりに選び、判定できない場合や対象外の場合は日本語に戻ります。音声は音量を調整し 20 ms のフレーム境界まで無音で埋めています。導入前に対象回線で音量や発音を確認してください。

- 日本語「申し訳ございません。ただいま電話に出ることができません。お手数ですが、しばらくしてからおかけ直しください。」Open JTalk の [NITech Japanese ATR503 M001](https://open-jtalk.sourceforge.net/) で合成。音響モデルは Nagoya Institute of Technology, Department of Computer Science (2003–2012) および Tokyo Institute of Technology, Interdisciplinary Graduate School of Science and Engineering (2003–2008) による [CC BY 3.0](https://creativecommons.org/licenses/by/3.0/)。
- 英語「We are sorry. We cannot take your call right now. Please call back later.」Flite SLT で合成。
- 中国語「很抱歉，现在无法接听您的电话。请稍后再拨。」eSpeak NG で合成。
- 韓国語「죄송합니다. 지금은 전화를 받을 수 없습니다. 잠시 후에 다시 전화해 주세요.」eSpeak NG で合成。
