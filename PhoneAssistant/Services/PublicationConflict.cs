namespace PhoneAssistant.Services;

/// <summary>
/// 編集を始めた後に別の公開が完了し、そのまま保存すると新しい変更を上書きしてしまうことを管理画面に伝えます。
/// </summary>
public sealed class PublicationConflict : Exception;
