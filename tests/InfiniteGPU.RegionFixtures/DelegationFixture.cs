using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.TestHost;

public static class DelegationFixture
{
    public const string Digest = "adabb0ae23800708a2b4a4f24090c55d977aa4576cd9a600cafdf2f32558a531";
    private sealed record Source(string Sha256);
    private sealed record Output(string Name, string Role, string Dtype);
    private sealed record Proof(int Version, string Runtime, string Mode, Source Source, Output[] Outputs);

    public static byte[] ReadFixture(string resource, string name, string digest)
    {
        // Reuse the exact reviewed fixture bytes. The parent never imports any Python.
        using var content = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(content);
        string marker = name + " = \"\"\"";
        var code = reader.ReadToEnd().ReplaceLineEndings("\n");
        int start = code.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) throw new InvalidDataException("Missing reviewed fixture.");
        start += marker.Length;
        int end = code.IndexOf("\"\"\"", start, StringComparison.Ordinal);
        byte[] model = Encoding.UTF8.GetBytes(code[start..end]);
        if (!SHA256.HashData(model).AsSpan().SequenceEqual(Convert.FromHexString(digest)))
            throw new InvalidDataException("The reviewed fixture changed.");
        return model;
    }

    [SupportedOSPlatform("windows")]
    public static async Task Run(string archive, byte[] model, string digest, bool gradients, IFxExecutor executor,
        int calls, CancellationToken token, bool eager = false, string? installation = null)
    {
        await DelegatedWorker.RunAsync(installation ?? AppContext.BaseDirectory, archive, digest,
            (folder, ct) => Stage(folder, model, gradients, ct),
            (folder, ct) => Inspect(folder, digest, gradients, ct), executor, calls, token, gradients,
            disableCompilation: eager);
    }

    [SupportedOSPlatform("windows")]
    public static void Stage(string folder, byte[] model, bool gradients, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        File.WriteAllBytes(Path.Combine(folder, "model.py"), model);
        var request = """
            {"version":1,"source":{"kind":"module","path":"model.py"},
             "inputs":[{"name":"x","shape":[2,2],"dtype":"float32","file":"x.npy"}],
             "outputs":["prediction","loss"]}
            """;
        if (gradients)
            request = request[..^1] + ""","training":{"loss":"loss","inputs":["x"]}}""";
        File.WriteAllText(Path.Combine(folder, "request.json"), request);
        string header = "{'descr': '<f4', 'fortran_order': False, 'shape': (2, 2), }".PadRight(117) + "\n";
        using var file = File.Create(Path.Combine(folder, "x.npy"));
        file.Write([0x93, (byte)'N', (byte)'U', (byte)'M', (byte)'P', (byte)'Y', 1, 0, 118, 0]);
        file.Write(Encoding.ASCII.GetBytes(header));
        file.Write(MemoryMarshal.AsBytes<float>(new float[] { .2f, 1.4f, .3f, -.1f }));
    }

    [SupportedOSPlatform("windows")]
    public static async Task<byte[]> Inspect(string folder, string digest, bool gradients, CancellationToken ct)
    {
        var manifest = await CaptureFiles.ReadAsync(Path.Combine(folder, "manifest.json"), 4 << 20, ct);
        var proof = JsonSerializer.Deserialize<Proof>(manifest, JsonSerializerOptions.Web);
        if (proof is not { Version: 1, Runtime: "python", Outputs:
                [{ Name: "prediction", Role: "output", Dtype: "float32" }, { Name: "loss", Dtype: "float32" }, ..] }
            || proof.Source.Sha256 != digest || proof.Mode != (gradients ? "gradients" : "inference") ||
            proof.Outputs.Length != (gradients ? 4 : 2))
            throw new InvalidDataException("Invalid desktop proof.");
        if (gradients)
        {
            var weight = await CaptureFiles.ReadAsync(Path.Combine(folder, "output002.npy"), 4096, ct);
            var input = await CaptureFiles.ReadAsync(Path.Combine(folder, "output003.npy"), 4096, ct);
            if (proof.Outputs[2] is not { Name: "gradient0", Role: "gradient" } ||
                proof.Outputs[3] is not { Name: "inputGradient0", Role: "gradient" } ||
                LocalArray.Read(weight, "float32", true) is not [2] ||
                LocalArray.Read(input, "float32", true) is not [2, 2])
                throw new InvalidDataException("Incorrect gradient ports.");
            var dw = MemoryMarshal.Cast<byte, float>(weight.AsSpan(^8));
            var dx = MemoryMarshal.Cast<byte, float>(input.AsSpan(^16));
            float[] arguments = [.2f, 1.4f, .3f, -.1f];
            for (int j = 0; j < 2; ++j)
            {
                float scale = j == 0 ? 2 : -.5f;
                double sum = 0;
                for (int i = j; i < 4; i += 2)
                {
                    double seed = Math.Cos(arguments[i] * scale) / 4;
                    if (!(Math.Abs(dx[i] - seed * scale) < 1e-6)) throw new InvalidDataException("Input gradient mismatch.");
                    sum += seed * arguments[i];
                }
                if (!(Math.Abs(dw[j] - sum) < 1e-6)) throw new InvalidDataException("Parameter gradient mismatch.");
            }
            Console.WriteLine("PASS first-order input and tied-parameter gradients from torch.autograd.grad against analytic reference.");
        }
        var prediction = await CaptureFiles.ReadAsync(Path.Combine(folder, "output000.npy"), 4096, ct);
        var loss = await CaptureFiles.ReadAsync(Path.Combine(folder, "output001.npy"), 4096, ct);
        if (LocalArray.Read(prediction, "float32", true) is not [2, 2] ||
            LocalArray.Read(loss, "float32", true).Length != 0)
            throw new InvalidDataException("Unexpected file shape.");
        float[] expected = [.4f, -.7f, .6f, .05f];
        var actual = MemoryMarshal.Cast<byte, float>(prediction.AsSpan(^16));
        for (int i = 0; i < expected.Length; i++)
            if (!(MathF.Abs(actual[i] - MathF.Sin(expected[i])) < 1e-6f))
                throw new InvalidDataException("Incorrect NPY prediction.");
        if (!(MathF.Abs(actual.ToArray().Average() - BitConverter.ToSingle(loss.AsSpan(^4))) < 1e-6f))
            throw new InvalidDataException("Incorrect NPY loss.");
        return manifest;
    }
}
