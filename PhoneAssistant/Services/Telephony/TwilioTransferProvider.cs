using PhoneAssistant.Models;
using Twilio.TwiML;

namespace PhoneAssistant.Services;

/// <summary>Twilio の電話転送を実行します。</summary>
/// <param name="phone">部署転送の TwiML を生成するサービス。</param>
/// <param name="updates">進行中の通話を変更する窓口。</param>
internal sealed class TwilioTransferProvider(Telephony phone, ITwilioUpdates updates) : ITransferProvider
{
    /// <inheritdoc/>
    public Prompts Configure(Prompts prompts, Department[] departments) => prompts;

    /// <inheritdoc/>
    public Department? Resolve(Department target)
    {
        if (!target.Enabled)
        {
            return null;
        }

        if (target.WebReception && phone.Browser)
        {
            return target;
        }

        var number = SettingsService.NormalizeNumber(target.Number);
        return number != null && !phone.Self(number)
            ? target with { WebReception = false, Number = number } : null;
    }

    /// <inheritdoc/>
    public Transfer Prepare(Transfer attempt) => attempt;

    /// <inheritdoc/>
    public bool CanReserve(CallRecord call, Publication publication) => true;

    /// <inheritdoc/>
    public async Task<TransferAction> Start(string call, Transfer attempt, CancellationToken ct)
    {
        try
        {
            await TransferMetrics.Measure(
                "dial",
                async () =>
                {
                    await updates.Update(call, phone.Dial(call, attempt), ct);
                    return true;
                },
                "twilio");
            return TransferAction.Dialing;
        }
        catch (Twilio.Exceptions.ApiException e) when (e.Status is >= 400 and < 500 && e.Status is not (408 or 429))
        {
            return TransferAction.Failed;
        }
        catch (Exception)
        {
            return TransferAction.Uncertain;
        }
    }

    /// <inheritdoc/>
    public Task Hangup(string call, CancellationToken ct)
    {
        var response = new VoiceResponse();
        response.Hangup();
        return updates.Update(call, response, ct);
    }
}
