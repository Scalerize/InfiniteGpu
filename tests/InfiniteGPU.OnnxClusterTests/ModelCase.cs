using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using InfiniteGPU.Desktop.Services.Inference;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed record ModelCase(string Name, byte[] Model, Dictionary<string, byte[]> Files,
    IReadOnlyDictionary<string, ModelCase.Reference> Expected, int Batches)
{
    internal sealed record Reference(int[] Shape, float[] Values);
    internal const int Stages = 3;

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
        if (!file.Exists || file.Length is <= 0 or > 32 * 1048576 ||
            (file.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Expected a pinned local model in the offline fixtures directory.");
        byte[] model = File.ReadAllBytes(path);
        TensorCodec.Verify(model, digest);
        return model;
    }

    private static NamedOnnxValue Input<T>(string name, T[] data, params int[] shape) =>
        NamedOnnxValue.CreateFromTensor(name, new DenseTensor<T>(data, shape));

    private static ModelCase Build(string name, byte[] model, NamedOnnxValue[] inputs, int batches)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var input in inputs)
        {
            var value = InferenceTensors.Copy(input, 16 << 20);
            files.Add(input.Name, NumpyTensor.Encode(value.Data!, value.Dimensions!, 16 << 20));
        }
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(model, options);
        using var result = session.Run(inputs);
        var outputs = result.ToDictionary(o => o.Name, o => new Reference(o.AsTensor<float>().Dimensions.ToArray(),
            o.AsTensor<float>().ToArray()), StringComparer.Ordinal);
        return new ModelCase(name, model, files, outputs, batches);
    }

    internal string Digest => Convert.ToHexStringLower(SHA256.HashData(Model));
}
