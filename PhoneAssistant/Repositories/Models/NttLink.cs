namespace PhoneAssistant.Models;

/// <summary>元の着信を維持しながら制御する音声接続です。</summary>
/// <param name="Conference">会議の生の識別子。</param>
/// <param name="Media">AI の WebSocket 通話の生の識別子。</param>
/// <param name="Generation">再接続時に古い音声接続を拒否する試行 ID。</param>
public sealed record NttLink(string Conference, string Media, string Generation = "");
