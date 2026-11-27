using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Папка data поруч із Program.cs: тут лежать JSON маршрутів, граф вершин і файл бази app.db
var dataDir = Path.Combine(builder.Environment.ContentRootPath, "data");
var routesDir = Path.Combine(dataDir, "routes");
var graphDir = Path.Combine(dataDir, "graph");
Directory.CreateDirectory(dataDir);

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite($"Data Source={Path.Combine(dataDir, "app.db")}"));

var app = builder.Build();

// При старті: створити БД (якщо її ще немає) і завантажити в неї маршрути з data/routes
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();
    // Якщо app.db створена до появи конструктора, таблиці SavedPlans у ній немає: додаємо її
    db.Database.ExecuteSqlRaw(@"CREATE TABLE IF NOT EXISTS ""SavedPlans"" (
        ""Id"" TEXT NOT NULL CONSTRAINT ""PK_SavedPlans"" PRIMARY KEY,
        ""Name"" TEXT NOT NULL,
        ""Json"" TEXT NOT NULL,
        ""CreatedAt"" TEXT NOT NULL)");
    RouteImporter.Import(db, routesDir);
}

app.UseDefaultFiles();   // index.html як головна сторінка
app.UseStaticFiles();    // файли з папки wwwroot

// Додаткові поля для каталогу (масив, дні, тип) беремо з повного JSON один раз після імпорту
var extras = new Dictionary<string, (string? Range, int? Days, string? RouteType)>();
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    foreach (var r in db.Routes.AsNoTracking().Select(r => new { r.Slug, r.Json }).ToList())
    {
        try
        {
            var n = JsonNode.Parse(r.Json);
            extras[r.Slug] = (
                n?["region"]?["range"]?.GetValue<string>(),
                n?["metrics"]?["days"]?.GetValue<int?>(),
                n?["route_type"]?.GetValue<string>());
        }
        catch { /* пошкоджений JSON: просто без додаткових полів */ }
    }
}

// Список маршрутів (коротка інформація)
app.MapGet("/api/routes", async (AppDbContext db) =>
{
    var list = await db.Routes
        .AsNoTracking()
        .OrderBy(r => r.Name)
        .Select(r => new { r.Slug, r.Name, r.OverallLevel, r.OverallScore, r.DistanceKm, r.ElevationGainM })
        .ToListAsync();
    return Results.Ok(list.Select(r =>
    {
        extras.TryGetValue(r.Slug, out var x);
        return new
        {
            slug = r.Slug,
            name = r.Name,
            overallLevel = r.OverallLevel,
            overallScore = r.OverallScore,
            distanceKm = r.DistanceKm,
            elevationGainM = r.ElevationGainM,
            range = x.Range,
            days = x.Days,
            routeType = x.RouteType
        };
    }));
});

// Один маршрут повністю (JSON за схемою)
app.MapGet("/api/routes/{slug}", async (string slug, AppDbContext db) =>
{
    var json = await db.Routes
        .AsNoTracking()
        .Where(r => r.Slug == slug)
        .Select(r => r.Json)
        .FirstOrDefaultAsync();
    return json is null ? Results.NotFound() : Results.Content(json, "application/json");
});

// Середні оцінки відвідувачів
app.MapGet("/api/routes/{slug}/ratings", async (string slug, AppDbContext db) =>
{
    var routeId = await db.Routes
        .Where(r => r.Slug == slug)
        .Select(r => (int?)r.Id)
        .FirstOrDefaultAsync();
    if (routeId is null) return Results.NotFound();

    var ratings = await db.Ratings
        .AsNoTracking()
        .Where(r => r.RouteId == routeId.Value)
        .ToListAsync();
    if (ratings.Count == 0)
        return Results.Ok(new RatingSummary(0, 0, 0, 0, 0));

    return Results.Ok(new RatingSummary(
        ratings.Count,
        Math.Round(ratings.Average(r => r.Scenery), 1),
        Math.Round(ratings.Average(r => r.TrailCondition), 1),
        Math.Round(ratings.Average(r => r.Crowdedness), 1),
        Math.Round(ratings.Average(r => r.SafetyFeeling), 1)));
});

// Додати оцінку
app.MapPost("/api/routes/{slug}/ratings", async (string slug, RatingInput input, AppDbContext db) =>
{
    var routeId = await db.Routes
        .Where(r => r.Slug == slug)
        .Select(r => (int?)r.Id)
        .FirstOrDefaultAsync();
    if (routeId is null) return Results.NotFound();

    var values = new[] { input.Scenery, input.TrailCondition, input.Crowdedness, input.SafetyFeeling };
    if (values.Any(v => v < 1 || v > 5))
        return Results.BadRequest(new { error = "Кожна оцінка має бути від 1 до 5." });

    db.Ratings.Add(new RatingEntity
    {
        RouteId = routeId.Value,
        Scenery = input.Scenery,
        TrailCondition = input.TrailCondition,
        Crowdedness = input.Crowdedness,
        SafetyFeeling = input.SafetyFeeling,
        CreatedAt = DateTime.UtcNow
    });
    await db.SaveChangesAsync();
    return Results.Ok(new { saved = true });
});

// Граф для конструктора: вершини й відрізки (data/graph/peaks.json і segments.json)
app.MapGet("/api/graph", () =>
{
    var peaksFile = Path.Combine(graphDir, "peaks.json");
    var segsFile = Path.Combine(graphDir, "segments.json");
    if (!File.Exists(peaksFile) || !File.Exists(segsFile))
        return Results.NotFound(new { error = "Немає файлів data/graph/peaks.json і segments.json." });

    var peaks = JsonNode.Parse(File.ReadAllText(peaksFile));
    var segs = JsonNode.Parse(File.ReadAllText(segsFile));
    var result = new JsonObject
    {
        ["nodes"] = peaks?["nodes"]?.DeepClone(),
        ["segments"] = segs?["segments"]?.DeepClone()
    };
    return Results.Content(result.ToJsonString(), "application/json");
});

// Зберегти складений маршрут і отримати короткий код для посилання
app.MapPost("/api/plans", async (PlanInput input, AppDbContext db) =>
{
    var json = input.Plan.GetRawText();
    if (json.Length > 200_000)
        return Results.BadRequest(new { error = "Маршрут завеликий." });

    var name = (input.Name ?? "").Trim();
    if (name.Length > 100) name = name[..100];

    var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
    db.SavedPlans.Add(new SavedPlanEntity
    {
        Id = id,
        Name = name,
        Json = json,
        CreatedAt = DateTime.UtcNow
    });
    await db.SaveChangesAsync();
    return Results.Ok(new { id });
});

// Відкрити збережений маршрут
app.MapGet("/api/plans/{id}", async (string id, AppDbContext db) =>
{
    var p = await db.SavedPlans.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
    if (p is null) return Results.NotFound();
    var obj = new JsonObject
    {
        ["id"] = p.Id,
        ["name"] = p.Name,
        ["createdAt"] = p.CreatedAt.ToString("o"),
        ["plan"] = JsonNode.Parse(p.Json)
    };
    return Results.Content(obj.ToJsonString(), "application/json");
});

app.Run();
