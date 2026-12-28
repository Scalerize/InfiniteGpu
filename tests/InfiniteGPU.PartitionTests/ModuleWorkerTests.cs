using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Xunit;
using Xunit.Abstractions;

[assembly: SupportedOSPlatform("windows")]

namespace InfiniteGPU.PartitionTests;

/// <summary>Real AppContainer processes, pinned sources and private CPU execution only.</summary>
public sealed class ModuleWorkerTests(ITestOutputHelper log)
{
    private const string TwinHead = "1b5b2cd5d1f69ca141a446dfb95242cdd8a89dc7eb013668a00735af4f9f020a";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BranchUsesOnlyTheInputsStepAndDelegatesExactlyTheChosenPath(bool positive)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = limit.Token;
        var draft = await Model(DelegationFixture.ReadFixture("ReviewedFixture", "BRANCH", DelegationFixture.Digest),
            """
            {"version":1,"source":{"kind":"module","path":"model.py"},
             "inputs":[{"name":"x","shape":[2,2],"dtype":"float32","file":"absent.npy"}],
             "outputs":["prediction","loss"]}
            """u8.ToArray(), true, ct);
        var port = Assert.Single(draft.Review.Inputs);
        Assert.False(port.HasValue);
        float[] x = positive ? [.2f, 1.4f, .3f, -.1f] : [-.2f, -1.4f, -.3f, .1f];
        byte[] tensor = positive
            ? ModuleInputCodec.EncodeJson(port, "[[0.2,1.4],[0.3,-0.1]]", 1024, ct)
            : NumpyTensor.Encode(x, [2, 2], 1024);
        var bundle = await draft.WithInputsAsync(new Dictionary<string, byte[]> { [port.Name] = tensor }, ct);
        Assert.Equal(DelegationFixture.Digest, bundle.SourceSha256);
        Assert.NotEqual(draft.RequestSha256, bundle.RequestSha256);
        Assert.True(Assert.Single(bundle.Review.Inputs).HasValue);
        var executor = new ObservedExecutor();
        byte[] result = await DelegatedModule.RunAsync(bundle, executor, 2, ct);
        Assert.Collection(executor.Calls,
            gate => Assert.Equal(new[] { FxOp.Sum, FxOp.Greater }, gate),
            branch => Assert.Equal(new[] { FxOp.Multiply, positive ? FxOp.Sin : FxOp.Square, FxOp.Mean }, branch));

        using var zip = new ZipArchive(new MemoryStream(result), ZipArchiveMode.Read);
        using var manifest = JsonDocument.Parse(zip.GetEntry("manifest.json")!.Open());
        var root = manifest.RootElement;
        Assert.Equal(bundle.SourceSha256, root.GetProperty("sourceSha256").GetString());
        Assert.Equal(bundle.RequestSha256, root.GetProperty("requestSha256").GetString());
        var outputs = root.GetProperty("outputs");
        Assert.Equal(2, outputs.GetArrayLength());
        var prediction = Read(0, "prediction");
        var loss = Assert.Single(Read(1, "loss"));
        Assert.Equal(x.Length, prediction.Length);
        for (int i = 0; i < x.Length; i++)
        {
            float value = x[i] * (i % 2 == 0 ? 2f : -.5f);
            float expected = positive ? MathF.Sin(value) : value * value;
            Assert.InRange(MathF.Abs(prediction[i] - expected), 0, 1e-6f);
        }
        Assert.InRange(MathF.Abs(loss - prediction.Average()), 0, 1e-6f);
        log.WriteLine("BRANCH in AppContainer, 0 NPY at Model, {0} in Inputs. Verified two FX replies and both result tensors. {1}",
            positive ? "JSON" : "NPY", string.Join(" / ", executor.Calls.Select(call => string.Join(", ", call))));

        float[] Read(int index, string name)
        {
            var item = outputs[index];
            Assert.Equal(name, item.GetProperty("name").GetString());
            using var buffer = new MemoryStream();
            using var stream = zip.GetEntry(item.GetProperty("file").GetString()!)!.Open();
            stream.CopyTo(buffer);
            return NumpyTensor.DecodeOwned(name, buffer.ToArray()).AsTensor<float>().ToArray();
        }
    }

    [Fact]
    public async Task ExportCreatesItsOwnExamplesAndKeepsTheBatchDimensionDynamic()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = limit.Token;
        var (bundle, program) = await Export(false, ct);
        var graph = LocalModuleGraph.Verify(bundle, program.Graph, program.Manifest, ct);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(graph.Graph, options);
        foreach (int batch in new[] { 1, 3 })
        {
            var data = Enumerable.Repeat(1f, 3 * batch).ToArray();
            var inputs = new[]
            {
                NamedOnnxValue.CreateFromTensor("x", new DenseTensor<float>(data, [batch, 3])),
                NamedOnnxValue.CreateFromTensor("target", new DenseTensor<float>([batch, 2]))
            };
            using var actual = session.Run(inputs);
            var prediction = actual.Single(v => v.Name == "prediction").AsTensor<float>().ToArray();
            var loss = Assert.Single(actual.Single(v => v.Name == "loss").AsTensor<float>());
            Assert.Equal(2 * batch, prediction.Length);
            for (int i = 0; i < prediction.Length; i++)
                Assert.InRange(MathF.Abs(prediction[i] - (i % 2 == 0 ? MathF.Tanh(-.35f) - .1f : .1f)), 0, 1e-6f);
            Assert.InRange(MathF.Abs(loss - prediction.Select(v => v * v).Average()), 0, 1e-6f);
        }
        log.WriteLine("TwinHead exported in AppContainer from model.py and request.json only. Verified source, request, " +
            "graph and both numeric ONNX outputs at batch 1 and 3. Graph bytes {0}.", graph.Graph.Length);
    }

    [Fact]
    public async Task SgdPreparationUsesGeneratedExamplesBeforeTheDataStep()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = limit.Token;
        var (bundle, program) = await Export(true, ct);
        Assert.True(bundle.PreparesTraining);
        var files = Assert.IsType<CapturedFiles>(program.Files);
        var (signature, proof) = OnnxTrainingCapture.Verify(program.Graph, program.Manifest, files.Training,
            files.Optimizer, files.Checkpoint, bundle.SourceSha256, null, ct);
        var objective = bundle.TrainingObjective(proof);
        Assert.Equal("loss", objective.Output);
        Assert.Equal(new[] { "weight" }, objective.Parameters);
        Assert.Equal(new[] { "x", "target" }, signature.Inputs.Select(port => port.Name));
        log.WriteLine("TwinHead SGD prepared in AppContainer without training samples. Verified training {0}, " +
            "optimizer {1}, initial checkpoint {2} bytes and weight selection.",
            files.Training.Length, files.Optimizer.Length, files.Checkpoint.Length);
    }

    private static async Task<(LocalModuleBundle, CapturedProgram)> Export(bool training, CancellationToken ct)
    {
        var metadata = JsonNode.Parse("""
            {"version":1,"source":{"kind":"module","path":"model.py","entry":"build"},
             "inputs":[{"name":"x","shape":["batch",3],"dtype":"float32","file":"absent.npy"},
                       {"name":"target","shape":["batch",2],"dtype":"float32","file":"missing.npy"}],
             "dimensions":{"batch":{"min":1,"max":32,"example":2}},"outputs":["prediction","loss"]}
            """)!;
        if (training) metadata["training"] = JsonNode.Parse("""{"loss":"loss","inputs":["x"],"artifacts":"sgd"}""");
        var bundle = await Model(DelegationFixture.ReadFixture("TwinHeadFixture", "AUTHOR", TwinHead),
            JsonSerializer.SerializeToUtf8Bytes(metadata), false, ct, training);
        Assert.Equal(TwinHead, bundle.SourceSha256);
        var approval = new LocalModuleApproval(Convert.FromHexString(TwinHead));
        var export = await CaptureWorker.RunAsync(Stage, LocalModuleBundle.MaximumGraphBytes, ct, approval: approval);
        var program = training ? OnnxTrainingCapture.Assemble(export, LocalModuleBundle.MaximumGraphBytes, ct) : export;
        return (bundle, program);

        void Stage(string directory)
        {
            bundle.Stage(directory, ct);
            Assert.Empty(Directory.GetFiles(directory, "*.npy"));
            using var request = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(directory, "request.json")));
            Assert.All(request.RootElement.GetProperty("inputs").EnumerateArray(),
                p => Assert.False(p.TryGetProperty("file", out _)));
        }
    }

    [Fact]
    public async Task DynamicTrainingResumesInFreshInterpreterAndUpdatesTiedWeightOnce()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
        var ct = limit.Token;
        byte[] source = DelegationFixture.ReadFixture("ReviewedFixture", "BRANCH", DelegationFixture.Digest);
        var selected = await Model(source, """
            {"version":1,"source":{"kind":"module","path":"model.py"},
             "inputs":[{"name":"x","shape":[2,2],"dtype":"float32"}],
             "outputs":["prediction","loss"],"training":{"loss":"loss","artifacts":"sgd","parameters":["scale"]}}
            """u8.ToArray(), false, ct, training: true);
        var exception = await Record.ExceptionAsync(() => CaptureWorker.RunAsync(folder => selected.Stage(folder, ct),
            LocalModuleBundle.MaximumGraphBytes, ct, true, new LocalModuleApproval(Convert.FromHexString(DelegationFixture.Digest))));
        log.WriteLine("Static capture outcome: {0}", exception?.Message ?? "unexpected success");
        float[] weights = [2, -.5f];
        float previous = float.PositiveInfinity;
        for (int epoch = 0; epoch < 2; ++epoch)
        {
            var draft = await selected.ForDelegatedTrainingAsync(ct);
            float[] x = [-.2f, -1.4f, -.3f, .1f];
            var inputs = new Dictionary<string, byte[]> { ["x"] = NumpyTensor.Encode(x, [2, 2], 1024) };
            var model = await draft.WithInputsAsync(inputs, ct);
            var executor = new ObservedExecutor(training: true);
            byte[] result = await DelegatedModule.RunAsync(model, executor, 3, ct, learningRate: .1f);
            Assert.Equal(3, executor.Calls.Count);
            Assert.Equal([RegionPhase.Forward, RegionPhase.Forward, RegionPhase.Backward], executor.Phases);
            using var zip = new ZipArchive(new MemoryStream(result), ZipArchiveMode.Read);
            byte[] Read(string name)
            {
                using var stream = zip.GetEntry(name)!.Open();
                var bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                return bytes;
            }
            float loss = BitConverter.ToSingle(Read("output001.npy").AsSpan(^4));
            Assert.True(loss < previous);
            previous = loss;
            var state = Read("state.safetensors");
            var index = InfiniteGPU.Compute.Models.SafeTensorArchive.IndexBuffer(state);
            var scale = Assert.Single(index.Values);
            Assert.Equal("scale", scale.Name);
            for (int i = 0; i < 2; ++i)
            {
                weights[i] -= .1f * .5f * weights[i] * (x[i] * x[i] + x[i + 2] * x[i + 2]);
                float actual = BitConverter.ToSingle(state.AsSpan((int)scale.Offset + i * 4));
                Assert.InRange(Math.Abs(actual - weights[i]), 0, 1e-6f);
            }
            var files = new Dictionary<string, byte[]>
            {
                ["request.json"] = Read("request.json"), ["state.safetensors"] = state, ["model.py"] = source
            };
            selected = await LocalModuleBundle.ReadAsync(files.Keys.ToArray(), false,
                (file, _, _) => Task.FromResult(files[file]), ct, prepareTraining: true, omitSamples: true);
            log.WriteLine("Epoch {0}: loss {1:R}, verified shared scale [{2:R}, {3:R}].", epoch + 1, loss, weights[0], weights[1]);
        }
        Assert.IsType<DynamicCaptureRequiredException>(exception);
    }

    private static async Task<LocalModuleBundle> Model(byte[] model, byte[] request, bool run, CancellationToken ct,
        bool training = false)
    {
        var bundle = await LocalModuleBundle.ReadAsync(["model.py", "request.json"], run,
            (path, _, _) => Task.FromResult(path switch
            {
                "model.py" => model, "request.json" => request, _ => throw new InvalidDataException("Implicit file read.")
            }), ct, prepareTraining: training, editableInputs: run, omitSamples: !run);
        Assert.Equal(2, bundle.Files.Count);
        return bundle;
    }

    private sealed class ObservedExecutor(bool training = false) : IFxExecutor
    {
        private readonly FxRegionExecutor _cpu = new(new RegionRuntime([OrtRegionBackend.Cpu(1)]), default,
            FxTensor.MaximumBytes, training);
        internal List<FxOp[]> Calls { get; } = [];
        internal List<RegionPhase> Phases { get; } = [];

        public IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct)
        {
            var result = _cpu.Execute(region, inputs, ct);
            Calls.Add([.. region.Steps.Select(step => step.Op)]);
            Phases.Add(region.ResolvePhase(training));
            return result;
        }
    }
}
