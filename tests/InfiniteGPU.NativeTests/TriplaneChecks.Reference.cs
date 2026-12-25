using System.Numerics;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Geometry;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class TriplaneChecks
{
    private static void ValidateSurface(CancellationToken ct)
    {
        const int side = 17;
        foreach (float radius in new[] { .77f, .5f })
        {
            var mesh = new Sphere();
            new SurfaceExtractor(side, 1 - radius * radius, Sample, mesh, ct).Extract();
            mesh.Verify();
        }

        static void Sample(int z, Span<float> region)
        {
            for (int i = 0; i < region.Length; ++i)
            {
                var point = 2f * new Vector3(i % side, i / side, z) / (side - 1) - Vector3.One;
                region[i] = 1 - point.LengthSquared();
            }
        }
    }

    private sealed class Sphere : ISurfaceMesh
    {
        private readonly List<Vector3> _points = [];
        private readonly Dictionary<(int, int), int> _incidence = [];
        private int _faces;

        public int Vertex(Vector3 point)
        {
            _points.Add(point);
            return _points.Count - 1;
        }

        public void Face(int a, int b, int c)
        {
            Vector3 x = _points[a], y = _points[b], z = _points[c];
            if (Vector3.Dot(Vector3.Cross(y - x, z - x), x) <= 0)
                throw new InvalidDataException("Inverted or degenerate face.");
            ++_faces;
            Edge(a, b);
            Edge(b, c);
            Edge(c, a);
        }

        private void Edge(int a, int b)
        {
            var edge = a < b ? (a, b) : (b, a);
            _incidence[edge] = _incidence.GetValueOrDefault(edge) + 1;
        }

        internal void Verify()
        {
            if (_incidence.Values.Any(n => n != 2) || _points.Count - _incidence.Count + _faces != 2)
                throw new InvalidDataException("Open or repeated mesh edges.");
            Console.WriteLine($"PASS closed oriented sphere {_points.Count} vertices, {_faces} faces.");
        }
    }

    private static void VerifyField(string path, TriplaneConfiguration model, CancellationToken ct)
    {
        using var guard = inference_mode();
        using var scope = NewDisposeScope();
        using var weights = new ModelWeights(new SafeTensorArchive(path), ct);
        const int n = 6, side = 15;
        var values = Enumerable.Range(0, 3 * 2 * n * n).Select(i => MathF.Sin(i * .317f)).ToArray();
        var planes = tensor(values).reshape(3, 2, n, n);
        var field = new TriplaneField(weights, model.Field, planes, side, side * 2, ct);
        var result = new float[side * side];
        float error = 0;
        for (int k = 0; k < side; ++k)
        {
            field.Slice(k, result);
            for (int i = 0; i < result.Length; ++i)
            {
                var p = new Vector3(i % side, i / side, k) * (2f / (side - 1)) - Vector3.One;
                var sums = Features(p);
                float expected = Math.Max(0, sums.X + sums.Y + sums.Z);
                error = Math.Max(error, Math.Abs(expected - result[i]));
            }
        }
        Vector3[] positions = [new(-1f, 1f, 0), new(.19f, -.34f, -.96f), new(1f, 1f, 1f), Vector3.Zero];
        var colours = new Vector3[positions.Length];
        field.Colours(positions, colours);
        for (int i = 0; i < positions.Length; ++i)
        {
            var raw = Features(positions[i]);
            for (int j = 0; j < 3; ++j)
            {
                float expected = 1f / (1 + MathF.Exp(-Math.Max(0, raw[j])));
                error = Math.Max(error, Math.Abs(expected - colours[i][j]));
            }
        }
        if (!float.IsFinite(error) || error > 2e-6f) throw new InvalidDataException("Inconsistent plane sampling.");
        Console.WriteLine($"PASS all {side * side * side} density queries and fractional colours, maximum scalar error {error:G4}.");

        Vector3 Features(Vector3 xyz) => new(At(0, xyz.X, xyz.Y), At(1, xyz.X, xyz.Z), At(2, xyz.Y, xyz.Z));

        float At(int plane, float a, float b)
        {
            float x = ((a + 1) * n - 1) * .5f, y = ((b + 1) * n - 1) * .5f;
            int x0 = (int)MathF.Floor(x), y0 = (int)MathF.Floor(y);
            float sum = 0;
            for (int row = y0; row <= y0 + 1; ++row)
            for (int col = x0; col <= x0 + 1; ++col)
                if ((uint)row < n && (uint)col < n)
                    sum += (1 - Math.Abs(x - col)) * (1 - Math.Abs(y - row)) * values[(plane * 2 * n + row) * n + col];
            return sum;
        }
    }
}
