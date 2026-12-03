using System.Data;
using Microsoft.Data.SqlClient;

namespace ArchitecturePlatform.Api.Data;

// מקשרת בין מזהה החשבון הקבוע של Google למשתמש הרשום בפורטל.
public sealed class UserRepository(IConfiguration configuration)
{
    // מחפשת את מזהה המשתמש בפורטל לפי GoogleSubject.
    // מחזירה null אם החשבון עדיין אינו מקושר למשתמש.
    public async Task<int?> FindUserIdByGoogleSubjectAsync(
        string googleSubject,
        CancellationToken cancellationToken)
    {
        var connectionString = configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT UserId
            FROM dbo.Users
            WHERE GoogleSubject = @GoogleSubject;
            """;

        // מעבירים את מזהה Google כפרמטר SQL באורך שהוגדר לעמודה.
        command.Parameters.Add("@GoogleSubject", SqlDbType.NVarChar, 255).Value =
            googleSubject;

        // השאילתה מחזירה מזהה יחיד או null כשאין שורה מתאימה.
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is int userId ? userId : null;
    }
}
