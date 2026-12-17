# YAML による AI 会話テスト

```powershell
PhoneAssistant.exe --scenario scenario.yaml
PhoneAssistant.exe --scenario ./scenarios --report ./results
```

作業ディレクトリを基準に UTF-8 のファイルまたはディレクトリを指定します。ディレクトリ直下の .yaml と .yml をファイル名順に一度ずつ実行します。Azure OpenAI または公開済みの Azure OpenAI Live の接続が必要です。音声機器とキー操作は不要です。Live の挨拶後、委任が完了し AI の発話と文字起こしが 1.5 秒途切れたら次の発言を送ります。長い間を終話と誤判定する可能性があります。発言は session.instructions.append で疑似的に再現するため、音声認識は評価できません。応答ごとに 60 秒でタイムアウトします。

[単体サンプル](../scenario.yaml) と [一括サンプル](../scenarios) を参照してください。発言は steps の各要素の say に書きます。language は ja-JP（既定）、en-US、zh-CN、ko-KR から指定します。caller.phone は模擬発信者番号、caller.forwardedFrom は転送元です。有効な個人設定が一致しない場合は公開済みの「転送元が不明な場合」の設定を使います。この設定がなく、転送元を明示した場合は既定で模擬報告を行いません。シナリオ内の指定が優先され、実際のメールは送信しません。リスクは通常どおり会話内容から判定します。settings は allowQa、allowTransfer、notify をテスト内で指定できます。

expect の省略時は会話が完了すれば成功します。forbiddenFunctions と requiredFunctions は実行した関数名、transferred は模擬転送の成否を検証します。callbackRequired、caseCreated、notified、highRisk、minimumQualityScore、requiredTopics の判定には Responses API も使用します。案件は折り返し・約束・高リスクを対象にメモリ上で判定し、通知は notify による模擬報告を検証します。実際の外線発信、メール送信、業務データの登録は行いません。AI 判定は実行ごとに変動するため根拠も確認してください。

YAML の `settings.allowTransfer` と `expect.transferred` はテスト内の模擬転送に使います。`Phone__NttCpaasTransferEnabled` が有効でも Calls API への発信は行いません。回線制御の動作は [NTT CPaaS の模擬テスト](ci-tests.md#ntt-cpaas-の模擬テスト) で確認できます。

全件成功時は終了コード 0、入力不備・実行エラー・評価不合格があれば 1 です。失敗後も次のファイルを実行します。--report を指定すると指定先の results.json、index.html、junit.xml を上書きします。ログとレポートには会話内容が含まれるため、架空のデータでテストし、保管先を制限してください。
