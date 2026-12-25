using System.Numerics;

namespace InfiniteGPU.Pipelines.Geometry;

internal interface ISurfaceMesh
{
    int Vertex(Vector3 point);
    void Face(int a, int b, int c);
}

internal delegate void FieldSlice(int z, Span<float> density);

/// <summary>Extract an oriented isosurface in slabs. Every cube is divided along the same body
/// diagonal. Adjacent tetrahedra use the same edge IDs, including on the next slab.</summary>
internal sealed class SurfaceExtractor(int side, float threshold, FieldSlice sample, ISurfaceMesh output, CancellationToken ct)
{
    private readonly int _area = checked(side * side);
    private readonly float _scale = 2f / (side - 1);
    private readonly record struct Cut(int Id, Vector3 Point);
    private static Vector3 Corner(int corner) => new(corner & 1, (corner >> 1) & 1, corner >> 2);
    private int[] _low = [], _high = [];

    internal void Extract()
    {
        if (side < 2 || !float.IsFinite(threshold)) throw new InvalidDataException("Invalid field sampling grid.");
        float[] low = new float[_area], high = new float[_area];
        _low = new int[checked(8 * _area)];
        _high = new int[_low.Length];
        sample(0, low);
        Span<float> cube = stackalloc float[8];
        for (int z = 0; z < side - 1; ++z)
        {
            ct.ThrowIfCancellationRequested();
            sample(z + 1, high);
            for (int y = 0; y < side - 1; ++y)
            {
                ct.ThrowIfCancellationRequested();
                for (int x = 0; x < side - 1; ++x)
                {
                    int i = y * side + x;
                    cube[0] = low[i];
                    cube[1] = low[i + 1];
                    cube[2] = low[i + side];
                    cube[3] = low[i + side + 1];
                    cube[4] = high[i];
                    cube[5] = high[i + 1];
                    cube[6] = high[i + side];
                    cube[7] = high[i + side + 1];
                    bool first = cube[0] >= threshold;
                    int corner = 1;
                    while (corner < 8 && (cube[corner] >= threshold) == first) ++corner;
                    if (corner == 8) continue;
                    var origin = new Vector3(x, y, z);
                    // The six monotone paths from (0,0,0) to (1,1,1).
                    Tetrahedron(i, origin, cube, 1, 3);
                    Tetrahedron(i, origin, cube, 1, 5);
                    Tetrahedron(i, origin, cube, 2, 3);
                    Tetrahedron(i, origin, cube, 2, 6);
                    Tetrahedron(i, origin, cube, 4, 5);
                    Tetrahedron(i, origin, cube, 4, 6);
                }
            }
            (low, high) = (high, low);
            (_low, _high) = (_high, _low);
            Array.Clear(_high);
        }
    }

    private void Tetrahedron(int index, Vector3 origin, ReadOnlySpan<float> cube, int a, int b)
    {
        ReadOnlySpan<int> corners = [0, a, b, 7];
        Span<int> inside = stackalloc int[4], outside = stackalloc int[4];
        int n = 0, m = 0;
        foreach (int i in corners)
            if (cube[i] >= threshold) inside[n++] = i;
            else outside[m++] = i;
        if (n == 0 || m == 0) return;
        var normal = Corner(outside[0]) - Corner(inside[0]);
        if (n == 2)
        {
            var p = Intersect(index, origin, cube, inside[0], outside[0]);
            var q = Intersect(index, origin, cube, inside[0], outside[1]);
            var r = Intersect(index, origin, cube, inside[1], outside[1]);
            var s = Intersect(index, origin, cube, inside[1], outside[0]);
            Emit(p, q, r, normal);
            Emit(p, r, s, normal);
            return;
        }
        int centre = n == 1 ? inside[0] : outside[0];
        var others = n == 1 ? outside : inside;
        Emit(Intersect(index, origin, cube, centre, others[0]),
            Intersect(index, origin, cube, centre, others[1]),
            Intersect(index, origin, cube, centre, others[2]), normal);
    }

    private Cut Intersect(int index, Vector3 origin, ReadOnlySpan<float> cube, int a, int b)
    {
        if (a > b) (a, b) = (b, a);
        float t = (threshold - cube[a]) / (cube[b] - cube[a]);
        var local = Vector3.Lerp(Corner(a), Corner(b), t);
        // Seven directed edges originate at each vertex. The eighth slot is reserved
        // for samples exactly on the surface, shared by every incident edge.
        int start = t == 1 ? b : a;
        int offset = index + (start & 1) + ((start >> 1) & 1) * side;
        int edge = t is 0 or 1 ? 7 : b - a - 1;
        ref int id = ref (start < 4 ? _low : _high)[offset * 8 + edge];
        if (id == 0) id = checked(output.Vertex((origin + local) * _scale - Vector3.One) + 1);
        return new(id - 1, local);
    }

    private void Emit(Cut a, Cut b, Cut c, Vector3 normal)
    {
        if (a.Id == b.Id || a.Id == c.Id || b.Id == c.Id) return;
        float direction = Vector3.Dot(Vector3.Cross(b.Point - a.Point, c.Point - a.Point), normal);
        if (direction > 0) output.Face(a.Id, b.Id, c.Id);
        else if (direction < 0) output.Face(a.Id, c.Id, b.Id);
    }
}
