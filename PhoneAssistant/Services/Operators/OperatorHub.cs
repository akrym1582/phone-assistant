using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace PhoneAssistant.Services;

/// <summary>
/// 既存の管理画面のサインインを使い、待機と受話操作をブラウザーの接続にひも付けます。
/// </summary>
/// <param name="desk">部署と着信の受付状態を照合するサービス。</param>
[Authorize(Policy = "View")]
public sealed class OperatorHub(OperatorDesk desk) : Hub
{
    /// <summary>
    /// 部署設定へ登録するために、サインイン中の利用者の固定 ID を返します。
    /// </summary>
    /// <returns>登録用 ID と、この利用者が現在担当する部署の識別子。</returns>
    public async Task<object> Profile()
    {
        var id = RequireIdentity();
        return new { id, enabled = desk.Enabled, departments = await desk.Departments(id, Context.ConnectionAborted) };
    }

    /// <summary>
    /// 画面の準備状況を待機状態へ反映します。登録がない場合は通知対象に加えません。
    /// </summary>
    /// <param name="enabled">マイクと再生の確認を終え、着信を受ける場合は真。</param>
    /// <returns>待機対象として認められた部署の識別子。</returns>
    public async Task<string[]> SetWaiting(bool enabled)
    {
        var user = RequireIdentity();
        return await desk.SetWaiting(Context.ConnectionId, user, enabled, await desk.Departments(user, Context.ConnectionAborted), Context.ConnectionAborted);
    }

    /// <summary>
    /// 呼び出された着信への受話を試みます。先に別の人が受けている場合は接続権を発行しません。
    /// </summary>
    /// <param name="id">画面に通知された転送試行の識別子。</param>
    /// <returns>勝ち取った呼び出しの音声チケット。受付済みか無効の場合は空。</returns>
    public async Task<string?> Accept(string id)
    {
        var user = RequireIdentity();
        var ticket = await desk.Claim(id, Context.ConnectionId, user, await desk.Departments(user, Context.ConnectionAborted), Context.ConnectionAborted);
        if (ticket != null)
        {
            TransferMetrics.Mark("web.accept", "browser", "web");
        }

        return ticket;
    }

    /// <inheritdoc/>
    public override Task OnDisconnectedAsync(Exception? exception)
    {
        desk.Leave(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    private string RequireIdentity() => OperatorDesk.Identity(Context.User) ?? throw new HubException("担当者の登録用 ID を取得できません。");
}
