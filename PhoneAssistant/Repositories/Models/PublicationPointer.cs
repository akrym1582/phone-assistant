namespace PhoneAssistant.Models;

/// <summary>新しい着信が参照する公開版を、保存済みの過去の版と区別します。</summary>
/// <param name="PublicationId">現在有効な設定文書の識別子。</param>
internal sealed record PublicationPointer(string PublicationId);
