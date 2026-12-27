using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace InfiniteGPU.PartitionTests;

internal sealed partial record ProcessorFixture
{
    internal const int Rows = 5;

    internal async Task<TokenDecoder> VerifyGenerationRequestAsync(CheckpointSnapshot snapshot, CaptureManifest manifest,
        NamedOnnxValue[] initial, string root, CancellationToken token)
    {
        if (!Generate) throw new InvalidDataException("This sample does not generate text.");
        using var reply = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "reply.json"), token));
        var result = reply.RootElement.GetProperty("processor");
        if (Kind == InputProcessor.Text)
        {
            var text = Spec.Deserialize<LibraryText>(JsonSerializerOptions.Web)!;
            var (tokens, report) = text.Inputs(snapshot, manifest, result);
            if (report.Decoder != null && initial.Length == tokens.Count &&
                initial.All(t => t.AsTensor<long>().SequenceEqual(tokens[t.Name]))) return report.Decoder;
        }
        else
        {
            var settings = Spec.GetProperty("generation").Deserialize<TextGeneration>(JsonSerializerOptions.Web);
            var arrays = new byte[initial.Length][];
            for (int i = 0; i < arrays.Length; i++)
                arrays[i] = await File.ReadAllBytesAsync(Path.Combine(root, "out", $"processor{i:000}.bin"), token);
            var media = LibraryMedia.Inputs(snapshot, manifest, result, arrays, token, generation: settings);
            if (media.Decoder != null && initial.Length == media.Tensors.Count &&
                initial.All(input => media.Tensors[input.Name].AsSpan().SequenceEqual(
                    File.ReadAllBytes(Path.Combine(root, input.Name + ".npy"))))) return media.Decoder;
        }
        throw new InvalidDataException("The generated inputs do not match the processor.");
    }

    internal static NamedOnnxValue[] GenerationInputs(IReadOnlyCollection<NamedOnnxValue> initial,
        int offset = 0, int rows = Rows) => initial.Select(item =>
            item.Value is Tensor<float> media ? Rotate(item.Name, media, offset, rows, true) :
            Rotate(item.Name, item.AsTensor<long>(), offset, rows, item.Name == "input_ids")).ToArray();

    // Mirror the PyTorch references. Each image shifts along its horizontal axis.
    private static NamedOnnxValue Rotate<T>(string name, Tensor<T> original, int offset, int rows, bool shift)
    {
        if (original.Dimensions is not [1, .., > 0]) throw new InvalidDataException("A single input is required.");
        int[] shape = original.Dimensions.ToArray();
        int width = shape[^1], stride = checked((int)original.Length);
        shape[0] = rows;
        var data = new T[checked(rows * stride)];
        for (int row = 0; row < rows; ++row)
        {
            int rotation = shift ? row + offset : 0;
            for (int start = 0; start < stride; start += width)
                for (int col = 0; col < width; ++col)
                    data[row * stride + start + col] = original.GetValue(start + (col + rotation) % width);
        }
        return Graphs.Input(name, data, shape);
    }

    // Older synthetic captures have one PyTorch result. Newer captures include
    // a second reference for all five prompts, including their input tensors.
    internal static int VerifyGeneration(string root, IEnumerable<NamedOnnxValue> inputs,
        IReadOnlyDictionary<string, Tensor<long>> outputs)
    {
        using var oracle = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "expected.json")));
        if (!outputs.Keys.ToHashSet().SetEquals(["generated_ids", "generated_length"]))
            throw new InvalidDataException("Both token identifiers and lengths are required.");
        foreach (var (name, tensor) in outputs)
        {
            var port = oracle.RootElement.GetProperty(name);
            var shape = port.GetProperty("shape").Deserialize<int[]>()!;
            var first = FlattenIntegers(port.GetProperty("values")).ToArray();
            if (shape.Length == 0 || shape[0] != 1 || tensor.Dimensions[0] != Rows ||
                !tensor.Dimensions[1..].SequenceEqual(shape.AsSpan(1)) || first.Length * Rows != tensor.Length ||
                !tensor.Take(first.Length).SequenceEqual(first))
                throw new InvalidDataException($"Generation disagrees with PyTorch for {name}.");
        }
        string folder = Path.Combine(root, "cases", $"batch{Rows}");
        if (!Directory.Exists(folder)) return 1;
        foreach (var input in inputs)
            if (input.Value is Tensor<float> media) Verify(folder, input.Name, media);
            else Verify(folder, input.Name, input.AsTensor<long>());
        foreach (var (name, actual) in outputs) Verify(Path.Combine(folder, "expected"), name, actual);
        return Rows;

        static void Verify<T>(string folder, string name, Tensor<T> actual)
        {
            var expected = NumpyTensor.DecodeOwned(name, File.ReadAllBytes(Path.Combine(folder, name + ".npy"))).AsTensor<T>();
            if (!expected.Dimensions.SequenceEqual(actual.Dimensions) || !expected.SequenceEqual(actual))
                throw new InvalidDataException($"The five-prompt PyTorch execution disagrees for {name}.");
        }
    }

    internal static IEnumerable<long> FlattenIntegers(JsonElement item) =>
        item.ValueKind == JsonValueKind.Array ? item.EnumerateArray().SelectMany(FlattenIntegers) : [item.GetInt64()];
}
