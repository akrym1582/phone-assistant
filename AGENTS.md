# リポジトリの作業ガイド

- 開発環境は .NET 10 SDK と Node.js 24 です。本体は `PhoneAssistant/`、テストは `PhoneAssistant.Tests/`、管理画面は `PhoneAssistant/ClientApp/`、Azure の定義は `infra/` にあります。
- ビルド、受電、録音、管理画面の開発手順は [phone-assistant-development](.agents/skills/phone-assistant-development/SKILL.md) を参照してください。利用者と運用担当者向けの手順は [README.md](README.md) にまとめます。
- C# の変更では、本体とテストの XML ドキュメント生成を維持してください。説明には、その情報が必要な理由、入力の決め方、欠落時の動作などを日本語で書きます。継承メンバーに同じ契約を一から書き直す必要がない場合は `<inheritdoc/>` を使います。
- StyleCop で許可される除外は `SA1101`、`SA1200`、`SA1309`、`SA1629`、`SA1633` の5件です。管理画面の ESLint では React・Hooks を含め、警告が残る場合は購読の解放、安定したキーなど、指摘された動作を修正してください。
- API の型が変わった場合は `dotnet build` の後に `npm run generate` を実行してください。生成した OpenAPI と API クライアントはコミット対象外です。
- 外部サービスの資格情報と実通話のデータはリポジトリに入れないでください。普段のテストでは模擬接続を使い、実番号を使う検証は運用担当者とテスト対象を確認して実施します。
