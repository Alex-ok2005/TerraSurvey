namespace TerraSurvey.Core.Geometry;

/// <summary>
/// Hash comparer for packed 64-bit keys (edges, grid cells). The default Int64 hash (low ^ high) collides
/// massively for packed index pairs, turning hash sets into O(n²) structures.
/// </summary>
public sealed class LongKeyComparer : IEqualityComparer<long>
{
    public static readonly LongKeyComparer Instance = new();
    public bool Equals(long x, long y) => x == y;
    public int GetHashCode(long x)
    {
        ulong h = (ulong)x * 0x9E3779B97F4A7C15UL;
        h ^= h >> 29;
        return (int)(h ^ (h >> 32));
    }
}
