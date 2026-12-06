using TerraSurvey.Core.Analysis;
using TerraSurvey.Core.Geometry;
using TerraSurvey.Core.PointClouds;
using TerraSurvey.Core.Project;
using TerraSurvey.Core.Surfaces;

namespace TerraSurvey.App.Services;

/// <summary>Holds the single in-memory project of the desktop app and serialises access to it.</summary>
public sealed class ProjectService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public SurveyProject Project { get; } = new();

    /// <summary>Per-group selection masks (lasso).</summary>
    public Dictionary<string, bool[]> Selections { get; } = new();

    /// <summary>Computed cut/fill and comparison maps (overlays).</summary>
    public Dictionary<string, MapOverlay> Maps { get; } = new();

    public async Task<T> Run<T>(Func<SurveyProject, T> action)
    {
        await _gate.WaitAsync();
        try { return action(Project); }
        finally { _gate.Release(); }
    }

    public Task Run(Action<SurveyProject> action) => Run<object?>(p => { action(p); return null; });

    public void InvalidateSelection(string groupId) => Selections.Remove(groupId);

    /// <summary>Rebuild every surface that uses the given point group / polyline.</summary>
    public List<string> RebuildDependents(string refId)
    {
        var rebuilt = new List<string>();
        foreach (var s in Project.Surfaces)
        {
            bool uses = s.Members.Any(m => m.RefId == refId) || s.Edits.Any(e => e.PolylineId == refId);
            if (!uses) continue;
            try { s.Rebuild(Project); rebuilt.Add(s.Id); } catch { /* keep previous TIN */ }
        }
        return rebuilt;
    }
}

public sealed class MapOverlay
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "cutfill"; // cutfill | compare
    public Grid2 Dz { get; init; } = null!;
    public Grid2 Z { get; init; } = null!;
    public VolumeResult Volume { get; init; } = null!;
    public List<Comparison.GridLabel>? Labels { get; set; }
    public bool Visible { get; set; } = true;
}
