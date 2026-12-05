using System.Diagnostics;

namespace PhoneAssistant.Services;

/// <summary>
/// 開発環境で ASP.NET Core と一緒に管理画面の開発サーバーを起動します。公開先ではビルドした画面を配信するため、このサービスは登録しません。
/// </summary>
/// <param name="environment">管理画面のソースがある作業ディレクトリを知るためのホスト情報。</param>
/// <param name="config">開発サーバーの API プロキシ先を決める設定。</param>
/// <param name="log">開発依存関係の不足を伝えるログ。</param>
public sealed class Vite(IWebHostEnvironment environment, IConfiguration config, ILogger<Vite> log) : IHostedService, IDisposable
{
    private Process? process;

    /// <summary>
    /// ASP.NET Core の開始に合わせて Vite を起動し、API を同じアプリに中継できるよう設定します。
    /// </summary>
    /// <param name="cancellationToken">ホストの起動を中止するためのトークン。</param>
    /// <returns>開発サーバーの起動指示が終わるまでのタスク。</returns>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var workingDirectory = Path.Combine(environment.ContentRootPath, "ClientApp");
        if (!Directory.Exists(Path.Combine(workingDirectory, "node_modules")))
        {
            log.LogWarning("Run npm ci and npm run generate in ClientApp to enable Vite.");
            return Task.CompletedTask;
        }

        var info = new ProcessStartInfo(OperatingSystem.IsWindows() ? "npm.cmd" : "npm", "run dev")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
        };
        info.Environment["PHONE_BACKEND"] = config["urls"]?.Split(';')[0] ?? "http://localhost:5080";
        process = Process.Start(info);
        return Task.CompletedTask;
    }

    /// <summary>
    /// ホストが止まった後に開発用のポートが残らないよう、起動時に作った Vite のプロセスを終了します。
    /// </summary>
    /// <param name="cancellationToken">ホストの終了待ちを中止するためのトークン。</param>
    /// <returns>開発サーバーへの終了処理が終わるまでのタスク。</returns>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (process is { HasExited: false })
        {
            process.Kill(entireProcessTree: true);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// 開発サーバーのプロセスを監視するために取得したハンドルを解放します。
    /// </summary>
    public void Dispose() => process?.Dispose();
}
