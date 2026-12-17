namespace PhoneAssistant.Models;

/// <summary>
/// 設定と検索資料の確定版です。着信時に識別子を保持することで、管理者が設定を更新しても一つの通話の中で方針が変わりません。
/// </summary>
/// <param name="Id">通話に保存する設定版の識別子。</param>
/// <param name="KnowledgeVersion">内容が変わったときにだけ更新する検索資料の版。</param>
/// <param name="AgentVersion">接続時に固定する音声エージェントの版。</param>
/// <param name="Settings">この版で有効な管理設定。</param>
/// <param name="Knowledge">公開時の検証を通った検索資料。</param>
public sealed record Publication(string Id, string KnowledgeVersion, string AgentVersion, SettingsInput Settings, Knowledge[] Knowledge)
{
    /// <summary>Gets the prompt revision used to publish the agents.</summary>
    /// <remarks>氏名展開に対応する前のエージェントは、次の設定公開時に作り直します。</remarks>
    public int PromptRevision { get; init; }

    /// <summary>Gets the Versions value.</summary>
    /// <remarks>正規化した番号ごとの音声エージェント版。</remarks>
    public Dictionary<string, string> Versions { get; init; } = [];

    /// <summary>
    /// Gets the built-in settings available before the first publication.
    /// </summary>
    /// <remarks>
    /// 公開版がまだ存在しないときに管理画面へ表示する初期値を取得します。実際に受電を開始するには 応対設定の版を作る初回公開が必要です。
    /// </remarks>
    public static Publication Initial { get; } = new(
        "initial",
        "initial",
        string.Empty,
        new(
        Seed("prompts.yaml"),
        Seed("knowledge.csv"),
        [],
        "AIが応答します。応答区間を録音します。",
        new([0, 1, 2, 3, 4, 5, 6], new(0, 0), new(0, 0), "Asia/Tokyo"),
        "ただいま営業時間外です。",
        true,
        30,
        1),
        []);

    /// <summary>Gets the reviewed proposal versions. 公開の前後を着信時の版で識別します。</summary>
    [System.Text.Json.Serialization.JsonInclude]
    internal Dictionary<string, int> ProposalVersions { get; init; } = [];

    private static string Seed(string path)
    {
        using var reader = new StreamReader(typeof(Publication).Assembly.GetManifestResourceStream("PhoneAssistant." + path)!);
        return reader.ReadToEnd();
    }
}
