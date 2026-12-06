using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using TerraSurvey.App.Api;
using TerraSurvey.App.Services;

// TerraSurvey — desktop app: local Kestrel server + browser UI (Three.js).
// Ships as one self-contained executable: no .NET runtime and no loose files are required on the target PC.
// Usage: TerraSurvey [--port 5178] [--no-browser] [--webroot <folder>]
//   --webroot  serve the UI from a folder instead of the embedded copy (for UI development)
Console.OutputEncoding = Encoding.UTF8;
int port = 5178;
bool portFixed = false, openBrowser = true;
string? webRoot = null;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--port" && i + 1 < args.Length && int.TryParse(args[i + 1], out var p)) { port = p; portFixed = true; }
    if (args[i] == "--no-browser") openBrowser = false;
    if (args[i] == "--webroot" && i + 1 < args.Length) webRoot = Path.GetFullPath(args[i + 1]);
}
if (!portFixed && !IsPortFree(port)) port = FreePort();

var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = exeDir,
    WebRootPath = webRoot ?? Path.Combine(exeDir, "wwwroot")
});
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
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
builder.Services.AddSingleton<EmbeddedWebAssets>();

var app = builder.Build();

// request language (X-Lang header or ?lang=) + errors → JSON {error}, translated
app.Use(async (ctx, next) =>
{
    Loc.SetLang(ctx.Request.Headers["X-Lang"].FirstOrDefault() ?? ctx.Request.Query["lang"].FirstOrDefault());
    try { await next(); }
    catch (Exception e) when (!ctx.Response.HasStarted)
    {
        var inner = e is AggregateException ae ? ae.InnerException ?? e : e;
        ctx.Response.StatusCode = inner is KeyNotFoundException ? 404 : 400;
        await ctx.Response.WriteAsJsonAsync(new { error = Loc.T(inner.Message) });
        if (inner is not (ArgumentException or InvalidOperationException or KeyNotFoundException or InvalidDataException or NotSupportedException))
            Console.Error.WriteLine(inner);
    }
});

if (webRoot != null)
{
    app.UseDefaultFiles();
    app.UseStaticFiles();
}
else
{
    var assets = app.Services.GetRequiredService<EmbeddedWebAssets>();
    app.Use(async (ctx, next) => { if (!await assets.TryServe(ctx)) await next(); });
}
Endpoints.Map(app);

await app.StartAsync();
var url = $"http://127.0.0.1:{port}/";
try { Console.Title = "TerraSurvey"; } catch { /* not a console window */ }
Console.WriteLine($"TerraSurvey 1.0: {url}");
Console.WriteLine("Интерфейс открывается в браузере. Не закрывайте это окно во время работы; выход — Ctrl+C.");
Console.WriteLine("The UI opens in your browser. Keep this window open while working; press Ctrl+C to exit.");
if (openBrowser)
{
    try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
    catch { Console.WriteLine("Не удалось открыть браузер — откройте адрес вручную. / Could not open the browser — open the address manually."); }
}
await app.WaitForShutdownAsync();

static bool IsPortFree(int p)
{
    try { var l = new TcpListener(IPAddress.Loopback, p); l.Start(); l.Stop(); return true; }
    catch (SocketException) { return false; }
}

static int FreePort()
{
    var l = new TcpListener(IPAddress.Loopback, 0);
    l.Start();
    int p = ((IPEndPoint)l.LocalEndpoint).Port;
    l.Stop();
    return p;
}
