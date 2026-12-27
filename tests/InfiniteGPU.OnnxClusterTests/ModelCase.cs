using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using InfiniteGPU.PartitionTests;
using Onnx;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial record ModelCase(string Name, byte[] Model, Dictionary<string, byte[]> Files,
    IReadOnlyDictionary<string, ModelCase.Reference> Expected, int Batches)
{
    internal sealed record Reference(int[] Shape, Array Values);
    internal const int Stages = 3;
    internal long TargetBytes => Budget(Model);
    private static long Budget(byte[] model) => Math.Max(64L << 20, 2 * model.LongLength);
    internal bool Automatic => Name == "Projection";
    internal bool Pinned => Name == "PinnedMiniLM";

    internal static ModelCase Projection()
    {
        const int rows = 3072, columns = 2048;
        var m = Graphs.Model("projection");
        m.Graph.Input.Add(Graphs.Tensor("x", 1, 1, rows));
        float[] weights = new float[rows * columns];
        for (int i = 0; i < columns; i++)
            weights[(i * 13 % rows) * columns + i] = 1 + i % 7;
        m.Graph.Initializer.Add(new TensorProto
        {
            Name = "weights", DataType = 1, Dims = { rows, columns },
            RawData = ByteString.CopyFrom(System.Runtime.InteropServices.MemoryMarshal.AsBytes(weights.AsSpan()))
        });
        m.Graph.Node.Add(Graphs.Op("MatMul", ["x", "weights"], "y"));
        m.Graph.Output.Add(Graphs.Tensor("y", 1, 1, columns));
        return Build("Projection", m.ToByteArray(),
            [Input("x", Enumerable.Range(0, rows).Select(i => (float)i).ToArray(), 1, rows)], 1);
    }

    internal static ModelCase TinyStories(string directory)
    {
        // onnx-community/TinyStories-1M-ONNX at b873615e9ceb8f2cdb6c14a90641c99052fa4a7f.
        var model = ReadVerified(Path.Combine(directory, "tinystories.onnx"),
            "593db3ed55fb5afe4bd6549c9c0cc210f34706451cfe4638c707875d570b4eb3");
        using var tokenizer = JsonDocument.Parse(ReadVerified(Path.Combine(directory, "tokenizer.json"),
            "1fe93b6152957cf9cfd6d89002467f789ce8b3f3e000b3a2edf27c808ddd0b9e"));
        var vocab = tokenizer.RootElement.GetProperty("model").GetProperty("vocab");
        long Id(string term) => vocab.GetProperty(term).GetInt64();
        if (Id("Ġtime") != 640) throw new InvalidDataException("Unexpected vocabulary.");
        string[] articles = ["Ġa", "Ġan", "Ġthe", "Ġa"];
        int rows = articles.Length;
        var ids = articles.SelectMany(article => new[] { Id("Once"), Id("Ġupon"), Id(article) }).ToArray();
        var feeds = new List<NamedOnnxValue>
        {
            Input("input_ids", ids, rows, 3),
            Input("attention_mask", Enumerable.Repeat(1L, ids.Length).ToArray(), rows, 3),
            Input("position_ids", Enumerable.Range(0, ids.Length).Select(i => (long)(i % 3)).ToArray(), rows, 3)
        };
        for (int layer = 0; layer < 8; layer++)
            foreach (var member in new[] { "key", "value" })
                feeds.Add(Input($"past_key_values.{layer}.{member}", Array.Empty<float>(), rows, 16, 0, 4));
        return Build("TinyStories", model, feeds.ToArray(), batches: rows);
    }

    internal static ModelCase MiniLm(string directory)
    {
        var model = ReadVerified(Path.Combine(directory, "minilm.onnx"),
            "afdb6f1a0e45b715d0bb9b11772f032c399babd23bfc31fed1c170afc848bdb1");
        // DynamicQuantizeLinear uses a range calculated over the entire input tensor.
        return Build("MiniLM", model,
        [
            Input("input_ids", new long[] { 101, 7592, 2088, 999, 102, 101, 7592, 2045, 1012, 102 }, 2, 5),
            Input("attention_mask", Enumerable.Repeat(1L, 10).ToArray(), 2, 5),
            Input("token_type_ids", new long[10], 2, 5)
        ], batches: 1);
    }

    internal static async Task<ModelCase> ExternalMiniLmAsync(string directory, CancellationToken ct)
    {
        const string repository = "onnx-community/all-MiniLM-L6-v2-ONNX";
        const string revision = "aff7a1dc4e8a1ea593e6ea21e95c22ef0a25966f";
        const long maximum = 128L << 20;
        const string digest = "b08d1c99d9c9004e7a4a6cf8dd5d15c88cadde88fbf43ebf958cf4c0f489eb45";
        var cache = Path.Combine(directory, "external-minilm.onnx");
        if (File.Exists(cache)) return ExternalInputs(ReadVerified(cache, digest));
        var scratch = Directory.CreateTempSubdirectory("InfiniteGPU-External-");
        try
        {
            using var hub = new HubClient();
            var source = Path.Combine(scratch.FullName, "graph.onnx");
            var graph = await hub.DownloadGraphAsync(repository, revision, "onnx/model.onnx", source, maximum, ct);
            if (graph.Digest != "2f019cf6217537cc4bfc7f5192f21dea1e18445177edaab0bc6163a813e5c7a1")
                throw new InvalidDataException("Unexpected MiniLM graph digest.");
            var model = await OnnxPackage.PrepareAsync(hub, graph, source, scratch.FullName, maximum, ct);
            using (var weights = File.OpenRead(Path.Combine(scratch.FullName, "graph-0.weights")))
                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(weights, ct)) !=
                    "60c758432aa596c30a122942dfe594c457d4d713f890926f1c5f920bd496c8de")
                    throw new InvalidDataException("Unexpected MiniLM weights digest.");
            var payload = await File.ReadAllBytesAsync(model.Path, ct);
            var signature = new OnnxSignatureReader(new MemoryStream(payload), ct, true).Read();
            if (signature.Inputs.Count != 3 || signature.Outputs.Count != 1)
                throw new InvalidDataException("Incomplete graph after weight resolution.");
            Console.WriteLine($"PASS {graph.Bytes} graph bytes and 90261504 external bytes to {payload.Length} ONNX bytes. " +
                Convert.ToHexStringLower(SHA256.HashData(payload)));
            TensorCodec.Verify(payload, digest);
            if (Directory.Exists(directory)) File.Copy(model.Path, cache, overwrite: false);
            return ExternalInputs(payload);
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static ModelCase ExternalInputs(byte[] payload) => Build("ExternalMiniLM", payload,
    [
        Input("input_ids", new long[]
        {
            101, 7592, 2088, 999, 102, 101, 7592, 2045, 1012, 102,
            101, 1045, 2572, 2182, 102, 101, 2023, 2003, 1037, 102
        }, 4, 5),
        Input("attention_mask", Enumerable.Repeat(1L, 20).ToArray(), 4, 5),
        Input("token_type_ids", new long[20], 4, 5)
    ], batches: 4);

    internal static ModelCase Bert(string directory)
    {
        // optimum-intel-internal-testing/tiny-random-bert at 8301186e0724d418a8d4f5eb17011c9226f5b766.
        var model = ReadVerified(Path.Combine(directory, "bert.onnx"),
            "083459756ab4f6e37a2ebbd0c9ab4cebbda7638d2015958dd2a7ac9047588f93");
        const int rows = 13, columns = 32;
        // Every row is distinguishable, including the last one in each uneven microbatch.
        int[] shape = [rows, columns];
        var ids = Enumerable.Range(1, rows * columns).Select(i => (long)(4 + i % 127)).ToArray();
        return Build("BERT", model,
        [
            Input("input_ids", ids, shape),
            Input("attention_mask", Enumerable.Repeat(1L, ids.Length).ToArray(), shape),
            Input("token_type_ids", new long[ids.Length], shape)
        ], batches: 4);
    }

    private static byte[] ReadVerified(string path, string digest)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is <= 0 or > 128 * 1048576 ||
            (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Expected a pinned local model in the offline fixtures directory.");
        byte[] model = File.ReadAllBytes(path);
        TensorCodec.Verify(model, digest);
        return model;
    }

    private static NamedOnnxValue Input<T>(string name, T[] data, params int[] shape) =>
        NamedOnnxValue.CreateFromTensor(name, new DenseTensor<T>(data, shape));

    internal static ModelCase Collective(CollectiveFixture fixture) =>
        Build(fixture.Name, fixture.Model, fixture.Inputs, 1, checkStages: false);

    internal static ModelCase Shared(int rows, int batches)
    {
        var fixture = SharedInputFixture.Create(rows);
        return Build("shared-inputs", fixture.Model.ToByteArray(), fixture.Inputs, batches, checkStages: false);
    }

    private static ModelCase Build(string name, byte[] model, NamedOnnxValue[] inputs, int batches, bool checkStages = true)
    {
        if (checkStages && name != "Projection" && Graphs.Compiler.CompileStages(model, inputs, Budget(model),
                Stages, microBatchCount: batches).Count() != Stages)
            throw new InvalidDataException("Unexpected ONNX stage count.");
        var files = InputFiles(inputs);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(model, options);
        using var result = session.Run(inputs);
        var outputs = result.ToDictionary(o => o.Name, o => new Reference(o.AsTensor<float>().Dimensions.ToArray(),
            o.AsTensor<float>().ToArray()), StringComparer.Ordinal);
        return new ModelCase(name, model, files, outputs, batches);
    }

    internal static Dictionary<string, byte[]> InputFiles(IEnumerable<NamedOnnxValue> inputs)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var input in inputs)
        {
            var value = InferenceTensors.Copy(input, 16 << 20);
            files.Add(input.Name, NumpyTensor.Encode(value.Data!, value.Dimensions!, 16 << 20));
        }
        return files;
    }

    internal string Digest => Convert.ToHexStringLower(SHA256.HashData(Model));
}
