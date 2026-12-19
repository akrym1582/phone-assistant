# 電話アシスタント仕様書

Twilio または NTT CPaaS の電話番号で受電し、GPT-Live が日本語で応対します。AI は公開済みのナレッジを検索し、両回線で担当部署への転送が必要な場合は発信者に確認します。社内の利用者は管理画面で進行中の通話と受電履歴を確認でき、編集権限がある担当者は次の着信に適用する応対設定を公開できます。

| 仕様                                                 | 内容                                                                         |
| ---------------------------------------------------- | ---------------------------------------------------------------------------- |
| [Twilio と NTT CPaaS の違い](line-comparison.md) | 回線選択、音声形式、割り込み、転送、録音、復旧の比較 |
| [ストレージ一覧](recording-and-runtime.md#ストレージ一覧) | Cosmos DB の文書種別、Blob のパス、Table・Queue の使用状況、権限と保存期限 |
| [受電・音声中継・転送](telephony.md)                 | 電話の受付条件、WebSocket、割り込み、転送条件、不通時の復帰                  |
| [Twilio の音声接続を復旧する](twilio-recovery.md) | 再接続の条件、署名付き通知、転送中の保護、障害調査 |
| [NTT CPaaS の音声接続を復旧する](ntt-recovery.md) | 実回線での成立確認、複数台の構成、復旧期限と障害調査 |
| [NTT CPaaS の電話転送を運用する](ntt-transfer.md) | 既定値と更新時の注意、実回線の試験、転送結果の見方、障害対応と停止 |
| [コールセンター](center.md) | 案件・顧客、通知、分析、多言語、有人介入の設定 |
| [会話シナリオ](scenarios.md) | YAML による会話の一括テストと模擬転送 |
| [管理画面・設定・管理 API](administration.md)        | Entra ID の権限、設定項目と公開、ナレッジ検索、ライブ監視                    |
| [ブラウザー受電](web-operator.md)                     | 部署の担当者、受電待機、Web 音声、文字起こし、試験導入 |
| [録音・通話履歴・実行環境](recording-and-runtime.md) | 録音の範囲、欠落と再生確認、復元と保存期限、Azure の構成                     |
| [管理画面のスクリーンショット](admin-screens.md)     | ライブ監視、受電履歴、通話詳細、部署、設定の画面例と、ローカルで確認した動作 |
| [模擬環境・再撮影手順](admin-demo-runbook.md)        | エミュレーターの起動と、模擬データを使った撮影・検証の手順                   |
| [CI とストレージ結合テスト](ci-tests.md)             | push と手動実行、エミュレーターを使う結合テストの実行手順                    |

サインインや設定公開の操作手順、環境構築・デプロイ手順は [プロジェクトの README](../README.md) を参照してください。

## システム構成

```mermaid
flowchart LR
    Caller["発信者"] <-->|電話| Twilio["Twilio"]
    Caller <-->|電話| Ntt["NTT CPaaS"]
    Twilio <-->|"Webhook / WebSocket"| App["ASP.NET Core"]
    Ntt <-->|"Webhook / Calls API / WebSocket"| App
    App <-->|"音声イベント / 委任"| Live["Azure OpenAI Live"]
    Twilio -->|確認済みの転送| Department["担当部署"]
    Ntt <-->|"了承後に会議へ追加"| Department
    Admin["社内の管理画面"] <-->|"管理 API / SSE"| App
    Admin -->|サインイン| Entra["Microsoft Entra ID"]
    App -->|通話報告| Graph["Microsoft Graph sendMail"]
    App --> Cosmos["Cosmos DB"]
    App --> Blob["非公開 Blob Storage"]
    Vault["Key Vault"] -->|資格情報の参照| App
```

| 用語     | 意味                                                                                                                              |
| -------- | --------------------------------------------------------------------------------------------------------------------------------- |
| CallSid  | Twilio が元の着信に付ける識別子。部署へ転送したり AI に復帰したりしても、管理画面では同じ受電履歴を使います。                     |
| 公開版   | 発信者への案内、部署、ナレッジ、営業時間、録音条件をまとめた設定。通話中は着信時点の版を使います。                                |
| 通話 ID | NTT CPaaS の履歴では元の通話 ID に `NT` を付けて保存します。 |
| 録音区間 | 音声を記録する区間。NTT CPaaS の電話転送で AI に戻った場合は、同じ音声接続でも新しい区間を開始します。Azure OpenAI Live だけが切断した場合は、その録音区間の中で AI セッションが切り替わります。 |

## 検証の範囲

CI は生成 API クライアントを除く React ソースと C# の行・分岐カバレッジを記録します。リポジトリの自動テストでは、模擬接続を使って PCMU 音声の一致、Azure OpenAI Live の再接続、話中・無応答からの復帰、録音復元、設定公開の競合、管理 API の認可を確認しています。Cosmos の競合応答と Blob の HTTP 応答は模擬し、本番で使用するアダプターの再試行、保存、取得、期限削除を検証します。実番号での応答、Entra ID の実テナントへの接続、Azure 上での復元、同時通話時の遅延と安定性は導入先での確認項目です。 [テストコード](../PhoneAssistant.Tests)

## ソースコードの配置

- [Repositories/Models](../PhoneAssistant/Repositories/Models) は Cosmos DB とローカル保存で共用する通話履歴・公開設定・監査・保存期限のモデルと、Cosmos DB の文書形式をまとめています。
- [Models](../PhoneAssistant/Models) は API 表示用の集計・通知、音声チャンクとフレーム、起動設定と応対指示に分かれています。
- [Services](../PhoneAssistant/Services) は通話処理、通信事業者、AI、音声変換、録音、ブラウザー受電、コンソール会話、管理、設定、通信の役割別に分かれています。

## 転送と応対品質の改善

- [転送計測と検証](transfer-monitoring.md)
- [ブラウザー受電と引き継ぎ](web-operator.md)
- [分散受電の内部音声中継](operator-relay.md)
- [ナレッジ改善候補の審査](knowledge-proposals.md)
