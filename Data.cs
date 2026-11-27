using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

// ---------- Сутності (таблиці) ----------

// Таблиця Routes: ключові поля для пошуку й фільтрів + повний JSON маршруту
public class RouteEntity
{
    public int Id { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public string OverallLevel { get; set; } = "";
    public double OverallScore { get; set; }
    public double DistanceKm { get; set; }
    public int ElevationGainM { get; set; }
    public double DurationMinHours { get; set; }
    public double DurationMaxHours { get; set; }
    public string Json { get; set; } = "";          // повний опис маршруту за схемою

    public List<RatingEntity> Ratings { get; set; } = new();
}

// Таблиця Ratings: оцінки відвідувачів (багато оцінок на один маршрут)
public class RatingEntity
{
    public int Id { get; set; }
    public int RouteId { get; set; }
    public RouteEntity? Route { get; set; }
    public int Scenery { get; set; }
    public int TrailCondition { get; set; }
    public int Crowdedness { get; set; }
    public int SafetyFeeling { get; set; }
    public DateTime CreatedAt { get; set; }
}

// Таблиця SavedPlans: маршрути, які користувачі склали в конструкторі
public class SavedPlanEntity
{
    public string Id { get; set; } = "";            // короткий код для посилання
    public string Name { get; set; } = "";
    public string Json { get; set; } = "";          // результат планування (вибір, параметри, маршрути)
    public DateTime CreatedAt { get; set; }
}

// ---------- Контекст бази даних ----------

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<RouteEntity> Routes => Set<RouteEntity>();
    public DbSet<RatingEntity> Ratings => Set<RatingEntity>();
    public DbSet<SavedPlanEntity> SavedPlans => Set<SavedPlanEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RouteEntity>().HasIndex(r => r.Slug).IsUnique();
        modelBuilder.Entity<SavedPlanEntity>().HasKey(p => p.Id);
    }
}

// ---------- Імпорт маршрутів із JSON-файлів у БД ----------

public static class RouteImporter
{
    // Для кожного файлу з data/routes створює або оновлює маршрут у БД (за slug)
    public static void Import(AppDbContext db, string routesDir)
    {
        if (!Directory.Exists(routesDir)) return;

        foreach (var file in Directory.GetFiles(routesDir, "*.json"))
        {
            var text = File.ReadAllText(file);
            var node = JsonNode.Parse(text);
            var slug = node?["slug"]?.GetValue<string>();
            if (node is null || string.IsNullOrWhiteSpace(slug)) continue;

            var entity = db.Routes.FirstOrDefault(r => r.Slug == slug);
            if (entity is null)
            {
                entity = new RouteEntity { Slug = slug };
                db.Routes.Add(entity);
            }

            entity.Name = node["name"]?.GetValue<string>() ?? slug;
            entity.OverallLevel = node["difficulty"]?["overall_level"]?.GetValue<string>() ?? "";
            entity.OverallScore = node["difficulty"]?["overall_score"]?.GetValue<double>() ?? 0;
            entity.DistanceKm = node["metrics"]?["distance_km"]?.GetValue<double>() ?? 0;
            entity.ElevationGainM = node["metrics"]?["elevation_gain_m"]?.GetValue<int>() ?? 0;
            entity.DurationMinHours = node["metrics"]?["duration_hours"]?["min"]?.GetValue<double>() ?? 0;
            entity.DurationMaxHours = node["metrics"]?["duration_hours"]?["max"]?.GetValue<double>() ?? 0;
            entity.Json = text;
        }

        db.SaveChanges();
    }
}

// ---------- Моделі запитів і відповідей API ----------

public record RatingInput(int Scenery, int TrailCondition, int Crowdedness, int SafetyFeeling);
public record RatingSummary(int Count, double Scenery, double TrailCondition, double Crowdedness, double SafetyFeeling);
public record PlanInput(string? Name, JsonElement Plan);
