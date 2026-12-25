using System.Buffers.Binary;
using System.Diagnostics;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

/// <summary>Exercise large widened weights, packed views, interrupted loads, and restarting
/// optimizer updates with different owners. No model files or network access are required.</summary>
internal static class ResidentStorageChecks
{
    internal static async Task VerifyAsync()
    {
        set_num_threads(1);
        var config = new DecoderConfig
        {
            ModelType = "llama", NumHiddenLayers = 2, HiddenSize = 512, IntermediateSize = 4096,
            NumAttentionHeads = 8, NumKeyValueHeads = 4, MaxPositionEmbeddings = 128,
            VocabSize = 8192, TieWordEmbeddings = true, TorchDtype = "bfloat16"
        };
        var job = new Workload(64, 8, AdapterRank: 4, ReturnToEmbedding: true, SourceWeightBytes: 2);
        var full = new StageDefinition(config, job, new(0, 2));
        StageDefinition[] split = [new(config, job, new(0, 1)), new(config, job, new(1, 1))];
        var folder = Directory.CreateTempSubdirectory("InfiniteGPU-Resident-");
        long count = Tensor.TotalCount, bytes = CpuStorage.LiveBytes;
        using var process = Process.GetCurrentProcess();
        try
        {
            var archive = Write(folder.FullName, full);
            using (var scope = NewDisposeScope())
            {
                var store = new ModelWeights(archive, default);
                Tensor view;
                using (store)
                {
                    var projection = store["model.layers.0.mlp.gate_proj.weight"];
                    view = projection.narrow(0, 0, 1);
                    CheckStorage();
                }
                CheckStorage();
                if (view.abs().max().item<float>() <= 0) throw new InvalidDataException("A weight view was released early.");
            }
            CheckReleased();

            using var interrupt = new CancellationTokenSource();
            var interrupted = new Interrupted(archive, interrupt);
            try
            {
                await using var unexpected = new DecoderStage(full, interrupted, full.PeakBytes, ct: interrupt.Token);
                throw new InvalidDataException("Loading ignored cancellation.");
            }
            catch (OperationCanceledException) when (interrupt.IsCancellationRequested)
            {
                if (OperatingSystem.IsWindows() && interrupted.Bytes <= bytes)
                    throw new InvalidDataException("The read was interrupted before loading any projection.");
            }
            CheckReleased();

            int[][] inputs = [[1, 4, 3, 5, 6], [7, 6, 5, 2]];
            AdapterSnapshot checkpoint, final;
            StepReport expected;
            long resident;
            await using (var pipeline = new DecoderPipeline([new DecoderStage(full, archive, full.PeakBytes)]))
            {
                CheckStorage();
                resident = CpuStorage.LiveBytes - bytes;
                await pipeline.TrainBatchAsync(inputs, .001, 10);
                checkpoint = await pipeline.SnapshotAsync();
                expected = await pipeline.TrainBatchAsync(inputs, .001, 10);
                final = await pipeline.SnapshotAsync();
            }
            CheckReleased();
            await using (var pipeline = new DecoderPipeline(split.Select(s => new DecoderStage(s, archive, s.PeakBytes))))
            {
                CheckStorage();
                await pipeline.RestoreAsync(new(checkpoint.Version,
                    split.Select(s => AdapterArchive.Select(s, checkpoint.Stages)).ToArray()));
                var actual = await pipeline.TrainBatchAsync(inputs, .001, 10);
                var resumed = await pipeline.SnapshotAsync();
                var error = AdapterLayoutChecks.Difference(final.Stages[0], AdapterArchive.Select(full, resumed.Stages));
                if (actual.Version != 2 || actual.Examples != expected.Examples ||
                    !(Math.Abs(actual.Loss - expected.Loss) <= 1e-5 && error <= 1e-5 && expected.GradientNorm > 0))
                    throw new InvalidDataException($"Changed resumed update {actual} vs {expected}, Δ={error:E2}.");
                process.Refresh();
                Console.WriteLine($"PASS 1 to 2 owners, step {actual.Version}, Δweights {error:E2}, " +
                    $"resident storage {resident / 1048576d:F2} MiB, peak {process.PeakPagedMemorySize64 >> 20} MiB.");
            }
            CheckReleased();
        }
        finally { folder.Delete(true); }

        void CheckStorage()
        {
            if (OperatingSystem.IsWindows() && CpuStorage.LiveBytes <= bytes)
                throw new InvalidDataException("No durable CPU parameters were allocated.");
        }

        void CheckReleased()
        {
            if (CpuStorage.LiveBytes != bytes || Tensor.TotalCount != count)
                throw new InvalidDataException($"Leaked {CpuStorage.LiveBytes - bytes} bytes or {Tensor.TotalCount - count} tensors.");
        }
    }

    private static SafeTensorArchive Write(string directory, StageDefinition definition)
    {
        string file = Path.Combine(directory, "model.safetensors");
        var tensors = WeightLayout.ForStage(definition.Config.Shape, definition.Layers, true)
            .Select(t => new WeightSlice(t.Name, file, 0, t.Elements * 2, "BF16", t.Dimensions)).ToArray();
        using (var output = File.Create(file))
        {
            output.Write(HubClient.CompactHeader(tensors));
            byte[] chunk = new byte[65536];
            var rng = new Random(710);
            foreach (var t in tensors)
            {
                for (int i = 0; i < chunk.Length; i += 2)
                {
                    float value = t.Dimensions.Length == 1 ? 1f : (rng.NextSingle() - .5f) * .075f;
                    BinaryPrimitives.WriteUInt16LittleEndian(chunk.AsSpan(i), (ushort)(BitConverter.SingleToUInt32Bits(value) >> 16));
                }
                for (long offset = 0; offset < t.Length; offset += chunk.Length)
                    output.Write(chunk, 0, (int)Math.Min(chunk.Length, t.Length - offset));
            }
        }
        return new SafeTensorArchive(directory);
    }

    private sealed class Interrupted(IWeights source, CancellationTokenSource stop) : IWeights
    {
        public long Bytes { get; private set; }

        public WeightSlice Resolve(string name)
        {
            if (name.EndsWith(".down_proj.weight", StringComparison.Ordinal))
            {
                Bytes = CpuStorage.LiveBytes;
                stop.Cancel();
            }
            return source.Resolve(name);
        }
    }
}
