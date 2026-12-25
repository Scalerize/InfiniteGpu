using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using InfiniteGPU.Pipelines.Runtime;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>Write vertices in discovery order and spool face indices until the last vertex is known.
/// Count fields have a fixed width so the header can be filled in without copying the vertex stream.</summary>
internal sealed class SurfacePly : ISurfaceMesh, IDisposable
{
    private readonly StageContext _stage;
    private readonly TriplaneField _field;
    private readonly float _radius;
    private readonly FileStream _output;
    private readonly FileStream _faces;
    private readonly Vector3[] _points, _colours;
    private int _vertices, _triangles, _buffered;
    private long _length;

    internal SurfacePly(StageContext stage, TriplaneField field, float radius)
    {
        _stage = stage;
        _field = field;
        _radius = radius;
        _points = new Vector3[field.Tile];
        _colours = new Vector3[field.Tile];
        _output = PlyFile.Open(stage);
        try
        {
            var header = Header(0, 0);
            _length = header.Length;
            PlyFile.CheckSize(stage, _length);
            _output.Write(header);
            _faces = new FileStream(Path.Combine(stage.Directory, $"faces-{Guid.NewGuid():N}.bin"), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        }
        catch
        {
            _output.Dispose();
            throw;
        }
    }

    public int Vertex(Vector3 point)
    {
        PlyFile.CheckSize(_stage, _length += 15);
        _points[_buffered++] = point;
        if (_buffered == _points.Length) FlushVertices();
        return checked(_vertices++);
    }

    public void Face(int a, int b, int c)
    {
        PlyFile.CheckSize(_stage, _length += 13);
        Span<byte> face = stackalloc byte[13];
        face[0] = 3;
        BinaryPrimitives.WriteInt32LittleEndian(face[1..], a);
        BinaryPrimitives.WriteInt32LittleEndian(face[5..], b);
        BinaryPrimitives.WriteInt32LittleEndian(face[9..], c);
        _faces.Write(face);
        _triangles = checked(_triangles + 1);
    }

    private void FlushVertices()
    {
        _stage.Cancellation.ThrowIfCancellationRequested();
        if (_buffered == 0) return;
        _field.Colours(_points.AsSpan(0, _buffered), _colours.AsSpan(0, _buffered));
        Span<byte> row = stackalloc byte[15];
        for (int i = 0; i < _buffered; ++i)
        {
            var point = _points[i] * _radius;
            var colour = _colours[i];
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z) ||
                !float.IsFinite(colour.X) || !float.IsFinite(colour.Y) || !float.IsFinite(colour.Z))
                throw new InvalidDataException("Non-finite mesh data.");
            BinaryPrimitives.WriteSingleLittleEndian(row, point.X);
            BinaryPrimitives.WriteSingleLittleEndian(row[4..], point.Y);
            BinaryPrimitives.WriteSingleLittleEndian(row[8..], point.Z);
            row[12] = (byte)MathF.Round(255 * colour.X);
            row[13] = (byte)MathF.Round(255 * colour.Y);
            row[14] = (byte)MathF.Round(255 * colour.Z);
            _output.Write(row);
        }
        _buffered = 0;
    }

    internal PipelineReply Complete()
    {
        if (_triangles == 0) throw new InvalidDataException("The field has no surface at the selected resolution and density threshold.");
        FlushVertices();
        _faces.Position = 0;
        byte[] buffer = new byte[65536];
        int n;
        while ((n = _faces.Read(buffer)) > 0)
        {
            _stage.Cancellation.ThrowIfCancellationRequested();
            _output.Write(buffer, 0, n);
        }
        if (_output.Position != _length) throw new InvalidDataException("Incomplete mesh.");
        _output.Position = 0;
        _output.Write(Header(_vertices, _triangles));
        return new(Format: "ply");
    }

    private static byte[] Header(int vertices, int faces) => Encoding.ASCII.GetBytes(
        "ply\nformat binary_little_endian 1.0\n" +
        FormattableString.Invariant($"element vertex {vertices,10}\n") +
        "property float x\nproperty float y\nproperty float z\n" +
        "property uchar red\nproperty uchar green\nproperty uchar blue\n" +
        FormattableString.Invariant($"element face {faces,10}\n") +
        "property list uchar int vertex_indices\nend_header\n");

    public void Dispose()
    {
        _faces.Dispose();
        _output.Dispose();
    }
}
