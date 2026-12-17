using System.Net;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace PhoneAssistant.Services;

/// <summary>機械判定と担当者確認に共用する一回のシナリオ結果。</summary>
/// <param name="file">同名シナリオを区別するファイル名。</param>
internal sealed class ScenarioResult(string file)
{
    /// <summary>Gets the input file. ファイル名のみを記録します。</summary>
    public string File { get; } = file;

    /// <summary>Gets or sets the name. 台本の表示名。</summary>
    public string Name { get; set; } = file;

    /// <summary>Gets or sets the duration. 評価を含む秒数。</summary>
    public double Seconds { get; set; }

    /// <summary>Gets the violations. 満たせなかった条件。</summary>
    public List<string> Failures { get; } = [];

    /// <summary>Gets a value indicating whether all checks passed. 実行エラーも失敗として扱います。</summary>
    public bool Passed => Failures.Count == 0;

    /// <summary>Gets the tools. 実際の関数呼び出し順。</summary>
    public List<string> Functions { get; } = [];

    /// <summary>Gets or sets a value indicating whether the simulated transfer succeeded. 模擬接続の結果。</summary>
    public bool Transferred { get; set; }

    /// <summary>Gets or sets the transcript. 会話の確認用。</summary>
    public string Transcript { get; set; } = string.Empty;

    /// <summary>Gets or sets the grade. 期待値が指定されたときの評価。</summary>
    public string Evaluation { get; set; } = string.Empty;

    /// <summary>HTML と XML にテストデータを埋め込むときは文字列としてエスケープします。</summary>
    /// <param name="directory">出力フォルダー。</param>
    /// <param name="results">失敗した入力も含む全件。</param>
    internal static void Write(string directory, List<ScenarioResult> results)
    {
        Directory.CreateDirectory(directory);
        System.IO.File.WriteAllText(Path.Combine(directory, "results.json"), JsonSerializer.Serialize(results, JsonSerializerOptions.Web));
        var suite = new XElement("testsuite", new XAttribute("name", "Live"), new XAttribute("tests", results.Count), new XAttribute("failures", results.Count(r => !r.Passed)));
        var html = new System.Text.StringBuilder("<!doctype html><meta charset=utf-8><title>会話テスト結果</title><style>body{max-width:65em;margin:auto;font-family:sans-serif}pre{white-space:pre-wrap}</style><h1>会話テスト結果</h1>");
        foreach (var result in results)
        {
            var problems = string.Join(Environment.NewLine, result.Failures);
            var details = $"{string.Join(", ", result.Functions)}\n{result.Evaluation}\n{result.Transcript}";
            var item = new XElement("testcase", new XAttribute("name", Safe(result.Name)), new XAttribute("classname", Safe(result.File)), new XAttribute("time", result.Seconds));
            if (!result.Passed)
            {
                item.Add(new XElement("failure", Safe(problems)));
            }

            item.Add(new XElement("system-out", Safe(details)));
            suite.Add(item);
            html.Append($"<h2>{(result.Passed ? "成功" : "失敗")} {WebUtility.HtmlEncode(result.Name)} ({result.Seconds:F1}s)</h2><pre>{WebUtility.HtmlEncode(problems + Environment.NewLine + details)}</pre>");
        }

        suite.Save(Path.Combine(directory, "junit.xml"));
        System.IO.File.WriteAllText(Path.Combine(directory, "index.html"), html.ToString());

        static string Safe(string text) => new(text.Where(c => XmlConvert.IsXmlChar(c) || char.IsSurrogate(c)).ToArray());
    }
}
