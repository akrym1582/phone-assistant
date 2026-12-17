namespace PhoneAssistant.Services;

/// <summary>外部サービスに接続できなくても応答できる録音済みの案内です。</summary>
internal static class FallbackAudio
{
    /// <summary>音声中継に直接送れる形式の固定音声を読み出します。</summary>
    /// <param name="locale">選択された言語。未対応なら日本語に戻します。</param>
    /// <returns>8 kHz モノラル μ-law のフレーム列。</returns>
    internal static byte[] Get(string locale)
    {
        var assembly = typeof(FallbackAudio).Assembly;
        using var stream = assembly.GetManifestResourceStream($"fallback.{locale}") ?? assembly.GetManifestResourceStream("fallback.ja-JP")!;
        var samples = new byte[stream.Length];
        stream.ReadExactly(samples);
        return samples;
    }
}
