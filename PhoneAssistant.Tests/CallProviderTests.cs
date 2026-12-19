using PhoneAssistant.Models;
using PhoneAssistant.Services;
using Xunit;

namespace PhoneAssistant.Tests;

/// <content>回線別の選択と共通の転送条件を外部への発信なしで検証します。</content>
public sealed partial class CallTests
{
    /// <summary>回線の制限は候補提示にも適用し、未知の履歴を別の回線に送らないことを確認します。</summary>
    [Fact]
    public void TransferProvidersRespectLineCapabilities()
    {
        var options = new PhoneOptions();
        ConfigureNtt(options);
        var phone = new Telephony(options);
        using var handler = new ConferenceHandler();
        var providers = new CallProviders(phone, new FakeUpdates(), new NttCpaas(options, phone, handler));
        var twilio = Assert.IsAssignableFrom<ITransferProvider>(providers.For(Id));
        var ntt = Assert.IsAssignableFrom<ITransferProvider>(providers.For("NTabc"));
        var target = DepartmentSettings().Departments[0];
        Assert.NotNull(ntt.Resolve(target));
        var web = target with { WebReception = true };
        foreach (var route in new[] { ntt, twilio })
        {
            Assert.False(route.Resolve(web)!.WebReception);
            Assert.Null(route.Resolve(web with { Number = string.Empty }));
            Assert.Null(route.Resolve(web with { Enabled = false }));
            Assert.Null(route.Resolve(target with { Enabled = false }));
        }

        options.NttCpaasWebRtcEnabled = options.TwilioWebRtcEnabled = true;
        Assert.True(ntt.Resolve(web)!.WebReception);
        Assert.True(twilio.Resolve(web)!.WebReception);
        Assert.Null(providers.For("console-test"));
        Assert.Null(new CallProviders(phone, new FakeUpdates()).For("NTabc"));
        var prompts = new Prompts(string.Empty, string.Empty, string.Empty, string.Empty);
        Assert.False(ntt.Configure(prompts, [target]).AllowTransfer);
        Assert.False(twilio.Configure(prompts, [target]).AllowTransfer);
    }

    /// <summary>担当変更と進行中の転送を、AI と担当者のどちらからの予約でも拒否します。</summary>
    /// <param name="manual">人による引き取りの判定を使用する場合は真。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TransferPolicyRejectsStaleAndDuplicateRequests(bool manual)
    {
        var now = DateTimeOffset.UtcNow;
        var call = new CallRecord("NTabc", "anonymous", now, "p", "k") { Status = "answering", Ntt = new("room", "media", "2") };
        var attempt = new Transfer("id", "d", "t", "sales", "営業", "test", "相談", now, "dialing");
        Assert.True(TransferPolicy.CanReserve(call, attempt, "2", manual));
        Assert.False(TransferPolicy.CanReserve(call, attempt, "1", manual));
        Assert.False(TransferPolicy.CanReserve(call with { Ended = now }, attempt, "2", manual));
        Assert.False(TransferPolicy.CanReserve(call with { Transfers = [attempt with { Result = "busy" }] }, attempt, "2", manual));
        foreach (var result in new[] { "dialing", "uncertain", "answered" })
        {
            var other = attempt with { Id = "other", ToolCall = "another", Result = result };
            Assert.False(TransferPolicy.CanReserve(call with { Transfers = [other] }, attempt, "2", manual));
        }
    }
}
