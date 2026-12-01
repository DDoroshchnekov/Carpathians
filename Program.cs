using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Net;
using System.Xml.Linq;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

// ContentRoot = папка зі збіркою (де лежить wwwroot), а не поточна папка процесу: так службі з будь-яким WorkingDirectory знайти сайт
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });

// Папка з даними: на сервері її задає змінна APP_DATA (маршрути, граф, треки, SQLite app.db),
// локально, якщо змінної немає, береться папка data поруч із програмою
var dataDir = Environment.GetEnvironmentVariable("APP_DATA");
if (string.IsNullOrWhiteSpace(dataDir)) dataDir = Path.Combine(builder.Environment.ContentRootPath, "data");
var routesDir = Path.Combine(dataDir, "routes");
var graphDir = Path.Combine(dataDir, "graph");
Directory.CreateDirectory(dataDir);

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite($"Data Source={Path.Combine(dataDir, "app.db")}"));

builder.Services.AddMemoryCache();
builder.Services.AddHttpClient();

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
    // Таблиця вершин (теж додається, якщо app.db створена раніше)
    db.Database.ExecuteSqlRaw(@"CREATE TABLE IF NOT EXISTS ""Peaks"" (
        ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_Peaks"" PRIMARY KEY AUTOINCREMENT,
        ""Slug"" TEXT NOT NULL,
        ""Name"" TEXT NOT NULL,
        ""ElevationM"" INTEGER NOT NULL,
        ""Massif"" TEXT NOT NULL,
        ""NearestSettlement"" TEXT NULL,
        ""Lat"" REAL NULL,
        ""Lon"" REAL NULL,
        ""Note"" TEXT NULL,
        ""Extra"" TEXT NULL)");
    // Якщо таблиця Peaks створена раніше без колонки Extra, додаємо її
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""Peaks"" ADD COLUMN ""Extra"" TEXT NULL"); } catch { /* колонка вже є */ }
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_Peaks_Slug"" ON ""Peaks"" (""Slug"")");
    db.Database.ExecuteSqlRaw(@"CREATE TABLE IF NOT EXISTS ""Places"" (
        ""Id"" INTEGER NOT NULL CONSTRAINT ""PK_Places"" PRIMARY KEY AUTOINCREMENT,
        ""Slug"" TEXT NOT NULL,
        ""Kind"" TEXT NOT NULL,
        ""Name"" TEXT NULL,
        ""ElevationM"" INTEGER NULL,
        ""Lat"" REAL NOT NULL,
        ""Lon"" REAL NOT NULL,
        ""Note"" TEXT NULL,
        ""Confirmed"" INTEGER NOT NULL DEFAULT 1)");
    // Якщо таблиця Places створена раніше без колонки Confirmed, додаємо її
    try { db.Database.ExecuteSqlRaw(@"ALTER TABLE ""Places"" ADD COLUMN ""Confirmed"" INTEGER NOT NULL DEFAULT 1"); } catch { /* колонка вже є */ }
    db.Database.ExecuteSqlRaw(@"CREATE UNIQUE INDEX IF NOT EXISTS ""IX_Places_Slug"" ON ""Places"" (""Slug"")");
    RouteImporter.Import(db, routesDir);
    PeakImporter.Import(db, Path.Combine(dataDir, "peaks", "peaks-catalog.json"));
    PlaceImporter.Import(db, Path.Combine(dataDir, "peaks", "places-catalog.json"));
}

app.UseDefaultFiles();   // index.html як головна сторінка
app.UseStaticFiles();    // файли з папки wwwroot

// /admin/ відкриває той самий сайт (редактор треків: /admin/#editor/<slug>); пароль на цей шлях і на POST /api/tracks ставить сервер
app.MapGet("/admin", () => Results.Redirect("/admin/"));
app.MapGet("/admin/{**rest}", () =>
{
    var index = Path.Combine(app.Environment.WebRootPath ?? "", "index.html");
    return File.Exists(index) ? Results.File(File.ReadAllBytes(index), "text/html; charset=utf-8") : Results.NotFound();
});

// Додаткові поля для каталогу (масив, дні, тип, цільова вершина) беремо з повного JSON один раз після імпорту
var extras = new Dictionary<string, RouteExtra>();
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    foreach (var r in db.Routes.AsNoTracking().Select(r => new { r.Slug, r.Json }).ToList())
    {
        try
        {
            var n = JsonNode.Parse(r.Json);
            extras[r.Slug] = new RouteExtra(
                n?["region"]?["range"]?.GetValue<string>(),
                n?["metrics"]?["days"]?.GetValue<int>(),
                n?["route_type"]?.GetValue<string>(),
                n?["target_peak"]?["name"]?.GetValue<string>(),
                n?["target_peak"]?["elevation_m"]?.GetValue<double>(),
                FindSummit(n));
        }
        catch { /* пошкоджений JSON: просто без додаткових полів */ }
    }
}

// Усі місця тримаємо в пам'яті (їх кілька тисяч), щоб швидко фільтрувати й шукати за українськими літерами
List<PlaceDto> placesCache;
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    placesCache = db.Places.AsNoTracking().ToList()
        .Select(p => new PlaceDto(p.Slug, p.Kind, p.Name, p.ElevationM, p.Lat, p.Lon, p.Note, p.Confirmed)).ToList();
}

static double DistKm(double lat1, double lon1, double lat2, double lon2)
{
    const double r = 6371.0;
    double dLat = (lat2 - lat1) * Math.PI / 180, dLon = (lon2 - lon1) * Math.PI / 180;
    double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
               Math.Cos(lat1 * Math.PI / 180) * Math.Cos(lat2 * Math.PI / 180) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
    return 2 * r * Math.Asin(Math.Sqrt(a));
}

// Зв'язок маршрут -> вершина (за назвою цільової вершини; висота має сходитися ±40 м,
// а якщо висоти в маршруті немає, назва вершини в каталозі має бути унікальною)
var peakRoutes = new Dictionary<string, List<string>>();   // slug вершини -> slug-и маршрутів
var routePeak = new Dictionary<string, string>();          // slug маршруту -> slug вершини
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var allPeaks = db.Peaks.AsNoTracking().Select(p => new { p.Slug, p.Name, p.ElevationM }).ToList();
    var nameCount = allPeaks.GroupBy(p => NormName(p.Name)).ToDictionary(g => g.Key, g => g.Count());
    foreach (var (routeSlug, x) in extras)
    {
        if (x.TargetName is null) continue;
        var key = NormName(x.TargetName);
        var found = allPeaks.Where(p => NormName(p.Name) == key &&
                (x.TargetElev is null ? nameCount[key] == 1 : Math.Abs(x.TargetElev.Value - p.ElevationM) <= 40))
            .OrderBy(p => x.TargetElev is null ? 0 : Math.Abs(x.TargetElev.Value - p.ElevationM))
            .FirstOrDefault();
        if (found is null) continue;
        routePeak[routeSlug] = found.Slug;
        if (!peakRoutes.TryGetValue(found.Slug, out var list)) peakRoutes[found.Slug] = list = new List<string>();
        list.Add(routeSlug);
    }
}

// Назва вершини для порівняння: без дужок, нижній регістр, ґ = г
static string NormName(string s) =>
    Regex.Replace(s, @"\s*\(.*?\)", "").Trim().ToLowerInvariant().Replace('ґ', 'г');

// Координати вершини маршруту: перша точка summit/peak з координатами
static (double Lat, double Lon)? FindSummit(JsonNode? n)
{
    foreach (var key in new[] { "waypoints", "points_of_interest" })
    {
        var arr = n?[key]?.AsArray();
        if (arr is null) continue;
        foreach (var w in arr)
        {
            var type = w?["type"]?.GetValue<string>();
            var lat = w?["coordinates"]?["lat"]?.GetValue<double>();
            var lon = w?["coordinates"]?["lon"]?.GetValue<double>();
            if ((type == "summit" || type == "peak") && lat is not null && lon is not null)
                return (lat.Value, lon.Value);
        }
    }
    return null;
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
        x ??= new RouteExtra(null, null, null, null, null, null);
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
            routeType = x.RouteType,
            peak = x.TargetName
        };
    }));
});

// Каталог вершин
app.MapGet("/api/peaks", async (AppDbContext db) =>
{
    var list = await db.Peaks
        .AsNoTracking()
        .OrderByDescending(p => p.ElevationM)
        .Select(p => new
        {
            slug = p.Slug,
            name = p.Name,
            elevationM = p.ElevationM,
            massif = p.Massif,
            nearestSettlement = p.NearestSettlement
        })
        .ToListAsync();
    return Results.Ok(list);
});

// Одна вершина: дані + наші маршрути, що ведуть на неї
app.MapGet("/api/peaks/{slug}", async (string slug, AppDbContext db) =>
{
    var p = await db.Peaks.AsNoTracking().FirstOrDefaultAsync(x => x.Slug == slug);
    if (p is null) return Results.NotFound();

    var key = NormName(p.Name);
    var sameName = (await db.Peaks.AsNoTracking().Select(x => x.Name).ToListAsync())
        .Count(n => NormName(n) == key);
    var routes = await db.Routes.AsNoTracking().OrderBy(r => r.Name)
        .Select(r => new { r.Slug, r.Name, r.OverallLevel, r.OverallScore, r.DistanceKm, r.ElevationGainM })
        .ToListAsync();

    // Збіг за назвою; висота має сходитися (±40 м), а якщо її в маршруті немає, назва має бути унікальною
    var linked = routes.Where(r =>
        extras.TryGetValue(r.Slug, out var x) && x.TargetName is not null && NormName(x.TargetName) == key &&
        (x.TargetElev is null ? sameName == 1 : Math.Abs(x.TargetElev.Value - p.ElevationM) <= 40))
        .Select(r => new
        {
            slug = r.Slug, name = r.Name, overallLevel = r.OverallLevel, overallScore = r.OverallScore,
            distanceKm = r.DistanceKm, elevationGainM = r.ElevationGainM
        }).ToList();

    // Місця поруч (лише підтверджені, до 4 км)
    object nearbyPlaces = Array.Empty<object>();
    if (p.Lat is not null && p.Lon is not null)
    {
        // усі місця до 4 км: і з назвою, і без (confirmed = false)
        nearbyPlaces = placesCache
            .Select(x => new { slug = x.Slug, kind = x.Kind, name = x.Name, confirmed = x.Confirmed, lat = x.Lat, lon = x.Lon,
                distanceKm = Math.Round(DistKm(p.Lat.Value, p.Lon.Value, x.Lat, x.Lon), 1) })
            .Where(x => x.distanceKm <= 4).OrderBy(x => x.distanceKm).Take(150).ToList();
    }

    return Results.Ok(new
    {
        slug = p.Slug, name = p.Name, elevationM = p.ElevationM, massif = p.Massif,
        nearestSettlement = p.NearestSettlement, lat = p.Lat, lon = p.Lon, note = p.Note,
        extra = p.Extra is null ? null : JsonNode.Parse(p.Extra),
        nearbyPlaces,
        routes = linked
    });
});

// Прогноз погоди (Open-Meteo, без ключа). Сервер кешує відповідь на 30 хвилин,
// тому прогноз оновлюється сам, а зовнішній сервіс не перевантажується.
app.MapGet("/api/weather", async (double lat, double lon, double? elev, IHttpClientFactory factory, IMemoryCache cache) =>
{
    if (lat < 47.5 || lat > 49.8 || lon < 21.5 || lon > 26.5)
        return Results.BadRequest(new { error = "Координати поза межами Карпат." });

    var inv = CultureInfo.InvariantCulture;
    var latR = Math.Round(lat, 2).ToString("F2", inv);
    var lonR = Math.Round(lon, 2).ToString("F2", inv);
    int? elevR = elev is null ? null : (int)Math.Round(elev.Value / 50.0) * 50;
    var cacheKey = $"weather:{latR}:{lonR}:{elevR}";

    if (cache.TryGetValue(cacheKey, out string? cached) && cached is not null)
        return Results.Content(cached, "application/json");

    var url = "https://api.open-meteo.com/v1/forecast?latitude=" + latR + "&longitude=" + lonR +
        (elevR is null ? "" : "&elevation=" + elevR.Value.ToString(inv)) +
        "&current=temperature_2m,apparent_temperature,precipitation,weather_code,wind_speed_10m,wind_gusts_10m" +
        "&daily=weather_code,temperature_2m_max,temperature_2m_min,precipitation_sum,wind_speed_10m_max,wind_gusts_10m_max" +
        "&wind_speed_unit=ms&timezone=Europe%2FKyiv&forecast_days=5";
    try
    {
        var http = factory.CreateClient();
        http.Timeout = TimeSpan.FromSeconds(10);
        var json = await http.GetStringAsync(url);
        cache.Set(cacheKey, json, TimeSpan.FromMinutes(30));
        return Results.Content(json, "application/json");
    }
    catch
    {
        return Results.Json(new { error = "Не вдалося отримати прогноз." }, statusCode: 502);
    }
});

// Дані для карти: вершини й місця у вигляді GeoJSON
// ---------- Треки маршрутів: data/tracks/<slug>.gpx або <slug>.geojson ----------
// Назва файлу = slug маршруту. Треки читаються при старті сервера.
var tracks = new Dictionary<string, List<List<double[]>>>();     // slug -> сегменти [[lon,lat],...]
var tracksDir = Path.Combine(dataDir, "tracks");
Directory.CreateDirectory(tracksDir);
{
    static List<List<double[]>> ReadGpx(string file)
    {
        var doc = XDocument.Load(file);
        var segs = new List<List<double[]>>();
        foreach (var seg in doc.Descendants().Where(e => e.Name.LocalName == "trkseg" || e.Name.LocalName == "rte"))
        {
            var pts = new List<double[]>();
            foreach (var p in seg.Elements().Where(e => e.Name.LocalName == "trkpt" || e.Name.LocalName == "rtept"))
                if (double.TryParse((string?)p.Attribute("lat"), NumberStyles.Float, CultureInfo.InvariantCulture, out var la) &&
                    double.TryParse((string?)p.Attribute("lon"), NumberStyles.Float, CultureInfo.InvariantCulture, out var lo))
                    pts.Add(new[] { lo, la });
            if (pts.Count > 1) segs.Add(pts);
        }
        return segs;
    }
    static void CollectLines(JsonNode? n, List<List<double[]>> segs)
    {
        if (n is null) return;
        var type = n["type"]?.GetValue<string>();
        if (type == "FeatureCollection") { foreach (var f in n["features"]!.AsArray()) CollectLines(f, segs); }
        else if (type == "Feature") CollectLines(n["geometry"], segs);
        else if (type == "LineString") segs.Add(ToPts(n["coordinates"]!.AsArray()));
        else if (type == "MultiLineString") { foreach (var l in n["coordinates"]!.AsArray()) segs.Add(ToPts(l!.AsArray())); }
    }
    static List<double[]> ToPts(JsonArray arr) =>
        arr.Select(p => new[] { p![0]!.GetValue<double>(), p[1]!.GetValue<double>() }).ToList();
    // Проріджуємо до ~1500 точок на трек, щоб карта не гальмувала
    static List<double[]> Thin(List<double[]> pts)
    {
        if (pts.Count <= 1500) return pts;
        int step = (int)Math.Ceiling(pts.Count / 1500.0);
        var r = pts.Where((_, i) => i % step == 0).ToList();
        if (r[^1] != pts[^1]) r.Add(pts[^1]);
        return r;
    }

    foreach (var file in Directory.GetFiles(tracksDir))
    {
        var ext = Path.GetExtension(file).ToLowerInvariant();
        var slug = Path.GetFileNameWithoutExtension(file);
        try
        {
            List<List<double[]>> segs;
            if (ext == ".gpx") segs = ReadGpx(file);
            else if (ext == ".geojson" || ext == ".json") { segs = new(); CollectLines(JsonNode.Parse(File.ReadAllText(file)), segs); }
            else continue;
            segs = segs.Select(Thin).Where(s => s.Count > 1).ToList();
            if (segs.Count > 0) tracks[slug] = segs;
        }
        catch (Exception ex) { Console.WriteLine($"Трек {Path.GetFileName(file)} не прочитано: {ex.Message}"); }
    }
    Console.WriteLine($"Треків маршрутів: {tracks.Count}");
}

double TrackKm(List<List<double[]>> segs) =>
    segs.Sum(s => s.Zip(s.Skip(1), (a, b) => DistKm(a[1], a[0], b[1], b[0])).Sum());

object TrackFeature(string slug, string name, string level)
{
    var segs = tracks[slug];
    return new
    {
        type = "Feature",
        properties = new { slug, name, level, trackKm = Math.Round(TrackKm(segs), 1) },
        geometry = new { type = "MultiLineString", coordinates = segs }
    };
}

// Марковані стежки з OpenStreetMap (data/trails/osm-trails.geojson) — окремий шар для карти
var trailsFile = Path.Combine(dataDir, "trails", "osm-trails.geojson");
app.MapGet("/api/trails", () =>
    File.Exists(trailsFile) ? Results.File(File.ReadAllBytes(trailsFile), "application/geo+json") : Results.NotFound());

// Уся мережа стежок і путівців OSM (спрощена, ~7 МБ): data/trails/paths-network.json
var pathsFile = Path.Combine(dataDir, "trails", "paths-network.json");
app.MapGet("/api/paths", () =>
    File.Exists(pathsFile) ? Results.File(File.ReadAllBytes(pathsFile), "application/json") : Results.NotFound());

var routeTrailsFile = Path.Combine(dataDir, "trails", "route-trails.json");
app.MapGet("/api/route-trails", () =>
    File.Exists(routeTrailsFile) ? Results.File(File.ReadAllBytes(routeTrailsFile), "application/json") : Results.NotFound());

var routeStartsFile = Path.Combine(dataDir, "trails", "route-starts.json");
app.MapGet("/api/route-starts", () =>
    File.Exists(routeStartsFile) ? Results.File(File.ReadAllBytes(routeStartsFile), "application/json") : Results.NotFound());

var routePointsFile = Path.Combine(dataDir, "trails", "route-points.json");
app.MapGet("/api/route-points", () =>
    File.Exists(routePointsFile) ? Results.File(File.ReadAllBytes(routePointsFile), "application/json") : Results.NotFound());

// Усі треки одним GeoJSON (для великої карти)
app.MapGet("/api/tracks", async (AppDbContext db) =>
{
    var info = await db.Routes.AsNoTracking().Select(r => new { r.Slug, r.Name, r.OverallLevel }).ToListAsync();
    var features = info.Where(r => tracks.ContainsKey(r.Slug)).Select(r => TrackFeature(r.Slug, r.Name, r.OverallLevel)).ToList();
    return Results.Ok(new { type = "FeatureCollection", features });
});

// Збереження треку з редактора: пишемо у data/tracks/<slug>.geojson. Запит приходить через проксі сервера (для застосунку це loopback),
// а захищає цей шлях пароль адмінки на проксі. Без проксі (локально) працює лише з localhost.
app.MapPost("/api/tracks/{slug}", async (string slug, HttpContext ctx, AppDbContext db) =>
{
    if (ctx.Connection.RemoteIpAddress is null || !IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress))
        return Results.StatusCode(403);
    if (!Regex.IsMatch(slug, "^[a-z0-9-]+$") || !await db.Routes.AnyAsync(r => r.Slug == slug))
        return Results.NotFound();
    string body;
    using (var reader = new StreamReader(ctx.Request.Body)) body = await reader.ReadToEndAsync();
    JsonNode? geom;
    try { geom = JsonNode.Parse(body)?["geometry"]; } catch { return Results.BadRequest("Некоректний JSON"); }
    var lines = new List<List<double[]>>();
    var type = geom?["type"]?.GetValue<string>();
    var coords = geom?["coordinates"]?.AsArray();
    if (coords is null) return Results.BadRequest("Немає геометрії");
    if (type == "LineString") lines.Add(coords.Select(p => new[] { p![0]!.GetValue<double>(), p[1]!.GetValue<double>() }).ToList());
    else if (type == "MultiLineString")
        foreach (var l in coords) lines.Add(l!.AsArray().Select(p => new[] { p![0]!.GetValue<double>(), p[1]!.GetValue<double>() }).ToList());
    else return Results.BadRequest("Потрібен LineString або MultiLineString");
    lines = lines.Where(l => l.Count > 1).ToList();
    if (lines.Count == 0) return Results.BadRequest("Трек порожній");
    await File.WriteAllTextAsync(Path.Combine(tracksDir, slug + ".geojson"), body);
    tracks[slug] = lines;                                   // одразу видно на карті без перезапуску
    return Results.Ok(new { slug, points = lines.Sum(l => l.Count) });
});

// Трек одного маршруту (404, якщо треку немає)
app.MapGet("/api/tracks/{slug}", async (string slug, AppDbContext db) =>
{
    if (!tracks.ContainsKey(slug)) return Results.NotFound();
    var r = await db.Routes.AsNoTracking().Where(x => x.Slug == slug).Select(x => new { x.Name, x.OverallLevel }).FirstOrDefaultAsync();
    return r is null ? Results.NotFound() : Results.Ok(TrackFeature(slug, r.Name, r.OverallLevel));
});

app.MapGet("/api/map", async (AppDbContext db) =>
{
    var peaks = await db.Peaks.AsNoTracking().Where(p => p.Lat != null && p.Lon != null).ToListAsync();
    return Results.Ok(new
    {
        peaks = new
        {
            type = "FeatureCollection",
            features = peaks.Select(p => new
            {
                type = "Feature",
                geometry = new { type = "Point", coordinates = new[] { p.Lon!.Value, p.Lat!.Value } },
                properties = new { slug = p.Slug, name = p.Name, ele = p.ElevationM, massif = p.Massif, routes = peakRoutes.TryGetValue(p.Slug, out var rl) ? rl.Count : 0 }
            })
        },
        places = new
        {
            type = "FeatureCollection",
            features = placesCache.Select(p => new
            {
                type = "Feature",
                geometry = new { type = "Point", coordinates = new[] { p.Lon, p.Lat } },
                properties = new { slug = p.Slug, kind = p.Kind, name = p.Name, ele = p.ElevationM, ok = p.Confirmed }
            })
        }
    });
});

// Типи місць і їх кількість
app.MapGet("/api/places/kinds", (bool? all) =>
    Results.Ok(placesCache.Where(p => all == true || p.Confirmed).GroupBy(p => p.Kind).Select(g => new { kind = g.Key, count = g.Count() })
        .OrderByDescending(x => x.count)));

// Список місць: ?kind=spring&q=текст&skip=0&take=48&all=true (all=true додає й безіменні)
app.MapGet("/api/places", (string? kind, string? q, int? skip, int? take, bool? all) =>
{
    IEnumerable<PlaceDto> list = placesCache.Where(p => all == true || p.Confirmed);
    if (!string.IsNullOrWhiteSpace(kind)) list = list.Where(p => p.Kind == kind);
    if (!string.IsNullOrWhiteSpace(q))
    {
        var s = q.Trim().ToLowerInvariant();
        list = list.Where(p => p.Name is not null && p.Name.ToLowerInvariant().Contains(s));
    }
    // спершу ті, що мають назву
    var ordered = list.OrderBy(p => p.Name is null).ThenBy(p => p.Name).ThenByDescending(p => p.ElevationM ?? 0).ToList();
    var items = ordered.Skip(Math.Max(0, skip ?? 0)).Take(Math.Clamp(take ?? 48, 1, 200))
        .Select(p => new { slug = p.Slug, kind = p.Kind, name = p.Name, elevationM = p.ElevationM, lat = p.Lat, lon = p.Lon });
    return Results.Ok(new { total = ordered.Count, items });
});

// Одне місце + найближчі вершини
app.MapGet("/api/places/{slug}", async (string slug, AppDbContext db) =>
{
    var p = placesCache.FirstOrDefault(x => x.Slug == slug);
    if (p is null) return Results.NotFound();
    var peaks = await db.Peaks.AsNoTracking().Where(x => x.Lat != null && x.Lon != null).ToListAsync();
    var nearby = peaks
        .Select(x => new { slug = x.Slug, name = x.Name, elevationM = x.ElevationM, distanceKm = Math.Round(DistKm(p.Lat, p.Lon, x.Lat!.Value, x.Lon!.Value), 1) })
        .Where(x => x.distanceKm <= 10).OrderBy(x => x.distanceKm).Take(5).ToList();
    return Results.Ok(new { slug = p.Slug, kind = p.Kind, name = p.Name, elevationM = p.ElevationM, lat = p.Lat, lon = p.Lon, note = p.Note, nearbyPeaks = nearby });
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

// Вершина, на яку веде маршрут (якщо її вдалося зіставити з каталогом)
app.MapGet("/api/routes/{slug}/peak", (string slug) =>
    routePeak.TryGetValue(slug, out var peakSlug) ? Results.Ok(new { slug = peakSlug }) : Results.NotFound());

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
