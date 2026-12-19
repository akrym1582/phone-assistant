using PhoneAssistant.Models;

namespace PhoneAssistant.Services;

/// <summary>NTT の会議発信は音声を止めた後に開始するため、ここでは予約だけを返します。</summary>
/// <param name="api">契約済みの回線。</param>
internal sealed class NttTransferProvider(NttCpaas api) : ITransferProvider
{
    /// <inheritdoc/>
    public Prompts Configure(Prompts prompts, Department[] departments) => !prompts.AllowTransfer ? prompts : prompts with
    {
        AllowTransfer = departments.Any(CanDial),
        Routing = prompts.Routing + "\n転送の了承後は「おつなぎします。最大20秒お待ちください」と短く案内してから転送を要求してください。",
    };

    /// <inheritdoc/>
    public bool CanDial(Department target) => target.WebReception ? api.Enabled && target.Enabled : api.CanDial(target);

    /// <inheritdoc/>
    public Transfer Prepare(Transfer attempt) => attempt with { Ntt = new("reserved", attempt.Started.AddSeconds(20)) };

    /// <inheritdoc/>
    public bool CanReserve(CallRecord call, Publication publication) =>
        call.Status == "answering" && call.Ntt != null && call.PublicationId == publication.Id;

    /// <inheritdoc/>
    public Task<TransferAction> Start(string call, Transfer attempt, CancellationToken ct) => Task.FromResult(TransferAction.Conference);

    /// <inheritdoc/>
    public Task Hangup(string call, CancellationToken ct) => api.Send(call, "hangup", new { }, ct);
}
