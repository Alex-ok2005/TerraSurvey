using System.Reflection;
using Microsoft.AspNetCore.StaticFiles;

namespace TerraSurvey.App.Services;

/// <summary>
/// Serves the web UI (wwwroot) from resources embedded in the assembly, so the app ships as a single
/// self-contained executable with no loose files. Resources are embedded with logical names
/// "wwwroot/&lt;relative path&gt;" (see TerraSurvey.App.csproj).
/// </summary>
public sealed class EmbeddedWebAssets
{
    private readonly Assembly _asm = typeof(EmbeddedWebAssets).Assembly;
    private readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly FileExtensionContentTypeProvider _types = new();
    private readonly DateTimeOffset _stamp = File.GetLastWriteTimeUtc(Environment.ProcessPath ?? AppContext.BaseDirectory);

    public EmbeddedWebAssets()
    {
        foreach (var name in _asm.GetManifestResourceNames())
        {
            var n = name.Replace('\\', '/');
            if (n.StartsWith("wwwroot/", StringComparison.OrdinalIgnoreCase)) _map["/" + n["wwwroot/".Length..]] = name;
        }
        _types.Mappings[".mjs"] = "text/javascript";
    }

    public int Count => _map.Count;

    public async Task<bool> TryServe(HttpContext ctx)
    {
        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)) return false;
        var path = ctx.Request.Path.Value ?? "/";
        if (path.EndsWith('/')) path += "index.html";
        if (!_map.TryGetValue(path, out var res)) return false;

        if (!_types.TryGetContentType(path, out var type)) type = "application/octet-stream";
        if (type.StartsWith("text/") || type.Contains("javascript") || type.Contains("json")) type += "; charset=utf-8";
        ctx.Response.ContentType = type;
        ctx.Response.Headers.CacheControl = path.EndsWith("index.html") ? "no-cache" : "public, max-age=3600";
        ctx.Response.Headers.LastModified = _stamp.ToString("R");
        await using var s = _asm.GetManifestResourceStream(res)!;
        ctx.Response.ContentLength = s.Length;
        if (HttpMethods.IsGet(ctx.Request.Method)) await s.CopyToAsync(ctx.Response.Body);
        return true;
    }
}
