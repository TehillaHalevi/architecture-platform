using ArchitecturePlatform.Api.Data;
using Microsoft.AspNetCore.Mvc;

namespace ArchitecturePlatform.Api.Controllers;

/// <summary>מטפל בבקשות HTTP עבור הסקיצות של פרויקט.</summary>
[ApiController]
[Route("api/projects/{projectId:int}/sketches")]
public class SketchesController(
    SketchRepository sketches,
    IWebHostEnvironment environment) : ControllerBase
{
    /// <summary>מחזירה את רשימת הסקיצות, או 404 אם הפרויקט חסר.</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<SketchSummary>>> GetSketches(
        int projectId,
        CancellationToken cancellationToken)
    {
        // בשלב זה הנתיב פתוח רק בסביבת הפיתוח.
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        var projectSketches = await sketches.GetSketchesAsync(projectId, cancellationToken);

        if (projectSketches is null)
        {
            return NotFound();
        }

        return Ok(projectSketches);
    }

    /// <summary>יוצרת סקיצה בפרויקט ומחזירה 201 עם המזהה החדש.</summary>
    [HttpPost]
    public async Task<ActionResult<SketchSummary>> CreateSketch(
        int projectId,
        CreateSketchRequest request,
        CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
        {
            return NotFound();
        }

        // ApiController מאמת את שם הסקיצה לפני הפעלת הפעולה.
        var sketch = await sketches.CreateSketchAsync(projectId, request, cancellationToken);

        if (sketch is null)
        {
            return NotFound();
        }

        return StatusCode(StatusCodes.Status201Created, sketch);
    }

    // מגבלת פיתוח לכל קובץ. מעטפת ה־multipart מקבלת מרווח נוסף.
    private const long MaxPdfBytes = 20 * 1024 * 1024;

    // האחסון מקומי ופרטי, מחוץ לתיקייה שממנה מוגשים קבצים סטטיים.
    private static string PdfDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolderOption.Create),
        "ArchitecturePlatform", "SketchPdfs");

    // יוצרת טיוטה חדשה ומחזירה את פרטי הגרסה, כולל המספר שהוקצה לה.
    [HttpPost("~/api/sketches/{sketchId:int}/versions")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxPdfBytes + 1024 * 1024)]
    public async Task<ActionResult<SketchVersionSummary>> UploadVersion(
        int sketchId, [FromForm] IFormFile? file, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        var storageKey = await SavePdfAsync(file, cancellationToken);
        if (storageKey is null)
            return BadRequest("יש להעלות קובץ PDF עד 20 MB בשדה file.");

        var version = await sketches.CreateVersionAsync(sketchId, storageKey, cancellationToken);
        if (version is null)
        {
            System.IO.File.Delete(GetPdfPath(storageKey));
            return NotFound();
        }

        return StatusCode(StatusCodes.Status201Created, version);
    }

    // מציגה את היסטוריית הגרסאות בסביבת הפיתוח, כולל טיוטות וגרסאות שהוסרו.
    [HttpGet("~/api/sketches/{sketchId:int}/versions")]
    public async Task<ActionResult<IReadOnlyList<SketchVersionSummary>>> GetVersions(
        int sketchId, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        var versions = await sketches.GetVersionsAsync(sketchId, cancellationToken);
        if (versions is null)
            return NotFound();

        return Ok(versions);
    }

    // שומרת קובץ חלופי תחת מפתח חדש, ומעדכנת את ההפניה רק אם הגרסה עדיין טיוטה.
    [HttpPut("~/api/sketch-versions/{versionId:int}/pdf")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxPdfBytes + 1024 * 1024)]
    public async Task<IActionResult> ReplacePdf(
        int versionId, [FromForm] IFormFile? file, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        var storageKey = await SavePdfAsync(file, cancellationToken);
        if (storageKey is null)
            return BadRequest("יש להעלות קובץ PDF עד 20 MB בשדה file.");

        var result = await sketches.ReplacePdfAsync(versionId, storageKey, cancellationToken);
        if (result != SketchVersionChangeResult.Updated)
            System.IO.File.Delete(GetPdfPath(storageKey));

        return VersionChangeResponse(result);
    }

    // מגישה PDF דרך השרת בלבד. הגרסה חייבת להיות טיוטה או מפורסמת.
    [HttpGet("~/api/sketch-versions/{versionId:int}/pdf")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetPdf(int versionId, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        var key = await sketches.GetPdfKeyAsync(versionId, cancellationToken);

        // מקבלים רק מפתחות בפורמט שנוצר באחסון המקומי.
        if (!Guid.TryParseExact(key, "N", out var fileId))
            return NotFound();

        var path = GetPdfPath(fileId.ToString("N"));
        if (!System.IO.File.Exists(path))
            return NotFound();

        return PhysicalFile(path, "application/pdf", enableRangeProcessing: true);
    }

    // מפרסמת טיוטה ומגדירה אותה כגרסה הנוכחית.
    [HttpPost("~/api/sketch-versions/{versionId:int}/publish")]
    public async Task<IActionResult> Publish(int versionId, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        return VersionChangeResponse(await sketches.PublishAsync(versionId, cancellationToken));
    }

    // מסירה גרסה מפורסמת מתצוגה תוך שמירה על הרשומה במסד.
    [HttpPost("~/api/sketch-versions/{versionId:int}/withdraw")]
    public async Task<IActionResult> Withdraw(int versionId, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        return VersionChangeResponse(await sketches.WithdrawAsync(versionId, cancellationToken));
    }

    // מקבלת בגוף הבקשה מזהה גרסה מפורסמת לבחירה בתוך אותה סקיצה.
    [HttpPut("~/api/sketches/{sketchId:int}/current-version")]
    public async Task<IActionResult> SetCurrentVersion(
        int sketchId, SetCurrentSketchVersionRequest request, CancellationToken cancellationToken)
    {
        if (!environment.IsDevelopment())
            return NotFound();

        return VersionChangeResponse(await sketches.SetCurrentVersionAsync(
            sketchId, request.SketchVersionId, cancellationToken));
    }

    // מתרגמת את תוצאת המסד להצלחה, מזהה חסר או מצב גרסה שאינו מתאים.
    private IActionResult VersionChangeResponse(SketchVersionChangeResult result) => result switch
    {
        SketchVersionChangeResult.Updated => NoContent(),
        SketchVersionChangeResult.NotFound => NotFound(),
        _ => Conflict("מצב הגרסה אינו מאפשר את הפעולה.")
    };

    // בודקת גודל וכותרת PDF, ואז שומרת תחת מזהה שהשרת יוצר.
    // קובץ שהעתקתו נכשלה נמחק כדי שלא תישאר העלאה חלקית.
    private static async Task<string?> SavePdfAsync(IFormFile? file, CancellationToken cancellationToken)
    {
        if (file is null || file.Length < 5 || file.Length > MaxPdfBytes)
            return null;

        await using var input = file.OpenReadStream();
        var header = new byte[5];
        await input.ReadExactlyAsync(header.AsMemory(), cancellationToken);
        if (!header.AsSpan().SequenceEqual("%PDF-"u8))
            return null;

        Directory.CreateDirectory(PdfDirectory);
        var key = Guid.NewGuid().ToString("N");
        var path = GetPdfPath(key);

        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, bufferSize: 81920, useAsync: true);
        try
        {
            await output.WriteAsync(header.AsMemory(), cancellationToken);
            await input.CopyToAsync(output, cancellationToken);
            await output.FlushAsync(cancellationToken);
            return key;
        }
        catch
        {
            await output.DisposeAsync();
            System.IO.File.Delete(path);
            throw;
        }
    }

    // ממפה מפתח מקומי לשם הקובץ באחסון הפרטי.
    private static string GetPdfPath(string key) => Path.Combine(PdfDirectory, key + ".pdf");
}

// מזהה הגרסה המפורסמת שהאדריכלית בוחרת כגרסה נוכחית.
public sealed record SetCurrentSketchVersionRequest(
    [System.ComponentModel.DataAnnotations.Range(1, int.MaxValue)] int SketchVersionId);
