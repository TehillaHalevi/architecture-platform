using ArchitecturePlatform.Api.Data;
using Microsoft.Data.SqlClient;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();

// מאפשר לבקרים לקבל את מחלקת הגישה לנתונים.
builder.Services.AddScoped<ProjectRepository>();
builder.Services.AddScoped<SketchRepository>();
builder.Services.AddScoped<ApprovalRepository>();
builder.Services.AddOpenApi();

// רושמים שירותי הזדהות וקובעים שה־cookie הוא ברירת המחדל לזיהוי משתמש בבקשות הבאות.
builder.Services
    .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)

    // מאפשר לשרת להנפיק cookie אחרי התחברות מוצלחת ולזהות אותו בבקשות הבאות.
    .AddCookie()

    // רושמים את Google כספק ההזדהות החיצוני של הפורטל.
    .AddGoogle(options =>
    {
        // מזהה ה־OAuth Client שיצרת ב־Google, ונקרא מהגדרות הפרויקט.
        options.ClientId = builder.Configuration["Authentication:Google:ClientId"] ?? "";

        // מפתח סודי של השרת מול Google. בפיתוח הוא נשמר ב־User Secrets.
        options.ClientSecret = builder.Configuration["Authentication:Google:ClientSecret"] ?? "";
    });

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

// רושמים את נתיבי בדיקת ההתחברות רק כשהשרת רץ בסביבת Development.
if (app.Environment.IsDevelopment())
{
    // פתיחת הנתיב בדפדפן מתחילה את תהליך הכניסה עם Google.
    // Challenge מפעיל את ספק ההזדהות Google שרשמנו ב־AddGoogle.
    app.MapGet("/auth/google", () => Results.Challenge(
        // זו הכתובת שהשרת יפתח אחרי שסיים לטפל בהתחברות.
        new AuthenticationProperties { RedirectUri = "/api/me" },
        [GoogleDefaults.AuthenticationScheme]));

    // ASP.NET Core מספק את user, שמייצג את זהות המשתמש בבקשה הנוכחית.
    // בבקשות שאחרי הכניסה, הזהות משוחזרת מעוגיית ההתחברות.
    app.MapGet("/api/me", (ClaimsPrincipal user) =>
        // משתמש מזוהה מקבל 200 עם שם ואימייל. ללא התחברות מוחזר 401.
        user.Identity?.IsAuthenticated == true
            ? Results.Ok(new
            {
                name = user.Identity.Name,

                // קוראים את האימייל מתוך פרטי הזהות. אם הוא חסר, יוחזר null.
                email = user.FindFirstValue(ClaimTypes.Email)
            })
            : Results.Unauthorized());
}

app.Run();
