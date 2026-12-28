using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime.Training;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Package only numeric, verified arrays for a local save. No script-controlled paths are used.</summary>
internal static class LocalModuleResults
{
    private sealed record Result(string Name, string Role, string Dtype, long[] Shape, string File,
        long Bytes, string Sha256, string? Parameter, string? Input, string? StorageDtype);
    private sealed record Proof(int Version, string Runtime, string Mode, string RequestSha256,
        CaptureSource Source, CapturePort[] Inputs, Result[] Outputs, Dictionary<string, DimensionRange> Dimensions,
        Dictionary<string, DimensionRelation>? Relations);
    private sealed record Index(int Version, string SourceSha256, string RequestSha256, Result[] Outputs);

    internal static async Task<byte[]> ArchiveAsync(LocalModuleBundle bundle, byte[] proof,
        Func<string, long, CancellationToken, Task<byte[]>> readFile, CancellationToken ct, float? learningRate = null)
    {
        ct.ThrowIfCancellationRequested();
        var parsed = JsonSerializer.Deserialize<Proof>(proof, LocalModuleBundle.Json);
        if (!bundle.Dynamic || parsed is not { Version: 1, Runtime: "python", Source.Kind: "module",
            Inputs: not null, Outputs.Length: > 0 and <= 128, Dimensions: not null } ||
            parsed.Source.Sha256 != bundle.SourceSha256 || parsed.RequestSha256 != bundle.RequestSha256 ||
            parsed.Mode != (bundle.Gradients ? "gradients" : "inference") ||
            parsed.Outputs.Length < bundle.Outputs.Count) throw Invalid();
        bundle.VerifyInputs(parsed.Inputs);
        bundle.VerifyBounds(parsed.Dimensions, parsed.Relations);
        if (learningRate.HasValue && !bundle.Gradients) throw Invalid();
        var optimizer = learningRate is float rate
            ? new SafeTensorSgd(await readFile("before.safetensors", LocalModuleBundle.MaximumResultBytes, ct)
                .ConfigureAwait(false), rate)
            : null;
        var parameters = new HashSet<string>(StringComparer.Ordinal);
        var inputs = new HashSet<string>(StringComparer.Ordinal);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            long remaining = LocalModuleBundle.MaximumResultBytes;
            for (int i = 0; i < parsed.Outputs.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = parsed.Outputs[i];
                string file = FormattableString.Invariant($"output{i:D3}.npy");
                if (item is not { Shape.Length: <= 16, Dtype.Length: > 0, Sha256.Length: 64 } ||
                    item.File != file || item.Bytes < 12 || item.Bytes > remaining ||
                    item.StorageDtype != Storage(item.Dtype)) throw Invalid();
                CheckRole(item, i, bundle, parameters, inputs);
                var bytes = await readFile(file, item.Bytes, ct).ConfigureAwait(false);
                if (bytes.LongLength != item.Bytes || item.Sha256 != Convert.ToHexStringLower(SHA256.HashData(bytes)) ||
                    !item.Shape.AsSpan().SequenceEqual(LocalArray.Read(bytes, item.Dtype, output: true)))
                    throw Invalid();
                remaining -= bytes.Length;
                if (optimizer != null && item.Parameter != null)
                {
                    if (item.Dtype != "float32") throw Invalid();
                    int elements = item.Shape.Aggregate(1, (size, d) => checked(size * (int)d));
                    optimizer.Update(item.Parameter, item.Shape, bytes.AsSpan(^(checked(elements * 4))), ct);
                }
                if (optimizer != null && item.Role == "loss" &&
                    (item.Dtype != "float32" || !float.IsFinite(BitConverter.ToSingle(bytes.AsSpan(^4))))) throw Invalid();
                Write(zip, file, bytes);
            }
            if (!inputs.SetEquals(bundle.DifferentiatedInputs) ||
                bundle.Parameters != null && !parameters.SetEquals(bundle.Parameters) ||
                bundle.Gradients && inputs.Count + parameters.Count == 0) throw Invalid();
            if (optimizer != null)
            {
                ct.ThrowIfCancellationRequested();
                Write(zip, "state.safetensors", optimizer.Finish());
                Write(zip, "request.json", bundle.ResumeRequest());
            }
            var index = new Index(1, bundle.SourceSha256, bundle.RequestSha256, parsed.Outputs);
            Write(zip, "manifest.json", JsonSerializer.SerializeToUtf8Bytes(index, LocalModuleBundle.Json));
        }
        return buffer.ToArray();
    }

    private static void CheckRole(Result item, int index, LocalModuleBundle bundle, HashSet<string> parameters,
        HashSet<string> inputs)
    {
        if (index < bundle.Outputs.Count)
        {
            bool loss = item.Name == bundle.Loss;
            if (item.Name != bundle.Outputs[index] || item.Role != (loss ? "loss" : "output") ||
                loss && item.Shape.Length != 0 || item.Parameter != null || item.Input != null) throw Invalid();
            return;
        }
        if (!bundle.Gradients || item.Role != "gradient" || bundle.Outputs.Contains(item.Name)) throw Invalid();
        if (item.Parameter is { Length: > 0 and <= 512 } key && item.Input == null)
        {
            if (inputs.Count != 0 || item.Name != $"gradient{parameters.Count}" ||
                !Regex.IsMatch(key, @"\A[A-Za-z0-9_.-]+\z", RegexOptions.NonBacktracking) ||
                !parameters.Add(key)) throw Invalid();
            return;
        }
        if (item.Parameter != null || item.Input is not { } input || item.Name != $"inputGradient{inputs.Count}" ||
            !bundle.DifferentiatedInputs.Contains(input) || !inputs.Add(input)) throw Invalid();
    }

    private static string? Storage(string dtype) => dtype switch
    {
        "bfloat16" => "uint16",
        "float8_e4m3fn" or "float8_e5m2" => "uint8",
        _ => null
    };

    private static void Write(ZipArchive zip, string name, byte[] content)
    {
        using var stream = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
        stream.Write(content);
    }

    private static InvalidDataException Invalid() => new("Invalid local module result.");
}
