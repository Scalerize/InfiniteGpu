using System.Diagnostics;
using Google.Protobuf;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.PartitionTests;
using Onnx;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial class Requester
{
    internal async Task<int> RunInferenceMatrixAsync(string fixtures, bool simple, bool onnxSource,
        bool strategies, bool adaptive, bool collectives, bool shared, AppDbContext db, SgdCapacity pressure,
        ArchitectureProfile? measurements, string provider,
        Func<Task>? connectProviders, CancellationToken ct)
    {
        int count = 0;
        var source = collectives || shared || measurements?.Data != null ? null :
            simple ? ProjectionFixture() : PairedFixture(fixtures, onnxSource);
        string path = _mixedOwner == null ? TaskPath : "/api/mixed/tasks";
        var choices = measurements?.Data is { } architecture ? TrialOrder(architecture.Name) :
            collectives ? new[] { Split.ReduceScatter, Split.AllToAll } :
            shared ? new[] { Split.SharedLayers, Split.SharedTensor, Split.SharedAdaptive } :
            adaptive ? new[] { Split.Adaptive } : strategies ? MoreSplits : ExplicitSplits;
        foreach (var split in choices)
        {
            if (split is Split.Layers or Split.Auto) pressure.LowerFirstStageCapacity();
            Guid task = Guid.NewGuid(), initial = Guid.NewGuid();
            var fixture = collectives ? CollectiveFixture.Create(split == Split.ReduceScatter) : null;
            var data = fixture != null ? ModelCase.Collective(fixture) :
                shared ? ModelCase.Shared(split == Split.SharedAdaptive ? 48 : 4, Batches(split)) :
                measurements?.Data ?? (source! with { Batches = Batches(split) });
            string modelUrl = await UploadAsync(task, initial, TaskUploadFileType.Model,
                "model", "onnx", data.Model, ct, path);
            var options = adaptive || split == Split.SharedAdaptive ? null : new PartitioningOptionsDto
            {
                Enabled = true, TensorParallel = collectives || split is Split.Tensor or Split.InputTensor or Split.SharedTensor,
                MicroBatchCount = data.Batches,
                TargetStageMemoryBytes = fixture?.Limit ?? (split == Split.Auto ? AutoTarget : 0),
                RequestedStageCount = split switch
                {
                    Split.Inputs => 1,
                    Split.Tensor or Split.InputTensor or Split.SharedTensor or Split.ReduceScatter or Split.AllToAll => 2,
                    Split.Auto => 0,
                    Split.Intervals3 => 4,
                    _ => 3
                }
            };
            bool intervals = split is Split.Intervals2 or Split.Intervals3;
            var replay = collectives || intervals ? pressure.RepeatFirstStageReceipt() : null;
            // The first acknowledgement is replayed on the seed. The next
            // submission drops spare capacity on the first body owner, before
            // the next interval can be assigned. Keep one shard for this case.
            if (data.Name == "recurrence-migration") pressure.LowerFirstStageCapacity();
            var profile = ReadProfile(data, ct);
            if (measurements != null) await measurements.BeginAsync(ct);
            long started = Stopwatch.GetTimestamp();
            var jobs = await SubmitMatrixAsync(task, data.Name, split, db,
                () => SubmitDesktopAsync(data, task, initial, modelUrl, options, ct, path, profile), ct, connectProviders);
            var elapsed = Stopwatch.GetElapsedTime(started);
            if (profile != null) _grants.VerifyProfile(task, profile, jobs);
            var leases = await ReadLeases(db, task).ToArrayAsync(ct);
            if (measurements != null)
                await measurements.ReportAsync(leases, data.Name, split.ToString(), elapsed, ct);
            var execution = await VerifyMatrixAsync(db, task, jobs, split, data.Digest, 1, false, ct, batches: data.Batches,
                attention: (split is Split.Tensor or Split.InputTensor) && (data.Name is "onnx-bert" or "portable-bert")
                    ? data : null, assignments: leases);
            if (intervals)
                await VerifyRecurrentProgramsAsync(db, task, data, split, jobs, leases, ct);
            if (ModelCase.IsQuantized(data.Name))
                await VerifyQuantizedProgramsAsync(data, (await ReadPlans(db, task).ToArrayAsync(ct)).Single(),
                    split, jobs, leases, ct);
            if (replay != null)
                await VerifyRepeatedStageAsync(task, jobs, await replay.WaitAsync(TimeSpan.FromSeconds(5), ct), ct);
            var finals = jobs.Where(job => job.ExecutionSpec?.Partition?.IsTerminal == true)
                .OrderBy(job => job.ExecutionSpec!.Shard!.Index).ToArray();
            if (split == Split.SharedAdaptive) data = data with { Batches = finals.Length };
            Check(finals.Length == data.Batches, "Wrong number of inference microbatches.");
            await VerifyDownloadsAsync(data, finals, _outsiderToken ?? provider, new FrontendProbe(task, data.Batches), ct);
            Console.WriteLine($"PASS inference {data.Name} split={split}, {execution.Runs} runs, " +
                $"{execution.Remote} cross-PC links, batch={data.Batches}.");
            count += execution.Runs;
        }
        if (strategies) await VerifyRejectedWidthsAsync(source!, path, db, ct);
        return count;
    }

    // A native ONNX upload uses its signature directly. Captures add the sender's
    // portability requirement even when all lowered operations are standard ONNX.
    private static KernelProfileDto? ReadProfile(ModelCase data, CancellationToken ct)
    {
        using var stream = new MemoryStream(data.Model, writable: false);
        var profile = new OnnxSignatureReader(stream, ct).Read().KernelProfile;
        if (ArchitectureProfile.Generation(data.Name) || data.Name == "portable-bert")
            profile = KernelProfileDto.ForCapture(profile);
        if (ModelCase.IsQuantized(data.Name) && (profile?.Operators !=
            (KernelProfileDto.Quantized | KernelProfileDto.SpecializedShapes) ||
            profile.CpuOnly != (data.Name == ModelCase.ExtendedProjection)))
            throw new InvalidDataException("A fused or quantized kernel capability was lost.");
        if (profile != null && !KernelRuntimeDto.Current.Supports(profile))
            throw new InvalidDataException("The generated graph requires an unavailable runtime profile.");
        return profile;
    }

    // Balance cold starts across architectures and scopes. Each placement runs first once
    // per architecture and once per scope, using fresh desktop processes for every trial.
    private Split[] TrialOrder(string name)
    {
        if (name == "recurrence-migration") return [Split.Intervals3];
        if (name == "recurrence" || ArchitectureProfile.Generation(name))
            return TrialOrder(Split.Inputs, name switch { "generation-causal" or "generation-audio" => 1,
                    "generation-seq2seq" => 2, _ => 0 },
                Split.Intervals2, Split.Intervals3);
        int model = name switch
        {
            "temporal" or ModelCase.ExtendedProjection => 0,
            "chamfer" or "quantized" => 1, "volume" or "quantized-packed" => 2,
            _ => throw new InvalidDataException()
        };
        return TrialOrder(Split.Inputs, model);
    }

    private async Task VerifyRejectedWidthsAsync(ModelCase fixture, string path, AppDbContext db, CancellationToken ct)
    {
        foreach (int width in new[] { 1, 5 })
        {
            Guid task = Guid.NewGuid(), initial = Guid.NewGuid();
            string model = await UploadAsync(task, initial, TaskUploadFileType.Model, "model", "onnx", fixture.Model, ct, path);
            try
            {
                await SubmitDesktopAsync(fixture, task, initial, model,
                    new PartitioningOptionsDto { Enabled = true, TensorParallel = true, RequestedStageCount = width }, ct, path);
            }
            catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.BadRequest)
            {
                Check((await ReadLeases(db, task).ToArrayAsync(ct)).Length == 0, "A rejected task acquired a lease.");
                Console.WriteLine($"PASS refused tensor width {width}, HTTP 400, no leases.");
                continue;
            }
            throw new InvalidDataException("A tensor plan with an unsupported width was accepted.");
        }
    }

    private static ModelCase PairedFixture(string fixtures, bool onnxSource)
    {
        string capture = Path.Combine(fixtures, "paired-transformers");
        string direct = Path.Combine(fixtures, "paired-onnx");
        byte[] ReadBoth(string name, bool graph = false)
        {
            byte[] binary = File.ReadAllBytes(Path.Combine(direct, name));
            byte[] portable = File.ReadAllBytes(Path.Combine(graph ? Path.Combine(capture, "inference") : capture, name));
            Check(binary.AsSpan().SequenceEqual(portable), $"The PyTorch and ONNX sources differ for {name}.");
            return onnxSource ? binary : portable;
        }
        byte[] model = ReadBoth("model.onnx", graph: true);
        var proof = CaptureManifest.Verify(File.ReadAllBytes(Path.Combine(capture, "inference", "manifest.json")), model);
        Check(proof.Mode == "inference", "Missing paired inference graph.");
        var files = new[] { "input_ids", "attention_mask" }.ToDictionary(name => name,
            name => ReadBoth(name + ".npy"));
        var reference = NumpyTensor.Decode("logits", ReadBoth(Path.Combine("expected", "logits.npy")))
            .AsTensor<float>();
        return new ModelCase(onnxSource ? "onnx-bert" : "portable-bert", model, files, new Dictionary<string, ModelCase.Reference>
            { ["logits"] = new(reference.Dimensions.ToArray(), reference.ToArray()) }, 1);
    }

    private static ModelCase ProjectionFixture()
    {
        // Odd hidden width and nonzero biases make dropped columns and repeated biases visible.
        var model = Graphs.Model("simple");
        var graph = model.Graph;
        graph.Input.Add(Graphs.Tensor("x", 1, "batch", 3));
        graph.Output.Add(Graphs.Tensor("y", 1, "batch", 2));
        var input = Enumerable.Range(0, 12).Select(i => (i - 7) * .25f).ToArray();
        var weight = Weight("W", 3, 5);
        var bias = Weight("b", 5);
        var second = Weight("U", 5, 2);
        graph.Node.Add(Graphs.Op("Gemm", ["x", "W", "b"], "hidden"));
        graph.Node.Add(Graphs.Op("Relu", ["hidden"], "activation"));
        graph.Node.Add(Graphs.Op("MatMul", ["activation", "U"], "y"));
        var expected = new float[8];
        for (int row = 0; row < 4; row++)
        for (int feature = 0; feature < 5; feature++)
        {
            float value = bias[feature];
            for (int i = 0; i < 3; i++) value += input[3 * row + i] * weight[5 * i + feature];
            for (int j = 0; j < 2; j++) expected[2 * row + j] += Math.Max(0, value) * second[2 * feature + j];
        }
        return new ModelCase("simple-projection", model.ToByteArray(),
            new() { ["x"] = NumpyTensor.Encode(input, [4, 3], 1024) },
            new Dictionary<string, ModelCase.Reference> { ["y"] = new([4, 2], expected) }, 1);

        float[] Weight(string name, params long[] dimensions)
        {
            var values = Enumerable.Range(0, checked((int)dimensions.Aggregate(1L, (n, d) => n * d)))
                .Select(i => (i % 7 - 2) * .5f).ToArray();
            graph.Initializer.Add(new TensorProto { Name = name, DataType = 1, Dims = { dimensions }, FloatData = { values } });
            return values;
        }
    }
}
