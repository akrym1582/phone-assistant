using System.Security.Claims;
using Microsoft.AspNetCore.SignalR;
using PhoneAssistant.Models;
using PhoneAssistant.Repositories;

namespace PhoneAssistant.Services;

/// <summary>
/// 部署内の待機者に着信を通知し、同じ転送に複数人が応答した場合も担当者を一人に確定します。
/// </summary>
/// <param name="hub">待機中のブラウザーへ通知する接続先。</param>
/// <param name="settings">現在の登録状況を照合する公開設定。</param>
/// <param name="records">共有する受電権の保存先。</param>
/// <param name="options">受電を共有する場合の明示設定。</param>
/// <param name="phone">Twilio の回線設定。</param>
/// <param name="ntt">NTT の回線設定。</param>
/// <param name="log">失敗した処理の種類だけを記録します。</param>
public sealed partial class OperatorDesk(
    IHubContext<OperatorHub> hub, SettingsService settings, IRecords records, PhoneOptions options, Telephony phone, NttCpaas ntt, ILogger<OperatorDesk> log) : BackgroundService
{
    private readonly object gate = new();
    private readonly Dictionary<string, string> waiting = [];
    private readonly Dictionary<string, Offer> offers = [];
    private readonly Dictionary<string, Func<Offer, bool>> relays = [];

    /// <summary>Gets a value indicating whether WebRTC 受電を有効にします。</summary>
    internal bool Enabled => !options.OperatorDrain && (phone.Configured
        ? options.TwilioWebReady : ntt.Browser && ntt.Enabled);

    /// <summary>
    /// サインイン名が変わっても同じ担当者として扱えるよう、テナントと利用者の固定 ID を取得します。
    /// </summary>
    /// <param name="principal">既存のサインインから得た利用者の情報。</param>
    /// <returns>登録に利用する固定 ID。必要な情報がなければ空。</returns>
    internal static string? Identity(ClaimsPrincipal? principal)
    {
        var tenant = principal?.FindFirstValue("tid") ?? principal?.FindFirstValue("http://schemas.microsoft.com/identity/claims/tenantid");
        var user = principal?.FindFirstValue("oid") ?? principal?.FindFirstValue("http://schemas.microsoft.com/identity/claims/objectidentifier");
        return Guid.TryParse(tenant, out var tid) && Guid.TryParse(user, out var oid) ? $"{tid}/{oid}" : null;
    }

    /// <summary>
    /// 開いている画面単位で待機を登録します。部署がなければ通知対象に入りません。
    /// </summary>
    /// <param name="connection">待機または応答を行う SignalR 接続の識別子。</param>
    /// <param name="user">サインイン済みの担当者の登録用 ID。</param>
    /// <param name="enabled">画面で待機を開始する場合は真。</param>
    /// <param name="departments">管理者が現時点で登録している担当部署の一覧。</param>
    /// <returns>この画面で通知を受けられる部署の一覧。</returns>
    internal string[] Wait(string connection, string user, bool enabled, string[] departments)
    {
        lock (gate)
        {
            if (!enabled || departments.Length == 0)
            {
                waiting.Remove(connection);
                waitingEpochs.Remove(connection);
                return [];
            }

            waiting[connection] = user;
            if (Enabled)
            {
                // 同じ通知接続でも待機を再登録した画面は一覧を失っている可能性がある。
                waitingEpochs[connection] = ++nextWaitingEpoch;
            }

            return departments;
        }
    }

    /// <summary>
    /// 通知接続が消えた画面を、次の呼び出し先から外します。
    /// </summary>
    /// <param name="connection">待機または応答を行う SignalR 接続の識別子。</param>
    internal void Leave(string connection)
    {
        lock (gate)
        {
            waiting.Remove(connection);
            waitingEpochs.Remove(connection);
        }

        Changed();
    }

    /// <summary>公開設定を変更せず、有効な部署の受電担当者にローカルのテスト管理者を加えます。</summary>
    /// <param name="department">照合する部署。未登録・無効な部署には担当者を割り当てません。</param>
    /// <returns>受電や引き継ぎを許可する担当者の登録用 ID。</returns>
    internal string[] Members(Department? department)
    {
        if (department is not { Enabled: true })
        {
            return [];
        }

        var members = department.Operators ?? [];
        return options.TestOperatorId is { } id && !members.Contains(id, StringComparer.OrdinalIgnoreCase)
            ? [.. members, id] : members;
    }

    /// <summary>
    /// 現在公開されている部署登録を照合し、公開後の登録解除を受話にも反映します。
    /// </summary>
    /// <param name="user">サインイン済みの担当者の登録用 ID。</param>
    /// <param name="ct">通話または画面の処理が終了したときに中止するトークン。</param>
    /// <returns>所属する有効な Web 受電部署の一覧。</returns>
    internal async Task<string[]> Departments(string user, CancellationToken ct) =>
        [.. (await settings.Current(ct)).Settings.Departments
            .Where(d => d.WebReception && Members(d).Contains(user, StringComparer.OrdinalIgnoreCase))
            .Select(d => d.Id)];

    /// <summary>
    /// 対象部署の待機者を着信にひも付け、期限内に応答できる画面へ通知します。
    /// </summary>
    /// <param name="id">通話にひも付いた転送試行の識別子。</param>
    /// <param name="department">転送先として確定した部署の識別子。</param>
    /// <param name="label">着信通知に表示する部署名。</param>
    /// <param name="purpose">転送前に確認した発信者の用件。</param>
    /// <param name="expires">通知の応答を受け付ける期限。</param>
    /// <param name="ct">通話または画面の処理が終了したときに中止するトークン。</param>
    /// <param name="call">共有受電権を一意にする着信の履歴キー。</param>
    /// <returns>通知した転送試行。待機者がいなければ空。</returns>
    internal async Task<Offer?> Invite(string id, string department, string label, string purpose, DateTimeOffset expires, CancellationToken ct, string? call = null)
    {
        if (!Enabled || call == null || !options.WebEnabled(call))
        {
            return null;
        }

        var publication = await settings.Current(ct);
        var members = Members(publication.Settings.Departments.SingleOrDefault(d => d.Id == department && d.WebReception));
        var offer = new Offer(id, department, expires);
        return await InviteShared(call, offer, members, label, purpose, ct);
    }

    /// <summary>期限切れや辞退の予約を解放します。</summary>
    /// <param name="offer">通知と音声を終了する転送試行。</param>
    /// <returns>受付を終了し、通知を取り下げるまでのタスク。</returns>
    internal async Task Finish(Offer offer)
    {
        lock (gate)
        {
            offers.Remove(offer.Id);
        }

        if (offer.Call != null)
        {
            using var release = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await Release(offer.Call, offer.Id, release.Token);
            }
            catch (Exception error)
            {
                log.LogWarning("Operator claim will expire {Error}", error.GetType().Name);
            }
        }
    }

    /// <summary>生存中の中継に手動の受話要求を結びつけます。</summary>
    /// <param name="call">通話識別子。</param>
    /// <param name="start">受話要求を予約します。中継終了時は空にします。</param>
    /// <param name="expected">登録を解除する場合は旧接続が新しい担当を解除しないように照合します。</param>
    /// <param name="generation">電話側の所有世代。旧接続へ転送しないため照合します。</param>
    internal void Register(string call, Func<Offer, bool>? start, Func<Offer, bool>? expected = null, string? generation = null)
    {
        lock (gate)
        {
            if (start is null)
            {
                if (expected == null || relays.GetValueOrDefault(call) == expected)
                {
                    relays.Remove(call);
                    generations.Remove(call);
                }
            }
            else
            {
                relays[call] = start;
                generations[call] = generation;
            }
        }

        Changed();
    }

    /// <summary>SDK の登録完了まで保持する受電要求。</summary>
    /// <param name="id">試行 ID。</param>
    /// <param name="department">部署 ID。</param>
    /// <param name="expires">応答期限。</param>
    internal sealed class Offer(string id, string department, DateTimeOffset expires)
    {
        /// <summary>Gets the attempt ID. 応答を転送試行に結び付けます。</summary>
        internal string Id { get; } = id;

        /// <summary>Gets the department. 最新の所属を照合する部署です。</summary>
        internal string Department { get; } = department;

        /// <summary>Gets the expiration. 過ぎた受電要求を拒否する期限です。</summary>
        internal DateTimeOffset Expires { get; } = expires;

        /// <summary>Gets or sets the operator. 応答を確保した担当者です。</summary>
        internal string? User { get; set; }

        /// <summary>Gets or sets the parent call. 転送元の履歴を識別します。</summary>
        internal string? Call { get; set; }

        /// <summary>Gets the one-time ticket. 手動介入を開始した本人に限り渡します。</summary>
        internal string? Ticket { get; init; }

        /// <summary>Gets the SDK registration signal. 着信可能になった宛先を通知します。</summary>
        internal TaskCompletionSource<string> Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
