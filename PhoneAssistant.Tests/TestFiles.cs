using PhoneAssistant.Repositories;

namespace PhoneAssistant.Tests;

/// <summary>
/// 実際の開発データへ触れずに録音や履歴を確認できる、一時ディレクトリ付きのテスト用ストアです。
/// </summary>
internal sealed class TestFiles : IDisposable
{
    private int disposed;

    /// <summary>
    /// Gets the temporary directory for this test.
    /// </summary>
    /// <remarks>
    /// このテスト専用の一時ディレクトリを取得します。
    /// </remarks>
    public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("phone-test-");

    /// <summary>
    /// Gets the repository isolated to this test.
    /// </summary>
    /// <remarks>
    /// このテストの一時ディレクトリだけを使うファイルストアを取得します。
    /// </remarks>
    public DiskRepository Repository => new(new TestEnvironment { ContentRootPath = Root.FullName });

    /// <summary>
    /// テストが作った音声や履歴を一時ディレクトリごと片付けます。ホストとテスト側の両方から終了されても一度だけ実行します。
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            Root.Delete(recursive: true);
        }
    }

    private sealed class TestEnvironment : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = string.Empty;

        public string EnvironmentName { get; set; } = string.Empty;

        public string ContentRootPath { get; set; } = string.Empty;

        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;

        public string WebRootPath { get; set; } = string.Empty;

        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = null!;
    }
}
