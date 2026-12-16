using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole();
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 12_000_000);
var mode = builder.Configuration["Component"] ?? "api";
var appKey = builder.Configuration["BotApiKey"];
if (string.IsNullOrWhiteSpace(appKey) || appKey.Length < 32)
    throw new InvalidOperationException("BotApiKey должен содержать минимум 32 символа.");

if (mode == "bot")
{
    builder.Services.AddSingleton<TelegramGateway>();
    builder.Services.AddHostedService<Bot>();
    builder.Services.AddHostedService<Delivery>();
    await using var bot = builder.Build();
    await bot.RunAsync();
    return;
}

var connection = new NpgsqlConnectionStringBuilder(builder.Configuration.GetConnectionString("Postgres"))
{
    SearchPath = "rental_v1"
};
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connection.ConnectionString));
builder.Services.AddSingleton<Database>();
builder.Services.AddSingleton<Platform>();
if (builder.Configuration["Redis"] is { Length: > 0 } redis)
{
    builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
    {
        var options = ConfigurationOptions.Parse(redis);
        options.AbortOnConnectFail = false;
        options.ConnectTimeout = 1500;
        options.AsyncTimeout = 1500;
        return ConnectionMultiplexer.Connect(options);
    });
}
builder.Services.AddHostedService<OutboxPublisher>();

var app = builder.Build();
await app.Services.GetRequiredService<Database>().Initialize(app.Configuration);

app.Use(async (context, next) =>
{
    var timing = Stopwatch.StartNew();
    try
    {
        var key = context.Request.Headers["X-Bot-Key"].ToString();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(appKey)) ||
            !long.TryParse(context.Request.Headers["X-Telegram-Id"], out var telegram) || telegram <= 0)
            throw new Rule("Требуется аутентификация бота.", 401);
        context.Items["telegram"] = telegram;
        if (context.Request.Method == "POST" && context.Request.Path == "/api/v1/students/submit" &&
            context.RequestServices.GetService<IConnectionMultiplexer>() is { } cache)
        {
            try
            {
                var count = (long)await cache.GetDatabase().ScriptEvaluateAsync("""
                    local count = redis.call('INCR', KEYS[1])
                    if count == 1 then redis.call('EXPIRE', KEYS[1], 60) end
                    return count
                    """, [$"mystudylaptop:verification:{telegram}"]);
                if (count > 5) throw new Rule("Слишком много попыток загрузки. Повторите через минуту.", 429);
            }
            catch (RedisException e)
            {
                app.Logger.LogWarning("Ограничитель загрузок Redis недоступен {Type}", e.GetType().Name);
            }
        }
        await next(context);
    }
    catch (Rule e) { await WriteError(context, e.Status, e.Message); }
    catch (BadHttpRequestException) { await WriteError(context, 400, "Некорректный запрос."); }
    catch (PostgresException e) when (e.SqlState is "23505" or "23503" or "23514" or "40P01")
    {
        app.Logger.LogWarning("Ограничение PostgreSQL {SqlState}", e.SqlState);
        await WriteError(context, 409, "Конфликт данных. Проверьте идентификаторы и текущие статусы.");
    }
    catch (Exception e) when (!context.RequestAborted.IsCancellationRequested)
    {
        app.Logger.LogError("Ошибка запроса {ErrorType}", e.GetType().Name);
        await WriteError(context, 503, "Операция временно недоступна.");
    }
    finally
    {
        app.Logger.LogInformation("API {Method} {StatusCode} {ElapsedMs} ms",
            context.Request.Method, context.Response.StatusCode, timing.ElapsedMilliseconds);
    }
});

var api = app.MapGroup("/api/v1");
api.MapGet("/students/{id:int}/photo", async (HttpContext http, Platform platform, int id) =>
{
    var photo = await platform.Photo(Telegram(http), id);
    http.Response.Headers.CacheControl = "no-store";
    return Results.File(photo, photo.EndsWith(".png", StringComparison.Ordinal) ? "image/png" : "image/jpeg");
});
api.MapGet("/{group}", (HttpContext http, Platform platform, string group, int? page) =>
    platform.List(Telegram(http), group, Math.Clamp(page ?? 1, 1, 100000)));
api.MapPost("/{group}/{action}", async (HttpContext http, Platform platform, string group, string action, Input input) =>
    Results.Ok(new { id = await platform.Mutate(Telegram(http), group, action, input) }));

await app.RunAsync();

static long Telegram(HttpContext context) => (long)context.Items["telegram"]!;
static async Task WriteError(HttpContext context, int status, string message)
{
    if (context.Response.HasStarted) return;
    context.Response.StatusCode = status;
    await context.Response.WriteAsJsonAsync(new { error = message, status });
}
