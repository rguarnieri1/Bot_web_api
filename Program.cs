using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json.Serialization.Metadata;
using Bot_web_api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

var builder = WebApplication.CreateBuilder(args);

// La stringa di connessione "BotDb" sta in appsettings.local.json (escluso da git).
builder.Configuration.AddJsonFile("appsettings.local.json", optional: true, reloadOnChange: true);

var connectionString = builder.Configuration.GetConnectionString("BotDb")
    ?? throw new InvalidOperationException(
        "Stringa di connessione 'BotDb' non trovata: aggiungerla in appsettings.local.json (ConnectionStrings:BotDb).");

builder.Services.AddDbContext<BotDbContext>(options =>
    options.UseSqlServer(connectionString)
           .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking));
builder.Services.AddOpenApi();

// La colonna dbo.bots.Bot è la proprietà Bot1 (non può chiamarsi come la classe): nel JSON resta "bot".
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolver = options.SerializerOptions.TypeInfoResolver!.WithAddedModifier(type =>
    {
        if (type.Type != typeof(Bot_web_api.Models.Bot)) return;
        foreach (var property in type.Properties.Where(p => p.Name == "bot1"))
            property.Name = "bot";
    }));

// CORS: origini autorizzate a chiamare l'API dal browser (Cors:AllowedOrigins in appsettings.json).
var allowedOrigins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
    policy.WithOrigins(allowedOrigins).WithMethods("GET").AllowAnyHeader()));

var app = builder.Build();

app.UseCors();

app.MapOpenApi();

// Un endpoint per ogni tabella presente nel modello EF Core (= tutte le tabelle del database).
List<TableInfo> tables;
using (var scope = app.Services.CreateScope())
{
    var model = scope.ServiceProvider.GetRequiredService<BotDbContext>().Model;
    tables = model.GetEntityTypes()
        .Where(e => e.GetTableName() is not null)
        .Select(e => new TableInfo(e.GetSchema() ?? "dbo", e.GetTableName()!, e))
        .OrderBy(t => t.Schema.Length).ThenBy(t => t.Schema).ThenBy(t => t.Name)
        .ToList();
}

var mapTable = typeof(TableEndpoints).GetMethod(nameof(TableEndpoints.Map), BindingFlags.Public | BindingFlags.Static)!;
foreach (var table in tables)
    mapTable.MakeGenericMethod(table.EntityType.ClrType).Invoke(null, [app, table]);

app.MapGet("/api/tables", () => tables.Select(t => new
{
    schema = t.Schema,
    table = t.Name,
    url = t.Route,
    columns = t.EntityType.GetProperties().Select(p => p.GetColumnName())
})).WithTags("Tabelle");

app.MapGet("/", () => Results.Redirect("/api/tables")).ExcludeFromDescription();

app.Run();

record TableInfo(string Schema, string Name, IEntityType EntityType)
{
    public string Route => $"/api/{Schema}/{Name}";
}

static class TableEndpoints
{
    const int MaxPageSize = 1000;

    public static void Map<T>(WebApplication app, TableInfo table) where T : class
    {
        var key = table.EntityType.FindPrimaryKey()?.Properties.Count == 1
            ? table.EntityType.FindPrimaryKey()!.Properties[0]
            : null;

        // GET /api/{schema}/{tabella}?page=1&pageSize=100  -> righe paginate, le più recenti per prime
        // &sort=symbol:asc,id:desc  -> ordinamento su più colonne, nell'ordine di priorità indicato
        app.MapGet(table.Route, async (BotDbContext db, int page = 1, int pageSize = 100, string? sort = null) =>
        {
            page = Math.Max(page, 1);
            pageSize = Math.Clamp(pageSize, 1, MaxPageSize);

            // Solo colonne presenti nel modello: il testo ricevuto non finisce mai nella query.
            var order = new List<(string Property, bool Descending)>();
            foreach (var item in (sort ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = item.Split(':', StringSplitOptions.TrimEntries);
                var property = table.EntityType.GetProperties()
                    .FirstOrDefault(p => p.Name.Equals(parts[0], StringComparison.OrdinalIgnoreCase)
                        || p.GetColumnName().Equals(parts[0], StringComparison.OrdinalIgnoreCase));
                var direction = parts.Length > 1 ? parts[1].ToLowerInvariant() : "asc";
                if (property is null || parts.Length > 2 || direction is not ("asc" or "desc"))
                    return Results.BadRequest(new { error = $"Ordinamento '{item}' non valido per {table.Name}." });
                if (order.All(o => o.Property != property.Name))
                    order.Add((property.Name, direction == "desc"));
            }

            // La chiave primaria in coda rende stabile la paginazione anche con valori ripetuti.
            if (key is not null && order.All(o => o.Property != key.Name))
                order.Add((key.Name, true));

            IQueryable<T> query = db.Set<T>();
            var total = await query.CountAsync();

            IOrderedQueryable<T>? ordered = null;
            foreach (var (name, descending) in order)
            {
                Expression<Func<T, object>> selector = e => EF.Property<object>(e, name);
                ordered = ordered is null
                    ? descending ? query.OrderByDescending(selector) : query.OrderBy(selector)
                    : descending ? ordered.ThenByDescending(selector) : ordered.ThenBy(selector);
            }
            query = ordered ?? query;

            var rows = await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync();
            return Results.Ok(new { schema = table.Schema, table = table.Name, total, page, pageSize, rows });
        }).WithTags(table.Schema);

        if (key is null) return;

        // GET /api/{schema}/{tabella}/{id}  -> singola riga per chiave primaria
        app.MapGet(table.Route + "/{id}", async (BotDbContext db, string id) =>
        {
            object keyValue;
            try
            {
                keyValue = Convert.ChangeType(id, Nullable.GetUnderlyingType(key.ClrType) ?? key.ClrType, CultureInfo.InvariantCulture);
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
            {
                return Results.BadRequest(new { error = $"Chiave '{id}' non valida per {table.Name}." });
            }

            var row = await db.Set<T>().FindAsync(keyValue);
            return row is null ? Results.NotFound() : Results.Ok(row);
        }).WithTags(table.Schema);
    }
}
