using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using TerraSurvey.App.Api;
using TerraSurvey.App.Services;

// TerraSurvey — desktop app: local Kestrel server + browser UI (Three.js).
// Usage: TerraSurvey.App [--port 5178] [--no-browser]
var port = 5178;
bool openBrowser = true;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out var p)) port = p;
    if (args[i] == "--no-browser") openBrowser = false;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = null);
builder.Services.Configure<FormOptions>(o => { o.MultipartBodyLengthLimit = long.MaxValue; o.ValueLengthLimit = int.MaxValue; });
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals;
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.AddSingleton<ProjectService>();

var app = builder.Build();

// errors → JSON {error}
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (Exception e) when (!ctx.Response.HasStarted)
    {
        var inner = e is AggregateException ae ? ae.InnerException ?? e : e;
        ctx.Response.StatusCode = inner is KeyNotFoundException ? 404 : 400;
        await ctx.Response.WriteAsJsonAsync(new { error = inner.Message });
        if (inner is not (ArgumentException or InvalidOperationException or KeyNotFoundException or InvalidDataException or NotSupportedException))
            Console.Error.WriteLine(inner);
    }
});
app.UseDefaultFiles();
app.UseStaticFiles();
Endpoints.Map(app);

await app.StartAsync();
var url = $"http://127.0.0.1:{port}/";
Console.WriteLine($"TerraSurvey запущен: {url}  (Ctrl+C — выход)");
if (openBrowser)
{
    try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
    catch { Console.WriteLine("Откройте адрес в браузере вручную."); }
}
await app.WaitForShutdownAsync();
