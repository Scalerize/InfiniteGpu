using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class MixedPrecisionChecks
{
    private static async Task PrepareStageFixture(string fixture)
    {
        var source = Directory.CreateTempSubdirectory("InfiniteGPU-DecoderStage-");
        try
        {
            WriteModel(source);
            using var hub = new HubClient(new RepositoryFixture(source.FullName));
            var bundle = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default);
            var target = Directory.CreateDirectory(fixture);
            var model = target.CreateSubdirectory("model");
            await hub.MaterializeAsync(bundle, new(1, 1), new(), model.FullName, default);
            CheckBlock(model.FullName, 1, 3, 1, target.FullName);
        }
        finally { source.Delete(true); }
    }

    private static void CheckBlock(string directory, int block, int tokens, int threads, string? export = null)
    {
        set_num_threads(threads);
        var archive = new SafeTensorArchive(directory);
        var model = Configuration.Read<GatedDecoderGeometry>(directory);
        model.Validate();
        if (block <= model.Embedding || block >= model.Projection || tokens < 1)
            throw new ArgumentOutOfRangeException(nameof(block));
        var index = new BlockMatrixIndex(archive.Tensors);
        int matrices = 0;
        foreach (var t in archive.Tensors)
        {
            if (index.For(t.Name) is not { } matrix || matrix.Values.Name != t.Name) continue;
            CheckRows(matrix);
            matrices++;
        }
        if (matrices == 0) throw new InvalidDataException("Expected compressed projections.");
        using var scope = NewDisposeScope();
        using var guard = inference_mode();
        int width = model.TextConfig.HiddenSize;
        var values = empty(tokens, width, dtype: ScalarType.Float32, device: CPU);
        var data = MemoryMarshal.Cast<byte, float>(values.bytes);
        for (int i = 0; i < data.Length; i++) data[i] = MathF.Sin(0.01f * i) + .1f * MathF.Cos(.19f * i);
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-DecoderBlock-");
        try
        {
            long bytes = archive.Tensors.Sum(t => t.Length);
            var limits = new PipelineRuntimeLimits();
            string task = model.VisionConfig == null ? "text-generation" : "image-text-to-text";
            var job = new PipelineJob("local/fixture", RepositoryFixture.Revision, task, bytes,
                [], [], 1, PipelineBundle.Runtime, limits);
            PipelineStage[] stages =
            [
                new(0, block, 0, 0), new(block, 1, 0, bytes),
                new(block + 1, model.Projection - block, 0, 0)
            ];
            using var weights = new ModelWeights(archive, default);
            StageContext Context(int i) => new(root.FullName, directory, weights,
                new PipelineParameters(job, [], new(stages, i)), limits, default);
            using (var stream = new ActivationStream(Context(0), true)) stream.Write(values);
            File.Move(Context(0).OutputPath, Context(1).InputPath);
            var reply = PipelineRunner.RunModel(root.FullName, directory, Context(1).Parameters, limits, threads, default);
            if (!reply.Ok || reply.Format != "igpa") throw new InvalidDataException("Decoder block did not emit activations.");
            if (export != null)
            {
                var target = Directory.CreateDirectory(export);
                File.Copy(Context(1).InputPath, Path.Combine(target.FullName, "input.activation"));
                File.Copy(Context(1).OutputPath, Path.Combine(target.FullName, "expected.activation"));
                File.WriteAllBytes(Path.Combine(target.FullName, "request.json"), JsonSerializer.SerializeToUtf8Bytes(
                    new PipelineRequest(threads, Context(1).Parameters), JsonSerializerOptions.Web));
            }
            File.Move(Context(1).OutputPath, Context(2).InputPath, true);
            using var output = new ActivationStream(Context(2), false);
            var result = output.Read(1)[0];
            output.ExpectEnd();
            if (result.shape is not [var rows, var columns] || rows != tokens || columns != width ||
                (result - values).abs().max().item<float>() == 0) throw new InvalidDataException("Invalid block output.");
            using var process = Process.GetCurrentProcess();
            Console.WriteLine($"Verified first/middle/last rows of {matrices} packed matrices. " +
                $"Block {block} ({bytes} bytes, {tokens}x{width}) completed in {reply.Seconds:F3}s. " +
                $"RMS={result.square().mean().sqrt().item<float>():F6}, " +
                $"peak working set={process.PeakWorkingSet64 / (double)MiB:F1} MiB, " +
                $"commit={process.PeakPagedMemorySize64 / (double)MiB:F1} MiB.");
        }
        finally { root.Delete(true); }
    }

    private static void CheckRows(BlockMatrix matrix)
    {
        using var reader = new BlockMatrixReader(matrix);
        float[] target = new float[matrix.Columns];
        using var source = File.OpenRead(matrix.Values.File);
        using var factors = File.OpenRead(matrix.Scales.File);
        float multiplier = 1;
        if (matrix.GlobalScale is { } scalar)
        {
            using var global = File.OpenRead(scalar.File);
            Span<byte> value = stackalloc byte[4];
            global.Position = scalar.Offset;
            global.ReadExactly(value);
            multiplier = BinaryPrimitives.ReadSingleLittleEndian(value);
        }
        else if (matrix.Encoding != BlockEncoding.MxFp8) throw new InvalidDataException("Unsupported block fixture.");
        byte[] packed = new byte[matrix.RowBytes], scales = new byte[matrix.ScaleBytes];
        foreach (int row in new[] { 0, matrix.Rows / 2, matrix.Rows - 1 })
        {
            reader.ReadRows(row, 1, target, default);
            source.Position = matrix.Values.Offset + (long)row * packed.Length;
            factors.Position = matrix.Scales.Offset + (long)row * scales.Length;
            source.ReadExactly(packed);
            factors.ReadExactly(scales);
            for (int i = 0; i < target.Length; i++)
            {
                if (matrix.Encoding == BlockEncoding.MxFp8)
                {
                    int raw = packed[i], power = (raw >> 3) & 15;
                    double magnitude = power == 0 ? (raw & 7) / 512d : (1 + (raw & 7) / 8d) * Math.Pow(2, power - 7);
                    double decoded = (raw < 128 ? magnitude : -magnitude) * Math.Pow(2, scales[i / 32] - 127);
                    if (!float.IsFinite(target[i]) || Math.Abs(target[i] - decoded) > 1e-6 * Math.Max(1, Math.Abs(decoded)))
                        throw new InvalidDataException("MXFP8 differs from the scalar reference.");
                    continue;
                }
                int nibble = (packed[i / 2] >> ((i % 2) * 4)) & 15;
                int e = (nibble >> 1) & 3;
                double element = e == 0 ? (nibble & 1) * .5 : (1 + (nibble & 1) * .5) * Math.Pow(2, e - 1);
                int factor = scales[i / 16], exponent = factor >> 3;
                double group = exponent == 0 ? (factor & 7) / 512d : (1 + (factor & 7) / 8d) * Math.Pow(2, exponent - 7);
                double expected = (nibble < 8 ? element : -element) * group * multiplier;
                if (!float.IsFinite(target[i]) || Math.Abs(target[i] - expected) > 1e-6 * Math.Max(1, Math.Abs(expected)))
                    throw new InvalidDataException("Dequantization differs from the scalar reference.");
            }
        }
    }
}
