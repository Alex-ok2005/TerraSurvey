using TerraSurvey.Core.Analysis;
using TerraSurvey.Core.PointClouds;
using TerraSurvey.Core.Project;
using TerraSurvey.Core.Surfaces;

namespace TerraSurvey.App.Api;

public sealed record GroupDto(string Id, string Name, int Count, bool Visible, bool HasColor, bool HasIntensity, bool HasClassification,
    double[] ZRange, Dictionary<int, int> Classes, int Version, bool HasDeviation, string? DeviationSurface, int Selected, string? Source);

public sealed record SurfaceDto(string Id, string Name, SurfaceKind Kind, bool Visible, int Triangles, int Vertices, double Area2D, double Area3D,
    double[] ZRange, List<SurfaceMember> Members, List<SurfaceEdit> Edits, SurfaceOptions Options, string? Warning);

public sealed record PolylineDto(string Id, string Name, bool Closed, bool Visible, double[][] Points);

public sealed record MapDto(string Id, string Name, string Kind, bool Visible, object Volume, int Nx, int Ny, double Cell, int Labels);

public sealed record ProjectDto(string Name, double[] Origin, bool HasOrigin, double[]? Bounds, List<GroupDto> Groups, List<SurfaceDto> Surfaces,
    List<PolylineDto> Polylines, List<object> Meshes, List<MapDto> Maps, Dictionary<int, string> ClassNames);

public sealed class SelectionRequest
{
    public double[] Mvp { get; set; } = [];
    public double[][] Polygon { get; set; } = [];
}

public sealed class SelectRequest
{
    public string[] GroupIds { get; set; } = [];
    public double[] Mvp { get; set; } = [];
    public double[][] Polygon { get; set; } = [];
    public string Mode { get; set; } = "new"; // new | add | subtract
    public ClipState? Clip { get; set; }
    public PointFilter? Filter { get; set; }
}

public sealed class NewGroupRequest
{
    public string Name { get; set; } = "Новая группа";
    public string[] SourceIds { get; set; } = [];
    /// <summary>selection | clip | filter | all | class</summary>
    public string Mode { get; set; } = "selection";
    public bool Move { get; set; } = true;
    public int[]? Classes { get; set; }
    public ClipState? Clip { get; set; }
    public PointFilter? Filter { get; set; }
}

public sealed class DeletePointsRequest
{
    /// <summary>selection | clipInside | clipOutside | hidden | classes</summary>
    public string Mode { get; set; } = "selection";
    public int[]? Classes { get; set; }
    public ClipState? Clip { get; set; }
    public PointFilter? Filter { get; set; }
}

public sealed class CleanRequest
{
    public string Method { get; set; } = "sor"; // sor | radius
    public int K { get; set; } = 10;
    public double Std { get; set; } = 3.0;
    public double Radius { get; set; } = 1.0;
    public int MinNeighbors { get; set; } = 4;
    public string Action { get; set; } = "delete"; // delete | classify | group
}

public sealed class ReduceRequest
{
    public string Method { get; set; } = "voxel"; // voxel | nth | random
    public double Voxel { get; set; } = 0.25;
    public int N { get; set; } = 2;
    public double Fraction { get; set; } = 0.5;
    public bool NewGroup { get; set; }
}

public sealed class CreateSurfaceRequest
{
    public string Name { get; set; } = "Поверхность";
    public SurfaceKind Kind { get; set; }
    public List<SurfaceMember> Members { get; set; } = new();
    public SurfaceOptions? Options { get; set; }
}

public sealed class PolylineRequest
{
    public string Name { get; set; } = "Граница";
    public double[][] Points { get; set; } = [];
    public bool Closed { get; set; } = true;
    /// <summary>Points are in world coordinates (default: local).</summary>
    public bool World { get; set; }
}

public sealed class VolumeRequest
{
    /// <summary>stockpile | elevation | point | surfaces | plane</summary>
    public string Type { get; set; } = "stockpile";
    public string SurfaceId { get; set; } = "";
    public string? Surface2Id { get; set; }
    public string? BoundaryId { get; set; }
    public double Elevation { get; set; }
    public double[]? Point { get; set; }
    public double[]? Plane { get; set; }
    public StockpileBase BaseMode { get; set; } = StockpileBase.PerimeterPlane;
    public double CellSize { get; set; } = 0.5;
    /// <summary>Elevations are world values (default true).</summary>
    public bool World { get; set; } = true;
}

public sealed class MapRequest
{
    /// <summary>surfaces | elevation</summary>
    public string Mode { get; set; } = "surfaces";
    public string InitialId { get; set; } = "";
    public string? FinalId { get; set; }
    public double Elevation { get; set; }
    public string? BoundaryId { get; set; }
    public double CellSize { get; set; } = 1.0;
    public double LabelSpacing { get; set; } = 10;
    public bool Labels { get; set; }
    public string? Name { get; set; }
}

public sealed class CompareCloudRequest
{
    public string GroupId { get; set; } = "";
    public string SurfaceId { get; set; } = "";
    public double Tolerance { get; set; } = 0.05;
}

public sealed class GroundRequest
{
    public double Cell { get; set; } = 1.0;
    public double MaxWindow { get; set; } = 24;
    public double Slope { get; set; } = 0.25;
    public double Tolerance { get; set; } = 0.35;
}

public sealed class RenameRequest { public string Name { get; set; } = ""; }
public sealed class VisibleRequest { public bool Visible { get; set; } }
public sealed class MemberRequest { public MemberKind Kind { get; set; } public string RefId { get; set; } = ""; }
public sealed class MergeRequest { public string IntoId { get; set; } = ""; }
public sealed class ImportPathRequest { public string Path { get; set; } = ""; public string ColumnOrder { get; set; } = "auto"; public int Stride { get; set; } = 1; public bool YUp { get; set; } }
public sealed class DemoRequest { public bool WithSurfaces { get; set; } = true; }
