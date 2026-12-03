using System.ComponentModel.DataAnnotations;
using System.Data;
using Microsoft.Data.SqlClient;

namespace ArchitecturePlatform.Api.Data;

/// <summary>גוף הבקשה ליצירת סקיצה. אורך השם תואם לעמודה במסד.</summary>
public sealed record CreateSketchRequest(
    [Required, StringLength(200)] string SketchName);

/// <summary>המידע שה־API מחזיר על סקיצה אחת בפרויקט.</summary>
public sealed record SketchSummary(
    int SketchId,
    int ProjectId,
    string SketchName,
    int? CurrentVersionId);

// פרטי גרסה לתצוגה. מפתח האחסון נשאר בצד השרת.
public sealed record SketchVersionSummary(
    int SketchVersionId, int SketchId, int VersionNumber, byte Status, DateTime? PublishedAt);

// תוצאת שינוי בגרסה קיימת, לתרגום לקוד HTTP.
public enum SketchVersionChangeResult { Updated, NotFound, Conflict }

/// <summary>מרכזת קריאה וכתיבה של סקיצות ב־SQL Server.</summary>
public sealed class SketchRepository(IConfiguration configuration)
{
    /// <summary>מחזירה סקיצות לפי סדר המזהים, או null אם הפרויקט חסר.</summary>
    public async Task<IReadOnlyList<SketchSummary>?> GetSketchesAsync(
        int projectId,
        CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();

        // LEFT JOIN מחזיר שורה גם לפרויקט קיים שאין בו סקיצות.
        command.CommandText = """
            SELECT s.SketchId, s.SketchName, s.CurrentVersionId
            FROM dbo.Projects AS p
            LEFT JOIN dbo.Sketches AS s ON s.ProjectId = p.ProjectId
            WHERE p.ProjectId = @ProjectId
            ORDER BY s.SketchId;
            """;

        command.Parameters.Add("@ProjectId", SqlDbType.Int).Value = projectId;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var sketches = new List<SketchSummary>();

        // מזהה סקיצה ריק מציין שהפרויקט קיים והרשימה ריקה.
        if (reader.IsDBNull(0))
        {
            return sketches;
        }

        // השורה הראשונה כבר נקראה, ולכן מעבדים אותה לפני הקריאה הבאה.
        do
        {
            int? currentVersionId = reader.IsDBNull(2) ? null : reader.GetInt32(2);

            sketches.Add(new SketchSummary(
                reader.GetInt32(0),
                projectId,
                reader.GetString(1),
                currentVersionId));
        }
        while (await reader.ReadAsync(cancellationToken));

        return sketches;
    }

    /// <summary>יוצרת סקיצה ללא גרסה עדכנית, או מחזירה null אם הפרויקט חסר.</summary>
    public async Task<SketchSummary?> CreateSketchAsync(
        int projectId,
        CreateSketchRequest request,
        CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();

        // ההכנסה מתבצעת רק כשנמצא הפרויקט. OUTPUT מחזיר את מזהה הסקיצה.
        command.CommandText = """
            INSERT INTO dbo.Sketches (ProjectId, SketchName, CurrentVersionId)
            OUTPUT INSERTED.SketchId
            SELECT ProjectId, @SketchName, NULL
            FROM dbo.Projects
            WHERE ProjectId = @ProjectId;
            """;

        var sketchName = request.SketchName.Trim();

        command.Parameters.Add("@ProjectId", SqlDbType.Int).Value = projectId;
        command.Parameters.Add("@SketchName", SqlDbType.NVarChar, 200).Value = sketchName;

        var result = await command.ExecuteScalarAsync(cancellationToken);

        if (result is null)
        {
            return null;
        }

        return new SketchSummary((int)result, projectId, sketchName, CurrentVersionId: null);
    }

    // מקצה מספר גרסה תחת נעילת הסקיצה כדי ששתי העלאות לא יקבלו אותו מספר.
    public async Task<SketchVersionSummary?> CreateVersionAsync(
        int sketchId, string storageKey, CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            IF NOT EXISTS (SELECT 1 FROM dbo.Sketches WITH (UPDLOCK, HOLDLOCK)
                           WHERE SketchId = @SketchId)
                RETURN;

            INSERT INTO dbo.SketchVersions (SketchId, VersionNumber, PdfStorageKey, Status, PublishedAt)
            OUTPUT inserted.SketchVersionId, inserted.SketchId, inserted.VersionNumber,
                   inserted.Status, inserted.PublishedAt
            SELECT @SketchId, COALESCE(MAX(VersionNumber), 0) + 1, @Key, 1, NULL
            FROM dbo.SketchVersions
            WHERE SketchId = @SketchId;
            """;
        command.Parameters.Add("@SketchId", SqlDbType.Int).Value = sketchId;
        command.Parameters.Add("@Key", SqlDbType.NVarChar, 512).Value = storageKey;

        SketchVersionSummary? version;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            version = await reader.ReadAsync(cancellationToken) ? ReadVersion(reader) : null;
        }

        await transaction.CommitAsync(cancellationToken);
        return version;
    }

    // מחזירה את כל הגרסאות לסביבת הפיתוח, או null אם הסקיצה חסרה.
    public async Task<IReadOnlyList<SketchVersionSummary>?> GetVersionsAsync(
        int sketchId, CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT v.SketchVersionId, s.SketchId, v.VersionNumber, v.Status, v.PublishedAt
            FROM dbo.Sketches AS s
            LEFT JOIN dbo.SketchVersions AS v ON v.SketchId = s.SketchId
            WHERE s.SketchId = @SketchId
            ORDER BY v.VersionNumber;
            """;
        command.Parameters.Add("@SketchId", SqlDbType.Int).Value = sketchId;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
            return null;

        var versions = new List<SketchVersionSummary>();
        if (reader.IsDBNull(0))
            return versions;

        do
        {
            versions.Add(ReadVersion(reader));
        }
        while (await reader.ReadAsync(cancellationToken));

        return versions;
    }

    // מחזירה מפתח אחסון לגרסה זמינה. גרסה שהוסרה חסומה גם בקישור ישיר.
    public async Task<string?> GetPdfKeyAsync(int versionId, CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT PdfStorageKey FROM dbo.SketchVersions
            WHERE SketchVersionId = @VersionId AND Status IN (1, 2);
            """;
        command.Parameters.Add("@VersionId", SqlDbType.Int).Value = versionId;
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    // החלפת קובץ מותרת כל עוד הגרסה טיוטה.
    public Task<SketchVersionChangeResult> ReplacePdfAsync(
        int versionId, string storageKey, CancellationToken cancellationToken) =>
        ChangeVersionAsync(versionId, null, 1, """
            UPDATE dbo.SketchVersions SET PdfStorageKey = @Key
            WHERE SketchVersionId = @VersionId;
            """, storageKey, cancellationToken);

    // פרסום טיוטה הופך אותה לעדכנית וסוגר בקשה פתוחה על גרסה קודמת.
    public Task<SketchVersionChangeResult> PublishAsync(
        int versionId, CancellationToken cancellationToken) =>
        ChangeVersionAsync(versionId, null, 1, """
            UPDATE dbo.SketchVersions SET Status = 2, PublishedAt = SYSUTCDATETIME()
            WHERE SketchVersionId = @VersionId;
            UPDATE dbo.Sketches SET CurrentVersionId = @VersionId WHERE SketchId = @OwnerId;
            UPDATE dbo.ApprovalRequests SET Status = 4, ClosedReason = 2
            WHERE SketchId = @OwnerId AND SketchVersionId <> @VersionId AND Status = 1;
            """, null, cancellationToken);

    // מסירה גרסה מהתצוגה, מאפסת בחירה תואמת וסוגרת את הבקשה הפתוחה שלה.
    public Task<SketchVersionChangeResult> WithdrawAsync(
        int versionId, CancellationToken cancellationToken) =>
        ChangeVersionAsync(versionId, null, 2, """
            UPDATE dbo.SketchVersions SET Status = 3 WHERE SketchVersionId = @VersionId;
            UPDATE dbo.Sketches SET CurrentVersionId = NULL
            WHERE SketchId = @OwnerId AND CurrentVersionId = @VersionId;
            UPDATE dbo.ApprovalRequests SET Status = 4, ClosedReason = 3
            WHERE SketchId = @OwnerId AND SketchVersionId = @VersionId AND Status = 1;
            """, null, cancellationToken);

    // מאפשרת לבחור רק גרסה מפורסמת ששייכת לסקיצה שבנתיב.
    public Task<SketchVersionChangeResult> SetCurrentVersionAsync(
        int sketchId, int versionId, CancellationToken cancellationToken) =>
        ChangeVersionAsync(versionId, sketchId, 2, """
            IF EXISTS (SELECT 1 FROM dbo.ApprovalRequests
                       WHERE SketchId = @OwnerId AND SketchVersionId <> @VersionId AND Status = 1)
            BEGIN
                SELECT 2;
                RETURN;
            END;
            UPDATE dbo.Sketches SET CurrentVersionId = @VersionId WHERE SketchId = @OwnerId;
            """, null, cancellationToken);

    // נועלת את הסקיצה לפני בדיקת סטטוס. כל פקודות השינוי נשמרות באותה עסקה.
    // פקודות השינוי הן מחרוזות קבועות מהפעולות לעיל. קלט הבקשה נשלח כפרמטרים.
    private async Task<SketchVersionChangeResult> ChangeVersionAsync(
        int versionId, int? sketchId, byte expectedStatus, string updateSql,
        string? storageKey, CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SET NOCOUNT ON;
            DECLARE @OwnerId int, @CurrentStatus tinyint;
            SELECT @OwnerId = SketchId FROM dbo.SketchVersions
            WHERE SketchVersionId = @VersionId AND (@SketchId IS NULL OR SketchId = @SketchId);

            IF NOT EXISTS (SELECT 1 FROM dbo.Sketches WITH (UPDLOCK, HOLDLOCK)
                           WHERE SketchId = @OwnerId)
            BEGIN
                SELECT 1;
                RETURN;
            END;

            SELECT @CurrentStatus = Status FROM dbo.SketchVersions WITH (UPDLOCK)
            WHERE SketchVersionId = @VersionId AND SketchId = @OwnerId;
            IF @CurrentStatus IS NULL
            BEGIN
                SELECT 1;
                RETURN;
            END;
            IF @CurrentStatus <> @ExpectedStatus
            BEGIN
                SELECT 2;
                RETURN;
            END;

            """ + updateSql + "\nSELECT 0;";
        command.Parameters.Add("@VersionId", SqlDbType.Int).Value = versionId;
        command.Parameters.Add("@SketchId", SqlDbType.Int).Value = (object?)sketchId ?? DBNull.Value;
        command.Parameters.Add("@ExpectedStatus", SqlDbType.TinyInt).Value = expectedStatus;
        command.Parameters.Add("@Key", SqlDbType.NVarChar, 512).Value = (object?)storageKey ?? DBNull.Value;

        var result = (int)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("Version update returned no result."));
        await transaction.CommitAsync(cancellationToken);
        return (SketchVersionChangeResult)result;
    }

    // נתוני פרסום נשמרים ב־UTC ומסומנים כך גם בתשובת ה־API.
    private static SketchVersionSummary ReadVersion(SqlDataReader reader) =>
        new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetByte(3),
            reader.IsDBNull(4) ? null : DateTime.SpecifyKind(reader.GetDateTime(4), DateTimeKind.Utc));

    /// <summary>מכינה חיבור למסד הפיילוט. הפעולה הקוראת פותחת וסוגרת אותו.</summary>
    private SqlConnection CreateConnection()
    {
        var connectionString = configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured.");

        return new SqlConnection(connectionString);
    }
}
