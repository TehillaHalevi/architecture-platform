using ArchitecturePlatform.Api.Data;
using Microsoft.Data.SqlClient;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();

// מאפשר לבקרים לקבל את מחלקת הגישה לנתונים.
builder.Services.AddScoped<ProjectRepository>();
builder.Services.AddScoped<SketchRepository>();
builder.Services.AddScoped<ApprovalRepository>();
builder.Services.AddOpenApi();

var app = builder.Build();

app.UseHttpsRedirection();
app.UseAuthorization();

// רושם את נתיבי הפרויקטים שמוגדרים ב־ProjectsController.
app.MapControllers();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();

    // בודק את החיבור ל־SQL Server ומחזיר את שם המסד.
    app.MapGet("/debug/database", async (CancellationToken cancellationToken) =>
    {
        var connectionString = app.Configuration.GetConnectionString("PilotDatabase")
            ?? throw new InvalidOperationException("PilotDatabase is not configured.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT DB_NAME()";

        var databaseName = await command.ExecuteScalarAsync(cancellationToken);
        return Results.Ok(new { databaseName });
    });
}

app.Run();
