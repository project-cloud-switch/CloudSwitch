using CloudSwitch.Api.Authentication;
using CloudSwitch.Api.Contracts;
using CloudSwitch.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace CloudSwitch.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/deployments/{deploymentId:guid}/traffic-guard")]
public sealed class TrafficGuardReconciliationController(
    ITrafficGuardReconciliationService reconciliation,
    ICurrentAccount accounts) : ControllerBase
{
    [HttpPost("reconcile")]
    public async Task<IActionResult> Reconcile(
        Guid deploymentId, ReconcileTrafficGuardRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Evidence) || request.Evidence.Trim().Length < 10)
            return BadRequest(new { code = "reconciliation_evidence_required" });
        var account = await accounts.GetAsync(cancellationToken);
        var guard = await reconciliation.ReconcileAndClearGuardAsync(
            deploymentId, account.Id, account.Id.ToString("D"), request.Evidence, cancellationToken);
        return Ok(guard);
    }
}
