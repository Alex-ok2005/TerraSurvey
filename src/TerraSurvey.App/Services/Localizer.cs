using System.Text.Json;
using System.Text.RegularExpressions;

namespace TerraSurvey.App.Services;

/// <summary>
/// Server-side localization sharing the UI dictionary (wwwroot/i18n/&lt;lang&gt;.json, embedded).
/// Keys are Russian source texts; keys with {0}, {1}… also act as patterns, so composed messages
/// (including exception messages from the core) are translated, with captured parts translated recursively.
/// The request language comes from the X-Lang header or the ?lang= query parameter.
/// </summary>
public static class Loc
{
    private sealed record Pattern(Regex Re, int[] Order, string To, int Weight);
    private sealed record Dict(Dictionary<string, string> Exact, List<Pattern> Patterns);

    private static readonly AsyncLocal<string?> Current = new();
    private static readonly Dictionary<string, Dict> Dicts = new();
    private static readonly Regex Cyr = new("[А-Яа-яЁё]", RegexOptions.Compiled);

    public static string Lang => Current.Value ?? "ru";
    public static void SetLang(string? lang) => Current.Value = string.IsNullOrWhiteSpace(lang) ? "ru" : lang.Trim().ToLowerInvariant();

    static Loc()
    {
        var asm = typeof(Loc).Assembly;
        foreach (var name in asm.GetManifestResourceNames())
        {
            var n = name.Replace('\\', '/');
            var m = Regex.Match(n, @"^wwwroot/i18n/([a-z]{2})\.json$");
            if (!m.Success) continue;
            using var s = asm.GetManifestResourceStream(name)!;
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(s) ?? new();
            var exact = new Dictionary<string, string>();
            var patterns = new List<Pattern>();
            foreach (var (k, v) in raw)
            {
                if (k.StartsWith("//")) continue;
                exact[k] = v;
                if (!Regex.IsMatch(k, @"\{\d+\}")) continue;
                var order = new List<int>();
                var src = Regex.Replace(Regex.Escape(k), @"\\\{(\d+)}", mm => { order.Add(int.Parse(mm.Groups[1].Value)); return "([\\s\\S]+?)"; });
                patterns.Add(new Pattern(new Regex("^" + src + "$", RegexOptions.Compiled), order.ToArray(), v, Regex.Replace(k, @"\{\d+\}", "").Length));
            }
            patterns.Sort((a, b) => b.Weight.CompareTo(a.Weight));
            Dicts[m.Groups[1].Value] = new Dict(exact, patterns);
        }
    }

    /// <summary>Translate a whole text (exact key or pattern) into the request language.</summary>
    public static string T(string? text) => Translate(text ?? "", Lang, 0);

    /// <summary>Translate a template, then substitute arguments (arguments are translated too).</summary>
    public static string F(string template, params object?[] args)
    {
        string tpl = Lang != "ru" && Dicts.TryGetValue(Lang, out var d) && d.Exact.TryGetValue(template, out var v) ? v : template;
        return Regex.Replace(tpl, @"\{(\d+)\}", m =>
        {
            int i = int.Parse(m.Groups[1].Value);
            return i < args.Length ? T(Convert.ToString(args[i], System.Globalization.CultureInfo.InvariantCulture)) : "";
        });
    }

    private static string Translate(string s, string lang, int depth)
    {
        if (lang == "ru" || !Dicts.TryGetValue(lang, out var d) || !Cyr.IsMatch(s)) return s;
        if (d.Exact.TryGetValue(s, out var e)) return e;
        var trimmed = s.Trim();
        if (trimmed.Length != s.Length)
        {
            var inner = Translate(trimmed, lang, depth);
            if (inner != trimmed) return s.Replace(trimmed, inner);
        }
        if (depth > 4) return s;
        foreach (var p in d.Patterns)
        {
            var m = p.Re.Match(s);
            if (!m.Success) continue;
            var vals = new Dictionary<int, string>();
            for (int i = 0; i < p.Order.Length; i++) vals[p.Order[i]] = Translate(m.Groups[i + 1].Value, lang, depth + 1);
            return Regex.Replace(p.To, @"\{(\d+)\}", mm => vals.TryGetValue(int.Parse(mm.Groups[1].Value), out var x) ? x : "");
        }
        return s;
    }
}
