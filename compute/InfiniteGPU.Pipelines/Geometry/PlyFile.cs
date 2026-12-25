using InfiniteGPU.Pipelines.Runtime;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>Shared binary PLY file policy for learned splats and extracted meshes.</summary>
internal static class PlyFile
{
    internal static FileStream Open(StageContext stage, long length = 0)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Little-endian PLY required.");
        CheckSize(stage, length);
        return new(stage.OutputPath, new FileStreamOptions
        {
            Access = FileAccess.Write, Mode = FileMode.CreateNew, Share = FileShare.None,
            Options = FileOptions.SequentialScan, BufferSize = length == 0 ? 65536 : 1, PreallocationSize = length
        });
    }

    internal static void CheckSize(StageContext stage, long length)
    {
        if (length < 0 || length > (long)stage.Limits.MaxOutputMiB << 20)
            throw new InvalidDataException("Geometry exceeds TaskLimits:Pipelines:MaxOutputMiB.");
    }
}
