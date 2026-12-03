using System.ComponentModel.DataAnnotations;
using System.Data;
using Microsoft.Data.SqlClient;

namespace ArchitecturePlatform.Api.Data;

// פרטי בקשה חדשה לגרסה מפורסמת. מועד היעד כולל שעה והיסט.
public sealed record CreateApprovalRequest(
    [Range(1, int.MaxValue)] int ApproverProjectMemberId,
    [StringLength(150)] string? AlternativeLabel,
    DateTimeOffset? DueAt,
    [StringLength(2000)] string? Instructions);

// יעד חדש לבקשה פתוחה. null מסיר את היעד.
public sealed record UpdateApprovalDueDateRequest(DateTimeOffset? DueAt);

// קלט לפיתוח מקומי. במערכת עם התחברות מזהה המשתמש יגיע מהחשבון.
public sealed record ApprovalDecisionRequest(
    [Range(1, int.MaxValue)] int UserId,
    [Required] string Decision,
    [StringLength(4000)] string? Description);

// גרסה, חלופה ומצב הבקשה, יחד עם פרטי ההחלטה אם התקבלה.
public sealed record ApprovalRequestDetails(
    int ApprovalRequestId, int SketchVersionId, int SketchId, int ApproverProjectMemberId,
    string? AlternativeLabel, byte Status, byte? ClosedReason, DateTime? DueAt,
    string? Instructions, DateTime CreatedAt, int? ApprovedByUserId, DateTime? ApprovedAt,
    int? CorrectionRequestId);

// בקשת תיקון והגרסה שבה טופלה, אם סומנה כטופלה.
public sealed record CorrectionRequestDetails(
    int CorrectionRequestId, int ApprovalRequestId, int RequestedByUserId,
    DateTime RequestedAt, string Description, byte Status, int? ResolvedInVersionId);

// הגרסה המפורסמת שבה התיקון טופל.
public sealed record ResolveCorrectionRequest([Range(1, int.MaxValue)] int SketchVersionId);

// קודים פנימיים שמייצגים הצלחה, רשומה חסרה, התנגשות או פעולה אסורה.
public enum ApprovalResult { Success, NotFound, Conflict, Forbidden }

// מרכזת את הקריאה ואת השינויים בבקשות אישור ובתיקונים.
public sealed class ApprovalRepository(IConfiguration configuration)
{
    // יוצרת בקשה רק לגרסה העדכנית שפורסמה ולמאשר פעיל באותו פרויקט.
    public async Task<(ApprovalResult Result, int? Id)> CreateAsync(
        int versionId, CreateApprovalRequest request, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;

        // נועלים את הסקיצה כמו במודול Sketches לפני בדיקת הגרסה ופתיחת הבקשה.
        command.CommandText = """
            SET NOCOUNT ON;
            DECLARE @SketchId int, @ProjectId int, @CurrentVersionId int;
            SELECT @SketchId = SketchId FROM dbo.SketchVersions WHERE SketchVersionId = @VersionId;

            SELECT @ProjectId = ProjectId, @CurrentVersionId = CurrentVersionId
            FROM dbo.Sketches WITH (UPDLOCK, HOLDLOCK) WHERE SketchId = @SketchId;

            IF @ProjectId IS NULL BEGIN SELECT -1; RETURN; END;
            IF @CurrentVersionId IS NULL OR @CurrentVersionId <> @VersionId OR NOT EXISTS (
                SELECT 1 FROM dbo.SketchVersions WHERE SketchVersionId = @VersionId AND Status = 2
            ) BEGIN SELECT -2; RETURN; END;

            IF NOT EXISTS (
                SELECT 1 FROM dbo.ProjectMembers WITH (HOLDLOCK)
                WHERE ProjectMemberId = @MemberId AND ProjectId = @ProjectId
                  AND AccessStatus = 1 AND CanApprove = 1
            ) BEGIN SELECT -3; RETURN; END;

            IF EXISTS (SELECT 1 FROM dbo.ApprovalRequests WHERE SketchId = @SketchId AND Status = 1)
            BEGIN SELECT -2; RETURN; END;

            INSERT INTO dbo.ApprovalRequests
                (SketchVersionId, SketchId, ApproverProjectMemberId, AlternativeLabel,
                 Status, ClosedReason, DueAt, Instructions, CreatedAt)
            OUTPUT INSERTED.ApprovalRequestId
            VALUES (@VersionId, @SketchId, @MemberId, @Alternative, 1, NULL,
                    @DueAt, @Instructions, SYSUTCDATETIME());
            """;

        AddInt(command, "@VersionId", versionId);
        AddInt(command, "@MemberId", request.ApproverProjectMemberId);
        AddText(command, "@Alternative", 150, request.AlternativeLabel);
        AddText(command, "@Instructions", 2000, request.Instructions);
        AddDueAt(command, request.DueAt);

        var result = (int)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("Missing approval creation result."));
        await transaction.CommitAsync(cancellationToken);

        return result switch
        {
            -1 => (ApprovalResult.NotFound, null),
            -2 => (ApprovalResult.Conflict, null),
            -3 => (ApprovalResult.Forbidden, null),
            _ => (ApprovalResult.Success, result)
        };
    }

    // מחזירה בקשה לפי מזהה, כולל תיעוד האישור או מזהה בקשת התיקון.
    public async Task<ApprovalRequestDetails?> GetAsync(int requestId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ar.ApprovalRequestId, ar.SketchVersionId, ar.SketchId, ar.ApproverProjectMemberId,
                   ar.AlternativeLabel, ar.Status, ar.ClosedReason, ar.DueAt, ar.Instructions, ar.CreatedAt,
                   a.ApprovedByUserId, a.ApprovedAt, c.CorrectionRequestId
            FROM dbo.ApprovalRequests AS ar
            LEFT JOIN dbo.Approvals AS a ON a.ApprovalRequestId = ar.ApprovalRequestId
            LEFT JOIN dbo.CorrectionRequests AS c ON c.ApprovalRequestId = ar.ApprovalRequestId
            WHERE ar.ApprovalRequestId = @RequestId;
            """;
        AddInt(command, "@RequestId", requestId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new ApprovalRequestDetails(
            reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetByte(5),
            reader.IsDBNull(6) ? null : reader.GetByte(6),
            reader.IsDBNull(7) ? null : ReadUtc(reader, 7),
            reader.IsDBNull(8) ? null : reader.GetString(8), ReadUtc(reader, 9),
            reader.IsDBNull(10) ? null : reader.GetInt32(10),
            reader.IsDBNull(11) ? null : ReadUtc(reader, 11),
            reader.IsDBNull(12) ? null : reader.GetInt32(12));
    }

    // משנה את יעד התשובה כל עוד הבקשה פתוחה.
    public Task<ApprovalResult> UpdateDueDateAsync(
        int requestId, DateTimeOffset? dueAt, CancellationToken cancellationToken) =>
        ChangeOpenRequestAsync(requestId, """
            UPDATE dbo.ApprovalRequests SET DueAt = @DueAt WHERE ApprovalRequestId = @RequestId;
            """, command => AddDueAt(command, dueAt), cancellationToken);

    // סוגרת בקשה פתוחה עם סיבת סגירה 1, ביטול ידני.
    public Task<ApprovalResult> CancelAsync(int requestId, CancellationToken cancellationToken) =>
        ChangeOpenRequestAsync(requestId, """
            UPDATE dbo.ApprovalRequests SET Status = 4, ClosedReason = 1
            WHERE ApprovalRequestId = @RequestId;
            """, null, cancellationToken);

    // מאמתת את המאשר ושומרת החלטה אחת יחד עם עדכון מצב הבקשה.
    public Task<ApprovalResult> DecideAsync(
        int requestId, int userId, bool approve, string? description, CancellationToken cancellationToken) =>
        ChangeOpenRequestAsync(requestId, """
            IF NOT EXISTS (
                SELECT 1
                FROM dbo.ApprovalRequests AS ar
                JOIN dbo.Sketches AS s ON s.SketchId = ar.SketchId
                JOIN dbo.ProjectMembers AS m WITH (HOLDLOCK)
                    ON m.ProjectMemberId = ar.ApproverProjectMemberId AND m.ProjectId = s.ProjectId
                WHERE ar.ApprovalRequestId = @RequestId AND m.UserId = @UserId
                  AND m.AccessStatus = 1 AND m.CanApprove = 1
            ) BEGIN SELECT 3; RETURN; END;

            IF @Approve = 1
                INSERT INTO dbo.Approvals (ApprovalRequestId, ApprovedByUserId, ApprovedAt)
                VALUES (@RequestId, @UserId, SYSUTCDATETIME());
            ELSE
                INSERT INTO dbo.CorrectionRequests
                    (ApprovalRequestId, RequestedByUserId, RequestedAt, Description, Status, ResolvedInVersionId)
                VALUES (@RequestId, @UserId, SYSUTCDATETIME(), @Description, 1, NULL);

            UPDATE dbo.ApprovalRequests SET Status = CASE WHEN @Approve = 1 THEN 2 ELSE 3 END
            WHERE ApprovalRequestId = @RequestId;
            """, command =>
        {
            AddInt(command, "@UserId", userId);
            command.Parameters.Add("@Approve", SqlDbType.Bit).Value = approve;
            AddText(command, "@Description", 4000, description);
        }, cancellationToken);

    // שולפת בקשת תיקון ואת הקישור לגרסה שבה טופלה.
    public async Task<CorrectionRequestDetails?> GetCorrectionAsync(
        int correctionId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT CorrectionRequestId, ApprovalRequestId, RequestedByUserId,
                   RequestedAt, Description, Status, ResolvedInVersionId
            FROM dbo.CorrectionRequests WHERE CorrectionRequestId = @CorrectionId;
            """;
        AddInt(command, "@CorrectionId", correctionId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;

        return new CorrectionRequestDetails(
            reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), ReadUtc(reader, 3),
            reader.GetString(4), reader.GetByte(5), reader.IsDBNull(6) ? null : reader.GetInt32(6));
    }

    // מסמנת תיקון כטופל רק מול גרסה שפורסמה באותה סקיצה.
    public async Task<ApprovalResult> ResolveCorrectionAsync(
        int correctionId, int versionId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SET NOCOUNT ON;
            DECLARE @SketchId int;
            SELECT @SketchId = ar.SketchId
            FROM dbo.CorrectionRequests AS c
            JOIN dbo.ApprovalRequests AS ar ON ar.ApprovalRequestId = c.ApprovalRequestId
            WHERE c.CorrectionRequestId = @CorrectionId;

            IF NOT EXISTS (SELECT 1 FROM dbo.Sketches WITH (UPDLOCK, HOLDLOCK) WHERE SketchId = @SketchId)
            BEGIN SELECT 1; RETURN; END;

            UPDATE dbo.CorrectionRequests
            SET Status = 2, ResolvedInVersionId = @VersionId
            WHERE CorrectionRequestId = @CorrectionId AND Status = 1
              AND EXISTS (
                SELECT 1 FROM dbo.SketchVersions
                WHERE SketchVersionId = @VersionId AND SketchId = @SketchId AND Status = 2
              );
            SELECT CASE WHEN @@ROWCOUNT = 1 THEN 0 ELSE 2 END;
            """;
        AddInt(command, "@CorrectionId", correctionId);
        AddInt(command, "@VersionId", versionId);
        return await CommitResultAsync(command, transaction, cancellationToken);
    }

    // נועלת קודם את הסקיצה כדי לתאם שינוי בקשה עם פרסום או הסרת גרסה.
    // מבצעת רק קטעי SQL קבועים מהמחלקה ומעבירה את הקלט כפרמטרים.
    private async Task<ApprovalResult> ChangeOpenRequestAsync(
        int requestId, string operationSql, Action<SqlCommand>? bind, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SET NOCOUNT ON;
            DECLARE @SketchId int, @Status tinyint;
            SELECT @SketchId = SketchId FROM dbo.ApprovalRequests WHERE ApprovalRequestId = @RequestId;

            IF NOT EXISTS (SELECT 1 FROM dbo.Sketches WITH (UPDLOCK, HOLDLOCK) WHERE SketchId = @SketchId)
            BEGIN SELECT 1; RETURN; END;

            SELECT @Status = Status FROM dbo.ApprovalRequests WITH (UPDLOCK)
            WHERE ApprovalRequestId = @RequestId;
            IF @Status IS NULL BEGIN SELECT 1; RETURN; END;
            IF @Status <> 1 BEGIN SELECT 2; RETURN; END;

            """ + operationSql + "\nSELECT 0;";
        AddInt(command, "@RequestId", requestId);
        bind?.Invoke(command);
        return await CommitResultAsync(command, transaction, cancellationToken);
    }

    // קוראת את קוד התוצאה ושומרת את כל העדכונים באותה עסקה.
    private static async Task<ApprovalResult> CommitResultAsync(
        SqlCommand command, SqlTransaction transaction, CancellationToken cancellationToken)
    {
        var result = (int)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("Missing approval update result."));
        await transaction.CommitAsync(cancellationToken);
        return (ApprovalResult)result;
    }

    // פותחת חיבור למסד הפיילוט ומשחררת אותו אם הפתיחה נכשלת.
    private async Task<SqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqlConnection(configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured."));
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    // מוסיפה מזהה מספרי כפרמטר SQL.
    private static void AddInt(SqlCommand command, string name, int value) =>
        command.Parameters.Add(name, SqlDbType.Int).Value = value;

    // שולחת טקסט באורך העמודה, או NULL כאשר הטקסט ריק.
    private static void AddText(SqlCommand command, string name, int length, string? value) =>
        command.Parameters.Add(name, SqlDbType.NVarChar, length).Value =
            string.IsNullOrWhiteSpace(value) ? DBNull.Value : value.Trim();

    // שומרת מועד יעד ב־UTC בהתאם לדיוק בעמודה.
    private static void AddDueAt(SqlCommand command, DateTimeOffset? value)
    {
        var parameter = command.Parameters.Add("@DueAt", SqlDbType.DateTime2);
        parameter.Scale = 3;
        parameter.Value = (object?)value?.UtcDateTime ?? DBNull.Value;
    }

    // מסמנת את זמן מסד הנתונים כ־UTC כדי שהתשובה תכלול את אזור הזמן.
    private static DateTime ReadUtc(SqlDataReader reader, int ordinal) =>
        DateTime.SpecifyKind(reader.GetDateTime(ordinal), DateTimeKind.Utc);
}
