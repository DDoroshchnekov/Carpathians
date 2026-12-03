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

// Таблиця Peaks: каталог вершин (data/peaks/peaks-catalog.json)
public class PeakEntity
{
    public int Id { get; set; }
    public string Slug { get; set; } = "";
    public string Name { get; set; } = "";
    public int ElevationM { get; set; }
    public string Massif { get; set; } = "";
    public string? NearestSettlement { get; set; }
    public double? Lat { get; set; }
    public double? Lon { get; set; }
    public string? Note { get; set; }
    public string? Extra { get; set; }   // додаткові дані (JSON): англ. назва, Вікіпедія, відносна висота тощо
}

// Таблиця Places: джерела, хижі, водоспади, перевали, парковки, місця відпочинку тощо
public class PlaceEntity
{
    public int Id { get; set; }
    public string Slug { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? Name { get; set; }
    public int? ElevationM { get; set; }
    public double Lat { get; set; }
    public double Lon { get; set; }
    public string? Note { get; set; }
    public bool Confirmed { get; set; } = true;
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

// Користувач сайту (реєстрація за e-mail + пароль; пароль зберігається лише як PBKDF2-хеш)
public class UserEntity
{
    public int Id { get; set; }
    public string Email { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string? DisplayName { get; set; }
    public DateTime CreatedAt { get; set; }
}

// Особистий маршрут користувача: бачить і змінює лише власник
public class UserRouteEntity
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Name { get; set; } = "";
    public string? Note { get; set; }
    public string Json { get; set; } = "";          // GeoJSON Feature (MultiLineString) + властивості
    public double Km { get; set; }
    public DateTime CreatedAt { get; set; }
}

// Позначка «пройдено» (один запис на користувача й маршрут)
public class DoneRouteEntity
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Slug { get; set; } = "";
    public string DoneAt { get; set; } = "";        // дата yyyy-MM-dd
    public string? Note { get; set; }
}

// Відгук користувача: чотири оцінки + текст (один на користувача й маршрут)
public class ReviewEntity
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public string Slug { get; set; } = "";
    public int Scenery { get; set; }
    public int TrailCondition { get; set; }
    public int Crowdedness { get; set; }
    public int SafetyFeeling { get; set; }
    public string? Text { get; set; }
    public DateTime CreatedAt { get; set; }
}

// ---------- Контекст бази даних ----------

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<RouteEntity> Routes => Set<RouteEntity>();
    public DbSet<PeakEntity> Peaks => Set<PeakEntity>();
    public DbSet<PlaceEntity> Places => Set<PlaceEntity>();
    public DbSet<RatingEntity> Ratings => Set<RatingEntity>();
    public DbSet<SavedPlanEntity> SavedPlans => Set<SavedPlanEntity>();
    public DbSet<UserEntity> Users => Set<UserEntity>();
    public DbSet<UserRouteEntity> UserRoutes => Set<UserRouteEntity>();
    public DbSet<DoneRouteEntity> DoneRoutes => Set<DoneRouteEntity>();
    public DbSet<ReviewEntity> Reviews => Set<ReviewEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<RouteEntity>().HasIndex(r => r.Slug).IsUnique();
        modelBuilder.Entity<PeakEntity>().HasIndex(p => p.Slug).IsUnique();
        modelBuilder.Entity<PlaceEntity>().HasIndex(p => p.Slug).IsUnique();
        modelBuilder.Entity<SavedPlanEntity>().HasKey(p => p.Id);
        modelBuilder.Entity<UserEntity>().HasIndex(u => u.Email).IsUnique();
        modelBuilder.Entity<UserRouteEntity>().HasIndex(r => r.UserId);
        modelBuilder.Entity<DoneRouteEntity>().HasIndex(r => new { r.UserId, r.Slug }).IsUnique();
        modelBuilder.Entity<ReviewEntity>().HasIndex(r => new { r.UserId, r.Slug }).IsUnique();
    }
}

// ---------- Імпорт маршрутів із JSON-файлів у БД ----------

public static class RouteImporter
{
    // Для кожного файлу з data/routes створює або оновлює маршрут у БД (за slug)
    public static void Import(AppDbContext db, string routesDir)
    {
        if (!Directory.Exists(routesDir)) return;

        var seen = new HashSet<string>();
        foreach (var file in Directory.GetFiles(routesDir, "*.json", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            var node = JsonNode.Parse(text);
            var slug = node?["slug"]?.GetValue<string>();
            if (node is null || string.IsNullOrWhiteSpace(slug)) continue;

            seen.Add(slug);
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

        // Маршрути, файлів яких у data/routes більше немає, прибираємо з БД
        // (але якщо в папці не знайдено жодного файлу — нічого не видаляємо, щоб не обнулити каталог через помилку з папкою)
        if (seen.Count > 0)
            db.Routes.RemoveRange(db.Routes.Where(r => !seen.Contains(r.Slug)).ToList());
        db.SaveChanges();
    }
}

// ---------- Імпорт вершин із data/peaks/peaks-catalog.json ----------

public static class PeakImporter
{
    public static void Import(AppDbContext db, string file)
    {
        if (!File.Exists(file)) return;
        var root = JsonNode.Parse(File.ReadAllText(file));
        var arr = root?["peaks"]?.AsArray();
        if (arr is null) return;

        var seen = new HashSet<string>();
        foreach (var node in arr)
        {
            var slug = node?["id"]?.GetValue<string>();
            if (node is null || string.IsNullOrWhiteSpace(slug)) continue;
            seen.Add(slug);

            var entity = db.Peaks.FirstOrDefault(p => p.Slug == slug);
            if (entity is null)
            {
                entity = new PeakEntity { Slug = slug };
                db.Peaks.Add(entity);
            }
            entity.Name = node["name"]?.GetValue<string>() ?? slug;
            entity.ElevationM = node["elevation_m"]?.GetValue<int>() ?? 0;
            entity.Massif = node["massif"]?.GetValue<string>() ?? "";
            entity.NearestSettlement = node["nearest_settlement"]?.GetValue<string>();
            entity.Lat = node["coordinates"]?["lat"]?.GetValue<double>();
            entity.Lon = node["coordinates"]?["lon"]?.GetValue<double>();
            entity.Note = node["note"]?.GetValue<string>();
            entity.Extra = node["extra"]?.ToJsonString();
        }
        // Вершини, яких уже немає в каталозі (наприклад, дублікати), прибираємо з БД
        db.Peaks.RemoveRange(db.Peaks.Where(p => !seen.Contains(p.Slug)).ToList());
        db.SaveChanges();
    }
}

// ---------- Імпорт місць із data/peaks/places-catalog.json ----------

public static class PlaceImporter
{
    public static void Import(AppDbContext db, string file)
    {
        if (!File.Exists(file)) return;
        var arr = JsonNode.Parse(File.ReadAllText(file))?["places"]?.AsArray();
        if (arr is null) return;

        var existing = db.Places.ToDictionary(p => p.Slug);
        var keep = new HashSet<string>();
        foreach (var node in arr)
        {
            var slug = node?["id"]?.GetValue<string>();
            var lat = node?["coordinates"]?["lat"]?.GetValue<double>();
            var lon = node?["coordinates"]?["lon"]?.GetValue<double>();
            if (node is null || string.IsNullOrWhiteSpace(slug) || lat is null || lon is null) continue;
            keep.Add(slug);

            if (!existing.TryGetValue(slug, out var e))
            {
                e = new PlaceEntity { Slug = slug };
                db.Places.Add(e);
                existing[slug] = e;
            }
            e.Kind = node["kind"]?.GetValue<string>() ?? "";
            e.Name = node["name"]?.GetValue<string>();
            e.ElevationM = node["elevation_m"]?.GetValue<int>();
            e.Lat = lat.Value;
            e.Lon = lon.Value;
            e.Note = node["note"]?.GetValue<string>();
            e.Confirmed = node["confirmed"]?.GetValue<bool>() ?? true;
        }
        // прибрати місця, яких уже немає у файлі (наприклад після суворішого відбору)
        db.Places.RemoveRange(existing.Values.Where(e => !keep.Contains(e.Slug)));
        db.SaveChanges();
    }
}

// ---------- Моделі запитів і відповідей API ----------

public record RatingInput(int Scenery, int TrailCondition, int Crowdedness, int SafetyFeeling);
public record RatingSummary(int Count, double Scenery, double TrailCondition, double Crowdedness, double SafetyFeeling);
public record RouteExtra(string? Range, int? Days, string? RouteType, string? TargetName, double? TargetElev, (double Lat, double Lon)? Summit);
public record PlaceDto(string Slug, string Kind, string? Name, int? ElevationM, double Lat, double Lon, string? Note, bool Confirmed);
public record PlanInput(string? Name, JsonElement Plan);
public record AuthInput(string? Email, string? Password, string? Name);
public record MyRouteInput(string? Name, string? Note, JsonElement Feature, string? PlanId);
public record DoneInput(string? Date, string? Note);
public record ReviewInput(int Scenery, int TrailCondition, int Crowdedness, int SafetyFeeling, string? Text);
