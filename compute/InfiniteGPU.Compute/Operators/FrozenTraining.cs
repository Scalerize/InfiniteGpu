using System.Buffers.Binary;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Operators;

/// <summary>A library may select an existing named tensor. It never supplies a URL or byte range.</summary>
public sealed record TrainableParameter(string Parameter, string File, string Name);
public sealed record TrainableValue(ReadOnlyMemory<byte> Bytes, long[] Dimensions);

public sealed record TrainingSelection(int Version, string SourceSha256, TrainableParameter[] Parameters)
{
    public void Validate(string fingerprint)
    {
        if (Version != 1 || SourceSha256 != fingerprint || fingerprint is not { Length: 64 } ||
            !fingerprint.All(char.IsAsciiHexDigit) || Parameters is not { Length: > 0 and <= 1023 }) throw Invalid();
        var logical = new HashSet<string>(StringComparer.Ordinal);
        var physical = new HashSet<(string, string)>();
        foreach (var item in Parameters)
            if (item is not { Parameter.Length: > 0 and <= 1024, File.Length: > 0 and <= 128,
                    Name.Length: > 0 and <= 1024 } || item.Parameter == "__metadata__" ||
                item.Parameter.Any(char.IsControl) || item.Name.Any(char.IsControl) ||
                !logical.Add(item.Parameter) || !physical.Add((item.File, item.Name))) throw Invalid();

        static InvalidDataException Invalid() => new("Invalid or ambiguous training parameter selection.");
    }
}

public sealed record FrozenPort(string Name, string Weight);

/// <summary>Bind the optimizer's private ports to the same frozen tensors as the differentiated program.</summary>
public sealed record FrozenTraining(int Version, string Selection, TrainableParameter[] Parameters,
    string TrainableSha256, FrozenPort[] Ports, string ComputeDtype)
{
    /// <summary>Return self-contained, validated views of the exact parameter bytes delivered to the exporter.</summary>
    public IReadOnlyDictionary<string, TrainableValue> InitialValues(byte[] file)
    {
        if (file.Length < 8 || Convert.ToHexStringLower(SHA256.HashData(file)) != TrainableSha256)
            throw Invalid();
        long header = BinaryPrimitives.ReadInt64LittleEndian(file);
        if (header < 2 || header > file.Length - 8 || header > 8 << 20) throw Invalid();
        var index = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        SafeTensorArchive.ParseHeader(index, "trainable.safetensors", file.AsSpan(8, (int)header).ToArray(), file.Length);
        if (index.Count != Parameters.Length || Parameters.Any(p => !index.ContainsKey(p.Parameter)) ||
            index.Values.Any(t => t.DType != "F32" || t.Length <= 0)) throw Invalid();
        return index.ToDictionary(p => p.Key, p => new TrainableValue(file.AsMemory(
            checked((int)p.Value.Offset), checked((int)p.Value.Length)), p.Value.Dimensions), StringComparer.Ordinal);

        static InvalidDataException Invalid() => new("A selected parameter changed during capture.");
    }

    public void Validate(CaptureManifest proof, CaptureTraining training)
    {
        if (proof.Source.Kind is not ("transformers" or "module" or "diffusers") ||
            proof.Source.Kind != "transformers" && Selection != "explicit" ||
            Version != 1 || ComputeDtype != "float32" ||
            Selection is not ("automatic" or "adapter" or "explicit") ||
            TrainableSha256 is not { Length: 64 } || !TrainableSha256.All(char.IsAsciiHexDigit) ||
            Ports is not { Length: > 0 and <= FrozenWeightPorts.MaxInputs } ||
            proof.ExternalWeights is not { Length: > 0 } weights || weights.Length != Ports.Length ||
            training.Inputs.Any(p => FrozenWeightPorts.IsPrivate(p.Name))) throw Invalid();
        new TrainingSelection(Version, proof.Source.Sha256, Parameters).Validate(proof.Source.Sha256);
        if (!Parameters.Select(p => p.Parameter).ToHashSet(StringComparer.Ordinal)
                .SetEquals(training.Parameters.Select(p => p.Parameter)) ||
            Parameters.Length != training.Parameters.Length) throw Invalid();
        var external = weights.Select(w => w.Name).ToHashSet(StringComparer.Ordinal);
        var inputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var port in Ports)
            if (port?.Name == null || !FrozenWeightPorts.IsPrivate(port.Name) ||
                !inputs.Add(port.Name) || !external.Remove(port.Weight)) throw Invalid();
        if (external.Count != 0) throw Invalid();

        static InvalidDataException Invalid() => new("The private training state does not match the portable derivative.");
    }
}
