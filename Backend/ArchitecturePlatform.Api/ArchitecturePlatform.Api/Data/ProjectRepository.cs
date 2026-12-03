using System.Data;
using Microsoft.Data.SqlClient;
using System.ComponentModel.DataAnnotations;

namespace ArchitecturePlatform.Api.Data;

// מגדיר את שני השדות שנחזיר בקריאת פרויקט.
public sealed record ProjectSummary(int ProjectId, string ProjectName);

// הנתונים שנשלחים בבקשה ליצירת פרויקט.
public sealed record CreateProjectRequest(
    [Range(1, int.MaxValue)] int ArchitectUserId,
    Guid CreationOperationId,
    [Required, StringLength(200)] string ProjectName,
    [Required, StringLength(150)] string ClientName,
    [Required, EmailAddress, StringLength(254)] string ClientEmail,
    [Required, StringLength(32)] string ClientPhone,
    [StringLength(250)] string? LocationOrNote);

// פרטי כרטיס הפרויקט, כולל איש הקשר והשלב הנוכחי.
public sealed record ProjectDetails(
    int ProjectId,
    string ProjectName,
    string ClientName,
    string ClientEmail,
    string ClientPhone,
    string? LocationOrNote,
    int? CurrentStageId);

// נתוני הכותרת של מסך סקירת הפרויקט.
// מזהה השלב ושמו יהיו null אם טרם נבחר שלב נוכחי.
public sealed record ProjectOverview(
    int ProjectId,
    string ProjectName,
    int? CurrentStageId,
    string? CurrentStageName);

// השדות שניתן לערוך בכרטיס הפרויקט.
public sealed record UpdateProjectRequest(
    [Required, StringLength(200)] string ProjectName,
    [Required, StringLength(150)] string ClientName,
    [Required, EmailAddress, StringLength(254)] string ClientEmail,
    [Required, StringLength(32)] string ClientPhone,
    [StringLength(250)] string? LocationOrNote);

// שלב אחד בתוכנית העבודה של הפרויקט.
public sealed record ProjectStageItem(
    int ProjectStageId,
    string StageName,
    int SortOrder,
    byte Status,
    DateTime? DueAt);

// הנתונים שהלקוח שולח כדי להוסיף שלב לפרויקט.
public sealed record CreateProjectStageRequest(
    [Required, StringLength(150)] string StageName,
    [Range(1, int.MaxValue)] int SortOrder);

// פרויקט ברשימה. מזהה השלב יכול להיות null אם טרם הוגדר שלב.
public sealed record ProjectListItem(
    int ProjectId,
    string ProjectName,
    int? CurrentStageId);

// פרטי השלב שניתנים לעריכה. יעד ריק מנקה את המועד הקיים.
public sealed record UpdateProjectStageRequest(
    [Required, StringLength(150)] string StageName,
    [Range(1, int.MaxValue)] int SortOrder,
    DateTimeOffset? DueAt);

// 1 = טרם התחיל, 2 = בתהליך, 3 = הושלם.
public sealed record UpdateProjectStageStatusRequest(
    [Range(1, 3)] byte Status);


public sealed class ProjectRepository(IConfiguration configuration)
{
    // שולפת פרויקטים לפי סדר המזהים, עם חיפוש חלקי בשם הפרויקט או הלקוח.
    // ללא טקסט חיפוש מוחזרים כל הפרויקטים. כשאין התאמות מוחזרת רשימה ריקה.
    public async Task<IReadOnlyList<ProjectListItem>> GetAllAsync(
string? search,
CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = """
    SELECT ProjectId, ProjectName, CurrentStageId
    FROM dbo.Projects
    WHERE @Search IS NULL
       OR CHARINDEX(@Search, ProjectName) > 0
       OR CHARINDEX(@Search, ClientName) > 0
    ORDER BY ProjectId;
    """;

        command.Parameters.Add("@Search", SqlDbType.NVarChar, 200).Value =
            string.IsNullOrWhiteSpace(search) ? DBNull.Value : search.Trim();

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var projects = new List<ProjectListItem>();

        while (await reader.ReadAsync(cancellationToken))
        {
            // אינדקס 2 הוא CurrentStageId, העמודה השלישית בשאילתה.
            int? currentStageId = reader.IsDBNull(2) ? null : reader.GetInt32(2);

            projects.Add(new ProjectListItem(
                reader.GetInt32(0),
                reader.GetString(1),
                currentStageId));
        }

        return projects;
    }

    // שולפת כרטיס פרויקט לפי מזהה, או מחזירה null אם הפרויקט חסר.
    public async Task<ProjectDetails?> GetByIdAsync(
        int projectId,
        CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = """
        SELECT ProjectId, ProjectName, ClientName, ClientEmail, ClientPhone,
               LocationOrNote, CurrentStageId
        FROM dbo.Projects
        WHERE ProjectId = @ProjectId;
        """;

        command.Parameters.Add("@ProjectId", SqlDbType.Int).Value = projectId;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        // שני השדות האחרונים יכולים להיות NULL במסד.
        return new ProjectDetails(
            reader.GetInt32(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetInt32(6));
    }


    /// יוצרת פרויקט חדש במסד הנתונים ומחזירה את המזהה ש־SQL Server הקצה לו.
    /// <param name="request">פרטי הפרויקט, הלקוח והאדריכלית מתוך בקשת היצירה.</param>
    /// <param name="cancellationToken">מאפשר לבטל את ההמתנה לפעולות מול המסד.</param>
    /// <returns>המזהה של הפרויקט שנוצר, מתוך העמודה ProjectId.</returns>
    /// <exception cref="InvalidOperationException">
    /// הגדרת החיבור חסרה, או שהפקודה לא החזירה מזהה מסוג int.
    /// </exception>
    public async Task<int> CreateAsync(
        CreateProjectRequest request,
        CancellationToken cancellationToken)
    {
        // מחפשים את הגדרת החיבור תחת ConnectionStrings:PilotDatabase.
        // אם היא חסרה, עוצרים כאן לפני שמנסים לפתוח חיבור.
        var connectionString = configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured.");

        // יצירת האובייקט מכינה את החיבור. OpenAsync פותחת אותו בפועל.
        // await using דואג לשחרר את החיבור ביציאה מהפעולה, גם במקרה של שגיאה.
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();

        // ProjectId מוגדר כ־IDENTITY, ולכן SQL Server יוצר אותו בעצמו.
        // CurrentStageId מאפשר NULL, ולכן אפשר ליצור פרויקט לפני שנקבע לו שלב.
        // SYSUTCDATETIME() שומר את זמן היצירה ב־UTC לפי שעון שרת המסד.
        // OUTPUT לוקח את ProjectId ישירות מהשורה שהוכנסה.
        command.CommandText = """
        INSERT INTO dbo.Projects (
            ArchitectUserId, CreationOperationId, ProjectName,
            ClientName, ClientEmail, ClientPhone, LocationOrNote, CreatedAt
        )
        OUTPUT INSERTED.ProjectId
        VALUES (
            @ArchitectUserId, @CreationOperationId, @ProjectName,
            @ClientName, @ClientEmail, @ClientPhone, @LocationOrNote, SYSUTCDATETIME()
        );
        """;

        // הסימונים שמתחילים ב־@ הם פרמטרים. הערכים נשלחים בנפרד
        // מטקסט השאילתה, עם טיפוסים ואורכים שתואמים לעמודות בטבלה.
        command.Parameters.Add("@ArchitectUserId", SqlDbType.Int).Value =
            request.ArchitectUserId;

        // במסד יש אילוץ ייחודיות על הצמד ArchitectUserId ו־CreationOperationId.
        // אם שולחים שוב את אותו מזהה פעולה עבור אותה אדריכלית, ההכנסה תידחה.
        command.Parameters.Add("@CreationOperationId", SqlDbType.UniqueIdentifier).Value =
            request.CreationOperationId;

        command.Parameters.Add("@ProjectName", SqlDbType.NVarChar, 200).Value =
            request.ProjectName;
        command.Parameters.Add("@ClientName", SqlDbType.NVarChar, 150).Value =
            request.ClientName;
        command.Parameters.Add("@ClientEmail", SqlDbType.NVarChar, 254).Value =
            request.ClientEmail;
        command.Parameters.Add("@ClientPhone", SqlDbType.NVarChar, 32).Value =
            request.ClientPhone;

        // אם לא נשלחה הערה, DBNull.Value מעביר לפרמטר ערך NULL של SQL.
        command.Parameters.Add("@LocationOrNote", SqlDbType.NVarChar, 250).Value =
            (object?)request.LocationOrNote ?? DBNull.Value;

        // כאן מתבצעת ההכנסה בפועל. ExecuteScalarAsync קוראת את הערך הראשון
        // בשורה הראשונה של התוצאה, שהוא המזהה שהחזירה פקודת OUTPUT.
        var projectId = await command.ExecuteScalarAsync(cancellationToken);

        return projectId is int id
            ? id
            : throw new InvalidOperationException("SQL Server did not return the new project ID.");
    }

   
    // מחזירה את שלבי הפרויקט לפי סדר העבודה.
    // מחזירה רשימה ריקה לפרויקט ללא שלבים, או null לפרויקט שאינו קיים.
    public async Task<IReadOnlyList<ProjectStageItem>?> GetStagesAsync(
        int projectId,
        CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();

        // LEFT JOIN משאיר שורה עבור פרויקט קיים גם כשאין לו שלבים.
        // במקרה הזה העמודות מטבלת השלבים יהיו NULL.
        command.CommandText = """
        SELECT s.ProjectStageId, s.StageName, s.SortOrder, s.Status, s.DueAt
        FROM dbo.Projects AS p
        LEFT JOIN dbo.ProjectStages AS s ON s.ProjectId = p.ProjectId
        WHERE p.ProjectId = @ProjectId
        ORDER BY s.SortOrder, s.ProjectStageId;
        """;

        command.Parameters.Add("@ProjectId", SqlDbType.Int).Value = projectId;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        // אם השאילתה לא החזירה אף שורה, הפרויקט עצמו אינו קיים.
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var stages = new List<ProjectStageItem>();

        // אם הפרויקט קיים בלי שלבים, אין מזהה שלב בשורה היחידה.
        if (reader.IsDBNull(0))
        {
            return stages;
        }

        // השורה הראשונה כבר נקראה, לכן מעבדים אותה לפני הקריאה הבאה.
        do
        {
            stages.Add(new ProjectStageItem(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetInt32(2),
                reader.GetByte(3), // Status מוגדר כ־tinyint ב־SQL Server.
                reader.IsDBNull(4) ? null : reader.GetDateTime(4)));
        }
        while (await reader.ReadAsync(cancellationToken));

        return stages;
    }

    /// <summary>
    /// מוסיפה שלב לפרויקט קיים. אם הפרויקט אינו קיים, מחזירה null.
    /// </summary>
    public async Task<ProjectStageItem?> CreateStageAsync(
        int projectId,
        CreateProjectStageRequest request,
        CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        const byte notStartedStatus = 1;

        using var command = connection.CreateCommand();

        // ה־SELECT מספק שורה להוספה רק אם נמצא פרויקט עם המזהה המבוקש.
        // OUTPUT מחזיר את המזהה ש־SQL Server הקצה לשלב החדש.
        command.CommandText = """
        INSERT INTO dbo.ProjectStages (
            ProjectId, StageName, SortOrder, Status, DueAt
        )
        OUTPUT INSERTED.ProjectStageId
        SELECT ProjectId, @StageName, @SortOrder, @Status, NULL
        FROM dbo.Projects
        WHERE ProjectId = @ProjectId;
        """;

        var stageName = request.StageName.Trim();

        command.Parameters.Add("@ProjectId", SqlDbType.Int).Value = projectId;
        command.Parameters.Add("@StageName", SqlDbType.NVarChar, 150).Value = stageName;
        command.Parameters.Add("@SortOrder", SqlDbType.Int).Value = request.SortOrder;
        command.Parameters.Add("@Status", SqlDbType.TinyInt).Value = notStartedStatus;

        var result = await command.ExecuteScalarAsync(cancellationToken);

        // בלי פרויקט תואם לא נוספה שורה, ולכן OUTPUT לא החזיר מזהה.
        if (result is null)
        {
            return null;
        }

        return new ProjectStageItem(
            (int)result,
            stageName,
            request.SortOrder,
            notStartedStatus,
            DueAt: null);
    }

    /// <summary>
    /// מגדירה את השלב הנוכחי לפרויקט.
    /// מחזירה false אם הפרויקט חסר או אם השלב אינו שייך לו.
    /// </summary>
    public async Task<bool> SetCurrentStageAsync(
        int projectId,
        int projectStageId,
        CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();

        // הבדיקה והעדכון מתבצעים באותה פקודת SQL.
        // EXISTS מאפשר את העדכון רק כשהשלב המבוקש שייך לפרויקט.
        command.CommandText = """
        UPDATE p
        SET CurrentStageId = @ProjectStageId
        OUTPUT INSERTED.ProjectId
        FROM dbo.Projects AS p
        WHERE p.ProjectId = @ProjectId
          AND EXISTS (
              SELECT 1
              FROM dbo.ProjectStages AS s
              WHERE s.ProjectStageId = @ProjectStageId
                AND s.ProjectId = p.ProjectId
          );
        """;

        command.Parameters.Add("@ProjectId", SqlDbType.Int).Value = projectId;
        command.Parameters.Add("@ProjectStageId", SqlDbType.Int).Value = projectStageId;

        // OUTPUT מחזיר את מזהה הפרויקט רק אם נמצאה שורה לעדכון.
        var updatedProjectId = await command.ExecuteScalarAsync(cancellationToken);
        return updatedProjectId is int;
    }


    // מעדכנת סטטוס של שלב. כשהשלב הנוכחי מושלם, בוחרת שלב בתהליך לפי הסדר.
    // שני העדכונים נשמרים באותה עסקה. מחזירה false אם השלב חסר בפרויקט.
    public async Task<bool> UpdateStageStatusAsync(
        int projectId,
        int projectStageId,
        byte status,
        CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var transaction =
            (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;

        command.CommandText = """
        SET NOCOUNT ON;

        -- נועלים את שורת הפרויקט עד לסיום העסקה כדי לתאם עדכונים מקבילים.
        IF NOT EXISTS (
            SELECT 1
            FROM dbo.Projects WITH (UPDLOCK, HOLDLOCK)
            WHERE ProjectId = @ProjectId
        )
        BEGIN
            SELECT CAST(0 AS bit);
            RETURN;
        END;

        UPDATE dbo.ProjectStages
        SET Status = @Status
        WHERE ProjectId = @ProjectId
          AND ProjectStageId = @ProjectStageId;

        IF @@ROWCOUNT = 0
        BEGIN
            SELECT CAST(0 AS bit);
            RETURN;
        END;

        -- כשאין שלב בתהליך, תת־השאילתה מחזירה NULL.
        IF @Status = 3
        BEGIN
            UPDATE dbo.Projects
            SET CurrentStageId = (
                SELECT TOP (1) ProjectStageId
                FROM dbo.ProjectStages
                WHERE ProjectId = @ProjectId
                  AND Status = 2
                ORDER BY SortOrder, ProjectStageId
            )
            WHERE ProjectId = @ProjectId
              AND CurrentStageId = @ProjectStageId;
        END;

        SELECT CAST(1 AS bit);
        """;

        command.Parameters.Add("@ProjectId", SqlDbType.Int).Value = projectId;
        command.Parameters.Add("@ProjectStageId", SqlDbType.Int).Value = projectStageId;
        command.Parameters.Add("@Status", SqlDbType.TinyInt).Value = status;

        var result = await command.ExecuteScalarAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return result is true;
    }


    // מעדכנת את פרטי הכרטיס לפי מזהה הפרויקט.
    // מחזירה false אם לא נמצא פרויקט עם המזהה הזה.
    public async Task<bool> UpdateAsync(
        int projectId,
        UpdateProjectRequest request,
        CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = """
        UPDATE dbo.Projects
        SET ProjectName = @ProjectName,
            ClientName = @ClientName,
            ClientEmail = @ClientEmail,
            ClientPhone = @ClientPhone,
            LocationOrNote = @LocationOrNote
        OUTPUT INSERTED.ProjectId
        WHERE ProjectId = @ProjectId;
        """;

        command.Parameters.Add("@ProjectId", SqlDbType.Int).Value = projectId;
        command.Parameters.Add("@ProjectName", SqlDbType.NVarChar, 200).Value = request.ProjectName;
        command.Parameters.Add("@ClientName", SqlDbType.NVarChar, 150).Value = request.ClientName;
        command.Parameters.Add("@ClientEmail", SqlDbType.NVarChar, 254).Value = request.ClientEmail;
        command.Parameters.Add("@ClientPhone", SqlDbType.NVarChar, 32).Value = request.ClientPhone;

        // DBNull.Value שומר NULL במסד כשההערה ריקה בבקשה.
        command.Parameters.Add("@LocationOrNote", SqlDbType.NVarChar, 250).Value =
            (object?)request.LocationOrNote ?? DBNull.Value;

        // מסד הנתונים מחזיר מזהה רק כשנמצאה שורה לעדכון.
        var updatedProjectId = await command.ExecuteScalarAsync(cancellationToken);
        return updatedProjectId is int;
    }

    // מעדכנת את שם השלב, הסדר ומועד היעד.
    // מחזירה false אם השלב המבוקש לא נמצא בפרויקט.
    public async Task<bool> UpdateStageAsync(
        int projectId,
        int projectStageId,
        UpdateProjectStageRequest request,
        CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = """
        UPDATE dbo.ProjectStages
        SET StageName = @StageName,
            SortOrder = @SortOrder,
            DueAt = @DueAt
        OUTPUT INSERTED.ProjectStageId
        WHERE ProjectId = @ProjectId
          AND ProjectStageId = @ProjectStageId;
        """;

        command.Parameters.Add("@ProjectId", SqlDbType.Int).Value = projectId;
        command.Parameters.Add("@ProjectStageId", SqlDbType.Int).Value = projectStageId;
        command.Parameters.Add("@StageName", SqlDbType.NVarChar, 150).Value =
            request.StageName.Trim();
        command.Parameters.Add("@SortOrder", SqlDbType.Int).Value = request.SortOrder;

        // ממירים את מועד היעד ל־UTC לפני השמירה בעמודת datetime2.
        command.Parameters.Add("@DueAt", SqlDbType.DateTime2).Value =
            (object?)request.DueAt?.UtcDateTime ?? DBNull.Value;

        var updatedStageId = await command.ExecuteScalarAsync(cancellationToken);
        return updatedStageId is int;
    }

    // שולפת את שם הפרויקט ואת השלב הנוכחי שלו.
    // מחזירה null אם הפרויקט אינו קיים.
    public async Task<ProjectOverview?> GetOverviewAsync(
        int projectId,
        CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();

        // LEFT JOIN מחזיר את הפרויקט גם כשעדיין אין לו שלב נוכחי.
        command.CommandText = """
        SELECT p.ProjectId, p.ProjectName, p.CurrentStageId, s.StageName
        FROM dbo.Projects AS p
        LEFT JOIN dbo.ProjectStages AS s
            ON s.ProjectStageId = p.CurrentStageId
           AND s.ProjectId = p.ProjectId
        WHERE p.ProjectId = @ProjectId;
        """;

        command.Parameters.Add("@ProjectId", SqlDbType.Int).Value = projectId;

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ProjectOverview(
            reader.GetInt32(0),
            reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetInt32(2),
            reader.IsDBNull(3) ? null : reader.GetString(3));
    }
}