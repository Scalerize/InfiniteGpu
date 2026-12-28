using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Operators;

/// <summary>A portable witness of the public dynamic axes covered by an exported forward.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record GuardedAxis([property: JsonRequired] string Input, [property: JsonRequired] int Axis,
    [property: JsonRequired] string Symbol, [property: JsonRequired] long Min, [property: JsonRequired] long Max);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SingletonBranch([property: JsonRequired] string Input, [property: JsonRequired] int Axis,
    [property: JsonRequired] string Symbol, [property: JsonRequired] int Nodes);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExportGuards(int Version, GuardedAxis[] Axes, [property: JsonRequired] int CheckedAssertions)
{
    public Dictionary<string, DimensionRelation>? Relations { get; init; }
    public SingletonBranch? Singleton { get; init; }

    internal static IEnumerable<(CapturePort Port, int Index, string Symbol)> AxesOf(CaptureManifest proof)
    {
        foreach (var port in proof.Inputs)
        {
            if (port.Role != "input" || port.Name == proof.Capture?.Objective?.Target) continue;
            for (int i = 0; i < port.Shape.Length; i++)
                if (port.Shape[i].Symbol is { } symbol)
                    yield return (port, i, symbol);
        }
    }

    internal void Validate(CaptureManifest proof)
    {
        if (Version != 1 || Axes is not { Length: > 0 and <= 2048 } || CheckedAssertions is < 0 or > 100000 ||
            !DimensionRelation.Match(proof.Relations, Relations)) throw Invalid();
        int position = 0;
        foreach (var (port, index, symbol) in AxesOf(proof))
        {
            if (position == Axes.Length || Axes[position++] is not { } item ||
                item.Input != port.Name || item.Axis != index || item.Symbol != symbol ||
                !proof.Dimensions.TryGetValue(symbol, out var range) ||
                range.Min != item.Min || range.Max != item.Max) throw Invalid();
        }
        if (position != Axes.Length) throw Invalid();
        if (Singleton is { } branch &&
            (proof.Mode != "inference" || branch.Nodes is < 1 or > 12000 ||
             proof.Capture?.Nodes is not { Length: > 0 and <= 12000 } || proof.Capture.Decomposition != null ||
             !Array.Exists(Axes, a => a.Input == branch.Input && a.Axis == branch.Axis &&
                 a.Symbol == branch.Symbol && a.Min == 1 && a.Max > 1)))
            throw Invalid();
    }

    private static InvalidDataException Invalid() =>
        new("The export does not cover every declared symbolic input dimension.");
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExportDecomposition(int Version, string Method, int SourceNodes, int LoweredNodes,
    string[] Operators)
{
    internal void Validate(SourceNode[] nodes, string torch, ILibrarySchemas schemas)
    {
        if (Version != 1 || Method != "torch-export" || SourceNodes != nodes.Length ||
            SourceNodes is < 1 or > 12000 || LoweredNodes is < 1 or > 100000 || LoweredNodes > 8 * SourceNodes + 64 ||
            Operators is not { Length: > 0 and <= 32 }) throw Invalid();

        var present = nodes.Select(node => node.Op).ToHashSet(StringComparer.Ordinal);
        string? previous = null;
        foreach (var operation in Operators)
        {
            if (operation is not { Length: > 0 and <= 256 } || string.CompareOrdinal(previous, operation) >= 0 ||
                !present.Contains(operation) || schemas.Aten(torch, operation) is not { WritesState: false }) throw Invalid();
            previous = operation;
        }
    }

    private static InvalidDataException Invalid() => new("Unsupported operator decomposition in the export.");
}

public sealed partial record CaptureManifest
{
    // Old, already-bound captures can be read without new provenance fields. A fresh export
    // must establish its full symbolic domain before a reusable program can be constructed.
    public void RequireExportGuards()
    {
        if (Source.Kind != "onnx" && Capture?.Guards == null && ExportGuards.AxesOf(this).Any())
            throw new InvalidDataException("This dynamic model needs a verified input domain.");
    }

    private bool FromTorchExport()
    {
        if (Capture?.Method is not { } method) return false;
        int split = method.IndexOf('+');
        return (split < 0 ? method : method[..split]) is "torch.export" or "torch.export.non_strict";
    }

    private void CheckExportEvidence()
    {
        if (Capture?.Guards == null && Capture?.Decomposition == null) return;
        if (!FromTorchExport() || Capture?.Nodes is not { Length: > 0 } nodes ||
            Versions?.GetValueOrDefault("torch") is not { Length: > 0 and <= 96 } torch)
            throw new InvalidDataException("Missing source for the export evidence.");
        Capture.Guards?.Validate(this);
        Capture.Decomposition?.Validate(nodes, torch, LibrarySchemas.Standard);
    }
}
