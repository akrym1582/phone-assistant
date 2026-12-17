using System.Diagnostics;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace PhoneAssistant.Services;

/// <summary>入力ファイル単位で失敗を隔離し、終了コードをまとめます。</summary>
/// <param name="Paths">実行順の入力。</param>
/// <param name="Report">指定された場合だけ書き出す結果の保存先。</param>
internal sealed record ConversationScenario(string[] Paths, string? Report)
{
    /// <summary>アプリの通常起動には干渉しません。</summary>
    /// <param name="args">起動引数。</param>
    /// <returns>会話テスト指定がある場合は実行対象。</returns>
    internal static ConversationScenario? Load(string[] args)
    {
        var path = Option("--scenario");
        var report = Option("--report");
        if (path == null)
        {
            return report == null ? null : throw new InvalidDataException("--scenario が必要です。");
        }

        string[] files = Directory.Exists(path)
            ? Directory.EnumerateFiles(path).Where(p => Path.GetExtension(p).ToLowerInvariant() is ".yaml" or ".yml").Order(StringComparer.Ordinal).ToArray()
            : [path];
        if (files.Length == 0)
        {
            throw new InvalidDataException("YAML ファイルがありません。");
        }

        return new(files, report);

        string? Option(string option)
        {
            string? result = null;
            for (int i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (arg != option && !arg.StartsWith(option + "=", StringComparison.Ordinal))
                {
                    continue;
                }

                var value = arg == option ? args.ElementAtOrDefault(i + 1) : arg[(option.Length + 1)..];
                if (result != null || string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"{option} にパスを一つ指定してください。");
                }

                result = value;
            }

            return result;
        }
    }

    /// <summary>壊れた入力や一部の接続障害でも、残りのシナリオを続行します。</summary>
    /// <param name="run">新しいセッションで会話し、結果を評価する処理。</param>
    /// <param name="ct">アプリ全体の停止。</param>
    /// <returns>全ファイルが成功した場合のみ真。</returns>
    internal async Task<bool> Execute(Func<ScenarioSession, CancellationToken, Task> run, CancellationToken ct)
    {
        var results = new List<ScenarioResult>();
        foreach (var path in Paths)
        {
            ct.ThrowIfCancellationRequested();
            var result = new ScenarioResult(Path.GetFileName(path));
            var start = Stopwatch.GetTimestamp();
            ScenarioSession? session = null;
            try
            {
                using var input = File.OpenText(path);
                var script = new DeserializerBuilder().WithDuplicateKeyChecking()
                    .WithNamingConvention(CamelCaseNamingConvention.Instance).Build().Deserialize<ScenarioScript>(input);
                if (script == null || script.Steps is not { Length: > 0 } || script.Steps.Any(s => string.IsNullOrWhiteSpace(s?.Say)) ||
                    script.Language is not ("ja-JP" or "en-US" or "zh-CN" or "ko-KR") || script.Expect?.MinimumQualityScore is < 0 or > 100)
                {
                    throw new InvalidDataException("steps の各 say、language、minimumQualityScore を確認してください。");
                }

                result.Name = script.Name ?? result.File;
                session = new(script, result);
                await run(session, ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                result.Failures.Add($"{session?.Position ?? "読み込み"} {e.Message}");
            }

            result.Seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
            results.Add(result);
            Console.WriteLine($"{result.File} {(result.Passed ? "成功" : "失敗")} {string.Join(" / ", result.Failures)}");
        }

        if (Report != null)
        {
            ScenarioResult.Write(Report, results);
        }

        Console.WriteLine($"成功 {results.Count(r => r.Passed)}/{results.Count}");
        return results.All(r => r.Passed);
    }
}
