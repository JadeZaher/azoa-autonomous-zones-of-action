using AZOA.WebAPI.Core;
using AZOA.WebAPI.Models.Responses;
using AZOA.WebAPI.Services.NodeAdmin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AZOA.WebAPI.Controllers;

/// <summary>Read-only operator view of the hash-chained node-admin audit; see <c>Services/NodeAdmin/AGENTS.md</c> §operator-audit-read.</summary>
[ApiController]
[Route("api/operator/node-audit")]
[Authorize(Policy = "Operator")]
public sealed class NodeAuditOperatorController(NodeAdminAuditLog audit) : NodeAdminControllerBase
{
    private const int ScanWindow = 500;
    private const string CustodyPrefix = "custody.";

    /// <summary>Newest first; <c>category=custody</c> keeps only custody actions. Detail, request ids and hashes are left out.</summary>
    [HttpGet]
    public async Task<ActionResult<AZOAResult<NodeAuditOperatorPage>>> List([FromQuery] string? category = null, [FromQuery] int limit = 50, CancellationToken ct = default)
    {
        if (category is not (null or "" or "all" or "custody"))
            return Respond(NodeAdminResults.Fail<NodeAuditOperatorPage>(NodeAdminErrorCodes.ValidationFailed, "category must be all or custody."));
        var head = await audit.GetHeadAsync(ct);
        var headSeq = head?.Seq ?? 0;
        var rows = await audit.ListAsync(Math.Max(0, headSeq - ScanWindow), ScanWindow, ct);
        var wanted = rows.Where(row => category != "custody" || row.Action.StartsWith(CustodyPrefix, StringComparison.Ordinal))
            .OrderByDescending(row => row.Seq).Take(Math.Clamp(limit, 1, 100))
            .Select(row => new NodeAuditOperatorRow(row.Seq, row.At, row.Actor, row.Action, row.Target, row.Outcome)).ToArray();
        return Respond(AZOAResult<NodeAuditOperatorPage>.Success(new NodeAuditOperatorPage(wanted, headSeq, ScanWindow)));
    }

    /// <summary>Verifies the recent window of the chain (same default window as the node-admin verify; no full rescan here).</summary>
    [HttpGet("verify")]
    public async Task<ActionResult<AZOAResult<NodeAdminAuditVerifyView>>> Verify(CancellationToken ct = default)
    {
        var head = await audit.GetHeadAsync(ct);
        var start = Math.Max(1, (head?.Seq ?? 0) - NodeAdminAuditLog.DefaultVerifyWindow + 1);
        var result = await audit.VerifyAsync(start, ct);
        return Respond(AZOAResult<NodeAdminAuditVerifyView>.Success(
            new NodeAdminAuditVerifyView(result.Ok, start, result.VerifiedThroughSeq, result.HeadHash, result.FirstBrokenSeq)));
    }
}

/// <summary>One audit row as the operator console shows it.</summary>
public sealed record NodeAuditOperatorRow(long Seq, string At, string Actor, string Action, string Target, string Outcome);

/// <summary><c>GET api/operator/node-audit</c>: newest-first rows from the last <paramref name="ScannedRows"/> chain entries.</summary>
public sealed record NodeAuditOperatorPage(IReadOnlyList<NodeAuditOperatorRow> Rows, long HeadSeq, int ScannedRows);
