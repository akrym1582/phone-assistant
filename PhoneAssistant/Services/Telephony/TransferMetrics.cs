using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace PhoneAssistant.Services;

/// <summary>固定の区間名と低カーディナリティの属性だけを計測し、音声や委任内容は保持しません。</summary>
internal static class TransferMetrics
{
    private const string Name = "PhoneAssistant.Transfer";
    private static readonly ActivitySource Source = new(Name);
    private static readonly Meter Meter = new(Name);
    private static readonly ConcurrentDictionary<string, Histogram<double>> Durations = new();
    private static readonly ConcurrentDictionary<string, Counter<long>> Counts = new();

    /// <summary>Gets or sets a value indicating whether restricted traces include call and attempt IDs.</summary>
    internal static bool IncludeIds { get; set; }

    /// <summary>制限付きのトレースだけに履歴の照合キーを付与します。</summary>
    /// <param name="name">固定の区間名。</param>
    /// <param name="call">履歴キー。</param>
    /// <param name="attempt">転送試行 ID。</param>
    /// <returns>収集を有効化した場合の区間。</returns>
    internal static Activity? Trace(string name, string call, string? attempt = null)
    {
        var activity = Source.StartActivity(name);
        if (IncludeIds && activity?.IsAllDataRequested == true)
        {
            activity.SetTag("call.id", call);
            activity.SetTag("transfer.id", attempt);
        }

        return activity;
    }

    /// <summary>待ちの境界と欠落の件数を記録します。</summary>
    /// <param name="stage">固定の出来事名。</param>
    /// <param name="line">回線。</param>
    /// <param name="route">転送経路。</param>
    /// <param name="result">固定の結果区分。</param>
    internal static void Mark(string stage, string line = "ntt", string route = "phone", string result = "ok")
    {
        using var activity = Source.StartActivity(stage);
        activity?.SetTag("result", result);
        Counts.GetOrAdd(stage, static key => Meter.CreateCounter<long>("transfer." + key)).Add(1, Tags(line, route, result));
    }

    /// <summary>単調時計の差から待ち時間を記録します。</summary>
    /// <param name="stage">固定の区間名。</param>
    /// <param name="start">単調時計の開始値。</param>
    /// <param name="line">回線。</param>
    /// <param name="route">転送経路。</param>
    /// <param name="result">固定の結果区分。</param>
    internal static void Elapsed(string stage, long start, string line = "ntt", string route = "phone", string result = "ok") =>
        Durations.GetOrAdd(stage, static key => Meter.CreateHistogram<double>("transfer." + key + ".duration", "ms"))
            .Record(Stopwatch.GetElapsedTime(start).TotalMilliseconds, Tags(line, route, result));

    /// <summary>操作の実行と待ち時間を同じ区間に記録します。</summary>
    /// <typeparam name="T">操作結果。</typeparam>
    /// <param name="stage">固定の区間名。</param>
    /// <param name="work">一度だけ実行する操作。</param>
    /// <param name="line">回線。</param>
    /// <param name="route">転送経路。</param>
    /// <returns>操作の結果を変更せずに返します。</returns>
    internal static async Task<T> Measure<T>(string stage, Func<Task<T>> work, string line = "ntt", string route = "phone")
    {
        using var span = Source.StartActivity(stage);
        var start = Stopwatch.GetTimestamp();
        var result = "ok";
        try
        {
            return await work();
        }
        catch (Exception error)
        {
            result = error is OperationCanceledException ? "cancelled" : "error";
            span?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
        finally
        {
            Elapsed(stage, start, line, route, result);
        }
    }

    private static TagList Tags(string line, string route, string result) =>
        new() { { "line", line }, { "route", route }, { "result", result } };
}
