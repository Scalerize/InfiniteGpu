using System.Security.Cryptography;
using System.Text.Json;

namespace InfiniteGPU.Compute.Operators;

public sealed record GraphArtifact(string File, long Bytes, string Sha256, int Opset, long IrVersion);
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record LibraryResolution(int Version, string Method, int Tested, int Matched);
public sealed record CaptureSource(string Kind, string Sha256, string? Revision)
{
    public string? ClassName { get; init; }
    public string? Task { get; init; }
    public LibraryResolution? Resolution { get; init; }
    public CheckpointConversion? CheckpointConversion { get; init; }

    internal void ValidateResolution()
    {
        if (Resolution == null) return;
        if (Kind != "transformers" || ClassName is not { Length: > 0 and <= 96 } ||
            !char.IsAsciiLetter(ClassName[0]) || ClassName.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') ||
            Resolution is not { Version: 1, Method: "registry-weights", Tested: >= 1 and <= 16, Matched: 1 })
            throw new InvalidDataException("Invalid checkpoint class resolution.");
    }
}
public sealed record CapturePort(string Name, string Role, string Dtype, Axis[] Shape,
    string? Parameter = null, string? Input = null, bool Default = false)
{
    public ValueShape Describe() => new(ValueShape.Parse(Dtype), Shape);
}

/// <summary>Portable part of a library export. It contains no executable path or network address.</summary>
public sealed partial record CaptureManifest(int Version, string Runtime, string Mode, CaptureSource Source,
    CapturePort[] Inputs, CapturePort[] Outputs, Dictionary<string, DimensionRange> Dimensions, GraphArtifact Graph)
{
    public CaptureTraining? TrainingArtifacts { get; init; }
    public string? RequestSha256 { get; init; }
    public Dictionary<string, DimensionRelation>? Relations { get; init; }
    private static readonly JsonSerializerOptions Protocol = new(JsonSerializerDefaults.Web)
        { AllowDuplicateProperties = false, PropertyNameCaseInsensitive = false };

    public void VerifyRequest(ReadOnlySpan<byte> request)
    {
        if (RequestSha256 != Convert.ToHexStringLower(SHA256.HashData(request)))
            throw new InvalidDataException("This capture was prepared for different model settings.");
    }

    public static CaptureManifest Verify(byte[] proof, ReadOnlySpan<byte> graph)
    {
        if (proof.Length is < 2 or > 32 << 20 || graph.IsEmpty)
            throw new InvalidDataException("Invalid capture metadata size.");
        var manifest = JsonSerializer.Deserialize<CaptureManifest>(proof, Protocol);
        if (manifest is not
            {
                Version: 1, Runtime: "onnx", Mode: "inference" or "gradients",
                Source: { Kind: "transformers" or "diffusers" or "module" or "onnx", Sha256.Length: 64 },
                Inputs.Length: > 0 and <= 4096, Outputs.Length: > 0 and <= 4096, Dimensions.Count: <= 4096,
                Graph: { File: "model.onnx", Opset: > 0, IrVersion: >= 4 }
            } || manifest.Graph.Bytes != graph.Length || !manifest.Source.Sha256.All(char.IsAsciiHexDigit) ||
            Convert.ToHexStringLower(SHA256.HashData(graph)) != manifest.Graph.Sha256)
            throw new InvalidDataException("The graph and its capture manifest disagree.");
        manifest.Source.ValidateResolution();
        foreach (var (symbol, range) in manifest.Dimensions)
        {
            _ = new Axis(symbol);
            if (range == null) throw new InvalidDataException("Missing shape constraint.");
            range.Validate();
        }
        CheckPorts(manifest.Inputs);
        CheckPorts(manifest.Outputs);
        DimensionRelation.Validate(manifest.Relations, manifest.Dimensions);
        if (manifest.Relations != null)
        {
            var used = manifest.Inputs.SelectMany(p => p.Shape).Select(a => a.Symbol).OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            if (manifest.Relations.Any(p => !used.Contains(p.Key) || !used.Contains(p.Value.Base)))
                throw new InvalidDataException("A dimension relation must refer to input axes.");
        }
        if (manifest.Mode == "gradients") manifest.CheckGradients();
        manifest.CheckState();
        manifest.Capture?.Validate();
        manifest.CheckExportEvidence();
        manifest.Capture?.Generation?.Validate(manifest);
        manifest.Capture?.OmittedState?.Validate(manifest);
        manifest.Capture?.TimeSeries?.Validate(manifest);
        manifest.Source.CheckpointConversion?.Validate(manifest);
        return manifest;
    }

    private static void CheckPorts(CapturePort[] ports)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var port in ports)
        {
            if (port == null || string.IsNullOrEmpty(port.Name) || port.Name.Length > 4096 ||
                !seen.Add(port.Name) || port.Shape is not { Length: <= 64 })
                throw new InvalidDataException("Invalid capture port.");
            _ = port.Describe();
        }
    }

    private void CheckGradients()
    {
        var parameters = Inputs.Where(p => p.Role == "parameter").ToArray();
        if (Outputs.Count(p => p.Role == "loss" && p.Shape.Length == 0) != 1 || parameters.Length == 0)
            throw new InvalidDataException("A scalar loss and trainable parameters are required.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var gradients = Outputs.Where(p => p.Role == "gradient" && p.Parameter != null).ToLookup(p => p.Parameter);
        foreach (var parameter in parameters)
        {
            if (string.IsNullOrWhiteSpace(parameter.Parameter) || !seen.Add(parameter.Parameter) ||
                gradients[parameter.Parameter].ToArray() is not [var gradient] ||
                parameter.Dtype != gradient.Dtype || !parameter.Shape.AsSpan().SequenceEqual(gradient.Shape))
                throw new InvalidDataException("A parameter and its gradient do not match.");
        }
        if (seen.Count != gradients.Count) throw new InvalidDataException("Unexpected parameter gradient.");
    }
}
