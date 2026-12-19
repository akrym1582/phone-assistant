using System.Security.Claims;
using System.Threading.Channels;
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
/// <param name="log">失敗した処理の種類だけを記録します。</param>
/// <param name="relay">別プロセスとの音声接続。</param>
/// <param name="signals">制御用の即時通知。</param>
public sealed partial class OperatorDesk(
    IHubContext<OperatorHub> hub, SettingsService settings, IRecords records, PhoneOptions options, ILogger<OperatorDesk> log,
    OperatorRelay? relay = null, OperatorSignals? signals = null) : BackgroundService
{
    private readonly object gate = new();
    private readonly Dictionary<string, string> waiting = [];
    private readonly Dictionary<string, Offer> offers = [];
    private readonly Dictionary<string, Func<Offer, bool>> relays = [];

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
            if (options.DistributedReceptionEnabled)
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
        if (options.OperatorDrain)
        {
            return null;
        }

        var publication = await settings.Current(ct);
        var members = Members(publication.Settings.Departments.SingleOrDefault(d => d.Id == department && d.WebReception));
        var offer = new Offer(id, department, expires);
        if (options.DistributedReceptionEnabled)
        {
            return call == null ? null : await InviteShared(call, offer, members, label, purpose, ct);
        }

        string[] targets;
        lock (gate)
        {
            foreach (var (connection, user) in waiting)
            {
                if (members.Contains(user, StringComparer.OrdinalIgnoreCase) && !Busy(user))
                {
                    offer.Targets.Add(connection);
                }
            }

            targets = [.. offer.Targets];
            if (targets.Length == 0)
            {
                return null;
            }

            offers.Add(id, offer);
        }

        try
        {
            await hub.Clients.Clients(targets).SendAsync("Incoming", new { id, department = label, purpose, expires }, ct);
            return offer;
        }
        catch
        {
            await Finish(offer);
            throw;
        }
    }

    /// <summary>
    /// 同じ着信と同じ利用者の競合をまとめて判定し、勝った応答だけに音声の接続権を発行します。
    /// </summary>
    /// <param name="id">通話にひも付いた転送試行の識別子。</param>
    /// <param name="connection">待機または応答を行う SignalR 接続の識別子。</param>
    /// <param name="user">サインイン済みの担当者の登録用 ID。</param>
    /// <param name="departments">管理者が現時点で登録している担当部署の一覧。</param>
    /// <returns>受話に成功した場合は音声チケット。それ以外は空。</returns>
    internal string? Accept(string id, string connection, string user, string[] departments)
    {
        lock (gate)
        {
            if (!offers.TryGetValue(id, out var offer) || offer.Expires <= DateTimeOffset.UtcNow ||
                offer.User is not null || !offer.Targets.Contains(connection) ||
                waiting.GetValueOrDefault(connection) != user || !departments.Contains(offer.Department) || Busy(user))
            {
                return null;
            }

            offer.User = user;
            return offer.Ticket = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        }
    }

    /// <summary>
    /// 応答した本人に発行した期限付きチケットを照合し、再利用を防ぎます。
    /// </summary>
    /// <param name="id">通話にひも付いた転送試行の識別子。</param>
    /// <param name="ticket">受話に成功した担当者に発行した一回限りの値。</param>
    /// <param name="user">サインイン済みの担当者の登録用 ID。</param>
    /// <param name="ct">通話または画面の処理が終了したときに中止するトークン。</param>
    /// <returns>音声の接続先。期限切れや不一致なら空。</returns>
    internal async Task<Offer?> Connect(string id, string ticket, string user, CancellationToken ct)
    {
        var departments = await Departments(user, ct);
        if (options.DistributedReceptionEnabled)
        {
            return await ConnectShared(id, ticket, user, departments, ct);
        }

        lock (gate)
        {
            if (!offers.TryGetValue(id, out var offer) || offer.User != user || offer.Ticket != ticket ||
                offer.Expires <= DateTimeOffset.UtcNow || !departments.Contains(offer.Department))
            {
                return null;
            }

            offer.Ticket = null;
            return offer;
        }
    }

    /// <summary>
    /// 終了した着信を受付対象から外し、通知された画面と音声接続を閉じます。
    /// </summary>
    /// <param name="offer">通知と音声を終了する転送試行。</param>
    /// <returns>受付を終了し、通知を取り下げるまでのタスク。</returns>
    internal async Task Finish(Offer offer)
    {
        lock (gate)
        {
            offers.Remove(offer.Id);
        }

        offer.Closed.Cancel();
        if (options.DistributedReceptionEnabled && offer.Call != null)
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

        await Dismiss(offer);
    }

    /// <summary>着信の音声がつながったので、まだ表示している画面から応答ボタンを取り下げます。</summary>
    /// <param name="offer">応答済み、または終了した呼び出し。</param>
    /// <returns>応答できる着信の一覧から取り下げる通知を送るタスク。</returns>
    internal async Task Dismiss(Offer offer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await hub.Clients.Clients([.. offer.Targets]).SendAsync("Dismiss", offer.Id, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // 通知が遅れても受話の権限はすでに失効しています。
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

    /// <summary>履歴だけ残った着信は受け付けません。</summary>
    /// <param name="call">通話識別子。</param>
    /// <returns>中継が待機中なら真。</returns>
    internal bool Available(string call)
    {
        lock (gate)
        {
            return relays.ContainsKey(call);
        }
    }

    /// <summary>担当者と中継を同じ排他区間で予約します。</summary>
    /// <param name="call">着信。</param>
    /// <param name="department">所属を確認済みの部署。</param>
    /// <param name="user">本人の登録用 ID。</param>
    /// <returns>競合した場合は空です。</returns>
    internal Offer? Take(string call, string department, string user)
    {
        lock (gate)
        {
            if (Busy(user) || !relays.TryGetValue(call, out var start))
            {
                return null;
            }

            var offer = new Offer(Guid.NewGuid().ToString("N"), department, DateTimeOffset.UtcNow.AddSeconds(20))
            {
                User = user,
                Ticket = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
            };
            offers.Add(offer.Id, offer);
            if (start(offer))
            {
                return offer;
            }

            offers.Remove(offer.Id);
            return null;
        }
    }

    private bool Busy(string user) => offers.Values.Any(offer => offer.User == user);

    /// <summary>
    /// 同じ転送を通知、担当者選択、双方向音声の各処理で共有する状態です。
    /// </summary>
    /// <param name="id">この着信通知の転送試行 ID。</param>
    /// <param name="department">発信者が確認した転送先の部署 ID。</param>
    /// <param name="expires">音声の接続を受け付ける最終時刻。</param>
    internal sealed class Offer(string id, string department, DateTimeOffset expires)
    {
        private volatile OperatorLiveCaptions.Feed? captionAudio;
        private int armed;

        /// <summary>Gets or sets the parent call. 分散受電のときだけ指定します。</summary>
        internal string? Call { get; set; }

        /// <summary>Gets or sets the current relay generation. 別プロセスの旧接続を無効にします。</summary>
        internal long Generation { get; set; }

        /// <summary>Gets or sets the paired generation. 合流に失敗した再接続では期限を延長しません。</summary>
        internal long PairedGeneration { get; set; }

        /// <summary>Gets or sets the active media session. 旧世代の音声を先に停止します。</summary>
        internal CancellationTokenSource? Bridge { get; set; }

        /// <summary>Gets or sets the current relay task. 同時に二つの送信処理を動かさないようにします。</summary>
        internal Task? Pump { get; set; }

        /// <summary>Gets the value used by this transfer.</summary>
        /// <remarks>転送試行を画面の通知や音声接続と結びつける識別子。</remarks>
        internal string Id { get; } = id;

        /// <summary>Gets the value used by this transfer.</summary>
        /// <remarks>受話時に所属を再確認するための部署 ID。</remarks>
        internal string Department { get; } = department;

        /// <summary>Gets the value used by this transfer.</summary>
        /// <remarks>受話と音声接続を許可する最終時刻。</remarks>
        internal DateTimeOffset Expires { get; } = expires;

        /// <summary>Gets the value used by this transfer.</summary>
        /// <remarks>この着信の通知を受けたブラウザー接続の集合。</remarks>
        internal HashSet<string> Targets { get; } = [];

        /// <summary>Gets or sets the value used by this transfer.</summary>
        /// <remarks>応答が確定した担当者。まだ応答されていない間は空。</remarks>
        internal string? User { get; set; }

        /// <summary>Gets or sets the value used by this transfer.</summary>
        /// <remarks>音声接続時に一度だけ使用できる秘密値。</remarks>
        internal string? Ticket { get; set; }

        /// <summary>Gets the value used by this transfer.</summary>
        /// <remarks>ブラウザーが認証を終え、音声を受けられることを知らせる合図。</remarks>
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets the value used by this transfer.</summary>
        /// <remarks>終話操作と通信断を区別して転送側へ伝える合図。</remarks>
        internal TaskCompletionSource<string> End { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets the value used by this transfer.</summary>
        /// <remarks>転送側から音声の送受信を停止させる通知元。</remarks>
        internal CancellationTokenSource Closed { get; } = new();

        /// <summary>Gets the value used by this transfer.</summary>
        /// <remarks>発信者の音声をブラウザーへ渡す短い待ち行列。</remarks>
        internal Channel<byte[]> Caller { get; } = AudioChannel();

        /// <summary>Gets the value used by this transfer.</summary>
        /// <remarks>ブラウザーから届いた音声を電話へ渡す短い待ち行列。</remarks>
        internal Channel<byte[]> Microphone { get; } = AudioChannel();

        /// <summary>Gets the outbound caption messages for this authenticated audio connection.</summary>
        /// <remarks>遅い受信側に備え、音声が送られるまで保持する字幕の件数を制限します。</remarks>
        internal Channel<byte[]> Captions { get; } = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });

        /// <summary>Gets or sets the final caption sink.</summary>
        /// <remarks>確定した発話だけを録音中の区間へ反映し、ライブ監視と支援にも共有します。</remarks>
        internal Action<string, string>? Confirmed { get; set; }

        /// <summary>Gets or sets the audio feed used only while live recognition is active.</summary>
        /// <remarks>録音が有効な通話で認識を開始するときだけ設定します。</remarks>
        internal OperatorLiveCaptions.Feed? CaptionAudio
        {
            get => captionAudio;
            set => captionAudio = value;
        }

        /// <summary>保存先に到達できなくなっても期限を越えて旧世代の音声を送り続けないようにします。</summary>
        /// <param name="until">保存済みの受電権の期限。</param>
        internal void Arm(DateTimeOffset until)
        {
            if (Interlocked.Exchange(ref armed, 1) == 0)
            {
                Closed.Token.Register(() => End.TrySetResult("operator-disconnected"));
            }

            var remaining = until - DateTimeOffset.UtcNow;
            Closed.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
        }

        private static Channel<byte[]> AudioChannel() => Channel.CreateBounded<byte[]>(new BoundedChannelOptions(5)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true,
        });
    }
}
