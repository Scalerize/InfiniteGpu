using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>A declarative forward call for library models that have no unambiguous default signature.
/// It cannot choose a source, load files or introduce a Python expression.</summary>
internal sealed partial record LibraryCall(LibraryArgument[] Inputs, string[] Outputs,
    Dictionary<string, LibraryDimension>? Dimensions = null, Dictionary<string, string>? OutputPaths = null,
    Dictionary<string, JsonElement>? Constants = null, bool Positional = false, long? Seed = null, int Version = 1,
    JsonElement? InputTree = null, Dictionary<string, DimensionRelation>? Relations = null)
{
    internal const int Maximum = 256 << 10;
    private static readonly JsonSerializerOptions Protocol = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 20, AllowDuplicateProperties = false
    };

    internal static LibraryCall? Parse(string? json)
    {
        if (json == null) return null;
        if (json.Length > Maximum || Encoding.UTF8.GetByteCount(json) > Maximum) throw Invalid();
        try
        {
            var call = JsonSerializer.Deserialize<LibraryCall>(json, Protocol) ?? throw Invalid();
            call.Validate();
            return call;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or FormatException or OverflowException)
        {
            throw Invalid();
        }
    }

    internal void Validate()
    {
        if (Version != 1 || Inputs is not { Length: > 0 and <= 128 } || Outputs is not { Length: > 0 and <= 128 } ||
            Seed is < 0 or > 9007199254740991 || Dimensions?.Count > 128 || Constants?.Count > 128 ||
            OutputPaths?.Count > Outputs.Length) throw Invalid();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in Inputs)
        {
            if (input == null || !Identifier(input.Name) || !seen.Add(input.Name) ||
                input.Shape is not { Length: <= 16 } || input.Dtype == null ||
                input.Dtype != input.Dtype.ToLowerInvariant() ||
                ValueShape.Parse(input.Dtype) is ScalarType.String or ScalarType.Complex64 or ScalarType.Complex128
                    or > ScalarType.BFloat16) throw Invalid();
            foreach (var axis in input.Shape)
            {
                if (axis.Size is >= 0 and <= int.MaxValue) continue;
                if (axis.Symbol is not { } name || !Identifier(name) || Dimensions == null ||
                    !Dimensions.TryGetValue(name, out var bound) || bound == null || bound.Min < 1 ||
                    bound.Max <= bound.Min || bound.Example < bound.Min || bound.Example > bound.Max) throw Invalid();
                used.Add(name);
            }
        }
        if (used.Count != (Dimensions?.Count ?? 0)) throw Invalid();
        if (Constants != null)
            foreach (var (name, value) in Constants)
                if (!Identifier(name) || seen.Contains(name) || !Scalar(value)) throw Invalid();
        foreach (string output in Outputs)
            if (!Identifier(output) || !seen.Add(output)) throw Invalid();
        if (OutputPaths != null)
            foreach (var (output, path) in OutputPaths)
                if (!Outputs.Contains(output, StringComparer.Ordinal) || path is not { Length: > 0 and <= 512 } ||
                    path.Split('.').Any(key => !Identifier(key) && (key.Length == 0 || !key.All(char.IsAsciiDigit))))
                    throw Invalid();
        CheckStructure();
    }

    internal void CheckGoal(TrainingObjective objective)
    {
        if (UsesCache || !Outputs.Contains(objective.Output, StringComparer.Ordinal)) throw Invalid();
        if (objective.Kind == "loss")
        {
            if (objective.Target != null) throw Invalid();
            return;
        }
        if (objective.Kind is not ("mse" or "crossEntropy") || Outputs.Length != 1 ||
            !Identifier(objective.Target) || objective.Target == objective.Output ||
            objective.Output == "loss" || objective.Target == "loss" ||
            Inputs.Any(p => p.Name == objective.Target)) throw Invalid();
    }

    internal void Verify(CaptureManifest proof, TrainingObjective? objective = null)
    {
        var actual = proof.Inputs.Where(p => p.Role == "input" && p.Name != objective?.Target).ToArray();
        if (actual.Length != Inputs.Length || proof.Dimensions.Count != (Dimensions?.Count ?? 0) ||
            !DimensionRelation.Match(Relations, proof.Relations) ||
            !Outputs.SequenceEqual(proof.Outputs.Where(p => p.Role == "output" ||
                p.Role == "loss" && objective?.Kind == "loss").Select(p => p.Name))) throw Invalid();
        for (int i = 0; i < actual.Length; i++)
            if (actual[i].Name != Inputs[i].Name || actual[i].Dtype != Inputs[i].Dtype ||
                !actual[i].Shape.AsSpan().SequenceEqual(Inputs[i].Shape)) throw Invalid();
        foreach (var (key, bound) in proof.Dimensions)
            if (Dimensions == null || !Dimensions.TryGetValue(key, out var limits) ||
                bound.Min != limits.Min || bound.Max != limits.Max) throw Invalid();
        CheckCacheResults(proof.Outputs);
    }

    private static bool Identifier(string? key) => key is { Length: > 0 and <= 96 } &&
        char.IsAsciiLetter(key[0]) && key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');

    private static bool Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False => true,
        JsonValueKind.String => value.GetString()!.Length <= 4096,
        JsonValueKind.Number => value.TryGetDouble(out double n) && double.IsFinite(n) &&
            (!double.IsInteger(n) || Math.Abs(n) <= 9007199254740991),
        _ => false
    };

    private static InvalidDataException Invalid() =>
        new("Check the model inputs, outputs, types and dimension limits.");
}

internal sealed record LibraryArgument(string Name, string Dtype, Axis[] Shape);
internal sealed record LibraryDimension(int Min, int Max, int? Example = null);
