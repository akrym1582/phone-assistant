using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <summary>開発サーバーの起動にシェルや npm の起動スクリプトが不要なことを確認します。</summary>
public sealed class ViteTests
{
    /// <summary>パス中の空白や記号が引数を分割せず、最初の URL が中継先になります。</summary>
    /// <param name="urls">ホストに設定された URL 一覧。</param>
    /// <param name="expected">Vite に渡す中継先。</param>
    [Theory]
    [InlineData(null, "http://localhost:5080")]
    [InlineData("https://localhost:7001;http://localhost:5001", "https://localhost:7001")]
    public void DirectLaunch(string? urls, string expected)
    {
        var directory = Path.Combine(Path.GetTempPath(), "電話 & Test", "ClientApp");
        var info = Vite.CreateStartInfo(directory, urls);
        Assert.Equal("node", info.FileName);
        Assert.False(info.UseShellExecute);
        Assert.Equal(directory, info.WorkingDirectory);
        Assert.Equal([Path.Combine(directory, "node_modules", "vite", "bin", "vite.js"), "--host", "0.0.0.0"], info.ArgumentList);
        Assert.Equal(expected, info.Environment["PHONE_BACKEND"]);
    }
}
