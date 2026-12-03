using ArchitecturePlatform.Api.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace ArchitecturePlatform.Api.Controllers;

[ApiController]
[Route("api/projects")]
public class ProjectsController(
    ProjectRepository projects,
    IWebHostEnvironment environment) : ControllerBase
{
    // מחזירה את רשימת הפרויקטים כתגובה לבקשת GET /api/projects.
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<ProjectListItem>>> GetAll(
    [FromQuery] string? search,
    CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        // מגבילים את אורך החיפוש לפני שמעבירים אותו לפרמטר ב־SQL.
        var searchTerm = search?.Trim();

        if (searchTerm is { Length: > 200 })
        {
            return BadRequest("טקסט החיפוש מוגבל ל־200 תווים.");
        }

        var projectList = await projects.GetAllAsync(searchTerm, cancellationToken);
        return Ok(projectList);
    }

    // מחזירה פרויקט בודד לפי המזהה שבנתיב, או 404 אם הוא חסר.
    [HttpGet("{projectId:int}")]
    public async Task<ActionResult<ProjectDetails>> GetById(
    int projectId,
    CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        var project = await projects.GetByIdAsync(projectId, cancellationToken);

        if (project is null)
        {
            return NotFound();
        }

        return Ok(project);
    }

    // מחזירה סקירת פרויקט בסביבת הפיתוח, או 404 אם הפרויקט חסר.
    [HttpGet("{projectId:int}/overview")]
    public async Task<ActionResult<ProjectOverview>> GetOverview(
        int projectId,
        CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        var overview = await projects.GetOverviewAsync(projectId, cancellationToken);

        if (overview is null)
        {
            return NotFound();
        }

        return Ok(overview);
    }

    [HttpPost]
    public async Task<ActionResult<ProjectSummary>> Create(
    CreateProjectRequest request,
    CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        if (request.CreationOperationId == Guid.Empty)
        {
            return BadRequest("יש לשלוח מזהה פעולה תקין בשדה creationOperationId.");
        }

        int projectId;

        try
        {
            projectId = await projects.CreateAsync(request, cancellationToken);
        }
        catch (SqlException exception) when (exception.Number is 2601 or 2627)
        {
            // אילוץ הייחודיות מונע יצירה כפולה של אותה פעולה עבור אותה אדריכלית.
            return Conflict("הרשומה מתנגשת עם נתונים שכבר קיימים במסד.");
        }

        // מחזירים 201 ואת כתובת ה־GET של הפרויקט החדש.
        return CreatedAtAction(
            nameof(GetById),
            new { projectId },
            new ProjectSummary(projectId, request.ProjectName));
    }

    [HttpGet("{projectId:int}/stages")]
    public async Task<ActionResult<IReadOnlyList<ProjectStageItem>>> GetStages(
    int projectId,
    CancellationToken cancellationToken)
    {
        // כמו שאר פעולות הפרויקטים, הנתיב זמין כרגע בסביבת הפיתוח.
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        var stages = await projects.GetStagesAsync(projectId, cancellationToken);

        if (stages is null)
        {
            return NotFound();
        }

        return Ok(stages);
    }

    [HttpPost("{projectId:int}/stages")]
    public async Task<ActionResult<ProjectStageItem>> CreateStage(
    int projectId,
    CreateProjectStageRequest request,
    CancellationToken cancellationToken)
    {
        // הפעולה זמינה כרגע בסביבת הפיתוח.
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        var stage = await projects.CreateStageAsync(projectId, request, cancellationToken);

        if (stage is null)
        {
            return NotFound();
        }

        // מחזירים 201 ואת השלב שנשמר, כולל המזהה החדש.
        return StatusCode(StatusCodes.Status201Created, stage);
    }

    [HttpPut("{projectId:int}/current-stage/{projectStageId:int}")]
    public async Task<IActionResult> SetCurrentStage(
    int projectId,
    int projectStageId,
    CancellationToken cancellationToken)
    {
        // כמו שאר פעולות הפרויקטים, הנתיב זמין כרגע בסביבת הפיתוח.
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        var updated = await projects.SetCurrentStageAsync(
            projectId, projectStageId, cancellationToken);

        if (!updated)
        {
            return NotFound();
        }

        // 204 מציין שהעדכון הצליח והתשובה מגיעה ללא גוף.
        return NoContent();
    }

    [HttpPut("{projectId:int}/stages/{projectStageId:int}/status")]
    public async Task<IActionResult> UpdateStageStatus(
    int projectId,
    int projectStageId,
    UpdateProjectStageStatusRequest request,
    CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        // ApiController בודק את טווח הסטטוס לפני הפעלת הפעולה.
        var updated = await projects.UpdateStageStatusAsync(
            projectId, projectStageId, request.Status, cancellationToken);

        if (!updated)
        {
            return NotFound();
        }

        return NoContent();
    }

    // מעדכנת כרטיס פרויקט בסביבת הפיתוח ומחזירה 204 בהצלחה.
    [HttpPut("{projectId:int}")]
    public async Task<IActionResult> Update(
        int projectId,
        UpdateProjectRequest request,
        CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        var updated = await projects.UpdateAsync(projectId, request, cancellationToken);

        if (!updated)
        {
            return NotFound();
        }

        return NoContent();
    }

    // מקבלת את פרטי השלב המעודכנים ומחזירה 204 בהצלחה.
    [HttpPut("{projectId:int}/stages/{projectStageId:int}")]
    public async Task<IActionResult> UpdateStage(
        int projectId,
        int projectStageId,
        UpdateProjectStageRequest request,
        CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        var updated = await projects.UpdateStageAsync(
            projectId, projectStageId, request, cancellationToken);

        if (!updated)
        {
            return NotFound();
        }

        return NoContent();
    }
}
