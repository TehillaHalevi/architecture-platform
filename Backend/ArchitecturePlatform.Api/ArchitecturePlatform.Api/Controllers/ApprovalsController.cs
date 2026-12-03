using ArchitecturePlatform.Api.Data;
using Microsoft.AspNetCore.Mvc;

namespace ArchitecturePlatform.Api.Controllers;

// נתיבי בקשות אישור ותיקונים להרצה מקומית בסביבת Development.
[ApiController]
[Route("api/approval-requests")]
public sealed class ApprovalsController(
    ApprovalRepository approvals, IWebHostEnvironment environment) : ControllerBase
{
    // פותחת בקשה לגרסת סקיצה ומחזירה מזהה וכתובת לשליפה.
    [HttpPost("~/api/sketch-versions/{versionId:int}/approval-requests")]
    public async Task<IActionResult> Create(
        int versionId, CreateApprovalRequest request, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        var (result, id) = await approvals.CreateAsync(versionId, request, cancellationToken);
        if (result != ApprovalResult.Success)
            return ChangeResponse(result);

        return CreatedAtAction(nameof(Get), new { requestId = id }, new { approvalRequestId = id });
    }

    // מחזירה את פרטי הבקשה ואת המידע על ההחלטה שנשמרה.
    [HttpGet("{requestId:int}")]
    public async Task<IActionResult> Get(int requestId, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        var request = await approvals.GetAsync(requestId, cancellationToken);
        return request is null ? NotFound() : Ok(request);
    }

    // משנה את היעד של בקשה פתוחה.
    [HttpPatch("{requestId:int}")]
    public async Task<IActionResult> UpdateDueDate(
        int requestId, UpdateApprovalDueDateRequest request, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        return ChangeResponse(await approvals.UpdateDueDateAsync(requestId, request.DueAt, cancellationToken));
    }

    // מבטלת בקשה פתוחה תוך שמירתה בהיסטוריה.
    [HttpPost("{requestId:int}/cancel")]
    public async Task<IActionResult> Cancel(int requestId, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        return ChangeResponse(await approvals.CancelAsync(requestId, cancellationToken));
    }

    // מקבלת approve או request-correction. בקשת תיקון חייבת לכלול תיאור.
    [HttpPost("{requestId:int}/decision")]
    public async Task<IActionResult> Decide(
        int requestId, ApprovalDecisionRequest request, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        if (request.Decision is not ("approve" or "request-correction"))
            return BadRequest("יש לבחור approve או request-correction.");

        var approve = request.Decision == "approve";
        if (!approve && string.IsNullOrWhiteSpace(request.Description))
            return BadRequest("יש להזין תיאור לבקשת התיקון.");

        return ChangeResponse(await approvals.DecideAsync(
            requestId, request.UserId, approve, request.Description, cancellationToken));
    }

    // מחזירה את פרטי התיקון לפי המזהה שהופיע בבקשת האישור.
    [HttpGet("~/api/correction-requests/{correctionId:int}")]
    public async Task<IActionResult> GetCorrection(int correctionId, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        var correction = await approvals.GetCorrectionAsync(correctionId, cancellationToken);
        return correction is null ? NotFound() : Ok(correction);
    }

    // סוגרת בקשת תיקון ומקשרת אותה לגרסה שפורסמה באותה סקיצה.
    [HttpPost("~/api/correction-requests/{correctionId:int}/resolve")]
    public async Task<IActionResult> ResolveCorrection(
        int correctionId, ResolveCorrectionRequest request, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        return ChangeResponse(await approvals.ResolveCorrectionAsync(
            correctionId, request.SketchVersionId, cancellationToken));
    }

    // ממפה את תוצאת הפעולה לתשובת HTTP עקבית.
    private IActionResult ChangeResponse(ApprovalResult result) => result switch
    {
        ApprovalResult.Success => NoContent(),
        ApprovalResult.NotFound => NotFound(),
        ApprovalResult.Forbidden => StatusCode(StatusCodes.Status403Forbidden),
        ApprovalResult.Conflict => Conflict("מצב הבקשה או הגרסה אינו מאפשר את הפעולה."),
        _ => throw new InvalidOperationException("Unknown approval result.")
    };
}
