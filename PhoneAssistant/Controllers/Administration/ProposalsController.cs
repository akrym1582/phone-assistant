using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PhoneAssistant.Models;
using PhoneAssistant.Services;

namespace PhoneAssistant.Controllers;

/// <summary>編集者が改善候補を照合し、公開前に審査します。</summary>
/// <param name="proposals">原文を表示しない改善案の集計先。</param>
[ApiController]
[Route("api/proposals")]
[Authorize(Policy = "Edit")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ProposalsController(KnowledgeProposals proposals) : ControllerBase
{
    /// <summary>削除済みの元通話を除外した改善候補を取得します。</summary>
    /// <param name="ct">処理の中止。</param>
    /// <returns>審査対象と公開版。</returns>
    [HttpGet]
    public Task<ProposalList> List(CancellationToken ct) => proposals.List(ct);

    /// <summary>審査結果だけを保存し、着信時の回答は変更しません。</summary>
    /// <param name="request">編集した下書きと審査版。</param>
    /// <param name="ct">処理の中止。</param>
    /// <returns>確定した審査内容、入力不正または競合。</returns>
    [HttpPost("review")]
    public async Task<ActionResult<KnowledgeProposal>> Review(ReviewProposal request, CancellationToken ct)
    {
        if (Request.Headers["X-Phone-Admin"] != "1")
        {
            return BadRequest();
        }

        try
        {
            return await proposals.Review(request, ct);
        }
        catch (PublicationConflict)
        {
            return Conflict("候補または公開版が変わりました。最新の内容を確認してください。");
        }
        catch (FormatException error)
        {
            return BadRequest(error.Message);
        }
        catch (Exception error) when (error is CsvHelper.CsvHelperException or YamlDotNet.Core.YamlException or ArgumentException)
        {
            return BadRequest("YAML と CSV の形式を確認してください。");
        }
    }
}
