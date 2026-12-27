using System.Diagnostics;
using System.Text.Json;
using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Isolation;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.PartitionTests;
using Microsoft.ML.OnnxRuntime;
using Onnx;

namespace InfiniteGPU.IsolationTests;

internal static partial class Program
{
    private const int ImageReservation = 8 << 20;
    private sealed record ImageObservation(string Case, long Opset, string Format, int EncodedBytes,
        int[] Dimensions, int ComparedBytes, int DirectMaxError, int PartitionedMaxError, long AdmittedBytes,
        long TransferBytes);

    // Independent of the native-ORT corpus runner. Every decode, including a one-node graph,
    // executes in the real bounded child. The trusted local wheel supplies the expected tensor.
    private static async Task VerifyImageDecoders(string root, string? report)
    {
        Check(InferenceProcess.HasCpuExtension, "The isolated extended CPU library is required.");
        var start = DateTimeOffset.UtcNow;
        var settings = Settings();
        settings.TransferSeconds = 120;
        settings.SessionIdleSeconds = 120;
        using var first = new InferenceWorkerPool(settings);
        using var second = new InferenceWorkerPool(settings);
        var task = Guid.NewGuid();
        var rows = new List<ImageObservation>();
        var ordinary = IdentityBytes(26);
        var bytes = Ppm(3, 2);
        var pass = await first.ExecuteAsync(ordinary, [Feed("source", bytes, bytes.Length)], task, null,
            WorkerDevice.Cpu, ImageReservation, default);
        Check(((byte[])pass.Outputs.Single().Data!).SequenceEqual(bytes), "A regular uint8 vector was decoded.");
        int originalProcess = first.ActiveId!.Value;
        RequireModules(originalProcess, decoded: false);
        foreach (var directory in Directory.EnumerateDirectories(root, "test_image_decoder_*").Order(StringComparer.Ordinal))
        {
            foreach (var dataset in Directory.EnumerateDirectories(directory, "test_data_set_*").Order(StringComparer.Ordinal))
            {
                var observation = await VerifyDecoder(directory, dataset, first, second, task);
                rows.Add(observation);
                Console.WriteLine($"PASS {observation.Case} direct and two-stage, {observation.ComparedBytes} values each.");
            }
        }
        Check(rows.Count >= 9 && rows.Select(r => r.Format).Distinct().Count() == 3, "Incomplete ONNX decoder corpus.");
        Check(first.ActiveId == originalProcess && first.ActiveId != second.ActiveId, "The two child roles were not isolated.");
        RequireModules(originalProcess, decoded: true);
        RequireModules(second.ActiveId!.Value, decoded: false);
        RequireModules(Environment.ProcessId, decoded: false);
        int secondStarts = second.Starts;
        second.Release(cancelActive: true);
        await VerifyImageGuards(first, task);
        if (!string.IsNullOrEmpty(report))
        {
            var data = new
            {
                schema = 1, start, end = DateTimeOffset.UtcNow, platform = "win-x64",
                runtime = KernelRuntimeDto.CpuVersion, library = "OpenCvSharp4 4.11.0.20250507",
                scope = "Local ONNX wheel, CPU AppContainers, IGT handoff on one host. No network or Python.",
                cases = rows.Count, comparisons = 2 * rows.Count, bytesCompared = 2 * rows.Sum(x => x.ComparedBytes),
                first.Starts, first.Replacements, first.Reuses, secondStarts,
                guardChecks = true, nativeModulesChecked = true, rows
            };
            await using var target = new FileStream(report, FileMode.CreateNew, FileAccess.Write);
            await JsonSerializer.SerializeAsync(target, data, JsonSerializerOptions.Web);
        }
        Console.WriteLine($"PASS isolated ImageDecoder, {rows.Count} examples, two CPU processes, no in-process decode.");
    }

    private static async Task<ImageObservation> VerifyDecoder(string directory, string dataset,
        InferenceWorkerPool first, InferenceWorkerPool second, Guid task)
    {
        var path = Path.Combine(directory, "model.onnx");
        var model = Read(path);
        var source = ModelProto.Parser.ParseFrom(model);
        var op = source.Graph.Node.Single();
        var declaration = source.Graph.Input.Single();
        var profile = GraphRequirements.Inspect(source);
        var preview = Graphs.Parser.GetInputOutputNames(path);
        Check(ImageDecoderPlan.Matches(op) && profile is { CpuOnly: true } && !profile.AllowsPlacement(true, false) &&
            profile == preview.KernelProfile && KernelRuntimeDto.Current.Supports(profile) &&
            preview.Inputs is [{ EncodedImage: true }] && preview.Outputs is [{ EncodedImage: false }],
            "Image admission and scheduling disagree.");
        var input = TensorProto.Parser.ParseFrom(Read(Path.Combine(dataset, "input_0.pb")));
        var reference = TensorProto.Parser.ParseFrom(Read(Path.Combine(dataset, "output_0.pb")));
        Check(input.DataType == 2 && reference.DataType == 2 && input.Dims.Count == 1 &&
            input.Dims[0] == input.RawData.Length && reference.Dims.Count == 3 &&
            reference.RawData.Length == TensorLayout.Elements(reference.Dims.ToArray()), "Unexpected ONNX image example.");
        byte[] encoded = input.RawData.ToByteArray();
        var feed = ModelInputs.EncodedImage(ModelInputs.ImagePorts(model, default), declaration.Name, encoded, ImageReservation);
        var stage = Graphs.Compiler.Compile(model, [feed], ImageReservation, 1).Single();
        Check(model.AsSpan().SequenceEqual(stage.ModelBytes), "The compiler replaced an original decoder graph.");
        var actual = await first.ExecuteAsync(stage.ModelBytes, [feed], task, null, WorkerDevice.Cpu,
            ImageReservation, default);
        int[] shape = reference.Dims.Select(x => checked((int)x)).ToArray();
        byte[] expected = reference.RawData.ToByteArray();
        int direct = Compare(actual, op.Output[0], shape, expected);

        // A genuine graph cut over the decoded tensor. The name deliberately conflicts
        // with a candidate private input, so it must be preserved through graph rewrites.
        const string edge = "__ig_pixels_0";
        string output = op.Output[0];
        op.Output[0] = edge;
        source.Graph.Node.Add(Graphs.Op("Transpose", [edge], output));
        source.Graph.Output[0] = Graphs.Tensor(output, 2, shape[2], shape[1], shape[0]);
        var parts = Graphs.Compiler.Compile(source.ToByteArray(), [feed], ImageReservation, 2);
        Check(parts.Count == 2 && parts[0].OutputNames.SequenceEqual([edge]) &&
            parts[1].TransferBytes == expected.Length && parts[1].InputNames.SequenceEqual([edge]),
            "Incorrect decoded image boundary.");
        var raster = await first.ExecuteAsync(parts[0].ModelBytes, [feed], task, null, WorkerDevice.Cpu,
            ImageReservation, default);
        var pixels = raster.Outputs.Single();
        var igt = TensorCodec.Encode(pixels.Data!, pixels.Dimensions!, ImageReservation);
        var result = await second.ExecuteAsync(parts[1].ModelBytes, [TensorCodec.DecodeOwned(edge, igt)], task, null,
            WorkerDevice.Cpu, ImageReservation, default);
        byte[] transposed = new byte[expected.Length];
        for (int h = 0; h < shape[0]; h++)
            for (int w = 0; w < shape[1]; w++)
                for (int c = 0; c < shape[2]; c++)
                    transposed[(c * shape[1] + w) * shape[0] + h] = expected[(h * shape[1] + w) * shape[2] + c];
        int split = Compare(result, output, [shape[2], shape[1], shape[0]], transposed);
        return new(Path.GetFileName(directory), source.OpsetImport.Single().Version, ImageDecoderPlan.Format(op).ToString(),
            encoded.Length, shape, expected.Length, direct, split, stage.EstimatedMemoryBytes, parts[1].TransferBytes);

        static byte[] Read(string path)
        {
            if (new FileInfo(path).Length is <= 0 or > ImageReservation) throw new InvalidDataException("Fixture size.");
            return File.ReadAllBytes(path);
        }
    }

    private static int Compare(OnnxInferenceResult result, string name, int[] expectedShape, byte[] expected)
    {
        var output = result.Outputs.Single();
        Check(result.Device == "cpu" && output.Name == name && output.ElementType == "uint8" &&
            output.Dimensions!.SequenceEqual(expectedShape) && output.Data is byte[] pixels && pixels.Length == expected.Length,
            "The image output changed type, name, shape or device.");
        var data = (byte[])output.Data!;
        int maximum = 0;
        for (int i = 0; i < expected.Length; i++) maximum = Math.Max(maximum, Math.Abs(expected[i] - data[i]));
        Check(maximum == 0, $"Incorrect image pixels, maximum absolute byte error {maximum}.");
        return maximum;
    }

    private static void RequireModules(int pid, bool decoded)
    {
        using var process = Process.GetProcessById(pid);
        var names = process.Modules.Cast<ProcessModule>().Select(m => m.ModuleName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Check(names.Contains("OpenCvSharpExtern.dll") == decoded &&
            !names.Any(s => s.StartsWith("python", StringComparison.OrdinalIgnoreCase) ||
                            s.StartsWith("opencv_videoio", StringComparison.OrdinalIgnoreCase)),
            "Incorrect native module isolation for an ONNX image graph.");
    }
}
