using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class LocalModuleBundle
{
    private static void InputExamples(Request request, IReadOnlyDictionary<string, DimensionRange>? bounds,
        Dictionary<string, long> symbols)
    {
        if (request.Dimensions == null) return;
        if (request.Dimensions.Count > MaximumPorts) throw Invalid();
        foreach (var (name, dimension) in request.Dimensions)
        {
            if (!Port.IsMatch(name) || dimension.Min < 1 || dimension.Max <= dimension.Min ||
                dimension.Example < dimension.Min || dimension.Example > dimension.Max) throw Invalid();
            if (request.Relations?.ContainsKey(name) == true) continue;
            // Same display defaults as graph export. Binding the submitted files starts with fresh symbols.
            symbols.Add(name, dimension.Example ?? Math.Max(2, dimension.Min));
        }
        DimensionRelation.Bind(request.Relations, bounds, symbols);
    }

    private static ReviewedModuleInput EmptyInput(Input input, IReadOnlyDictionary<string, long> symbols,
        ref int remaining)
    {
        int bytes = LocalArray.ElementBytes(input.Dtype);
        var shape = ImmutableArray.CreateBuilder<long>(input.Shape.Length);
        foreach (var axis in input.Shape)
        {
            long size = axis.Size ?? symbols[axis.Symbol!];
            if (size > int.MaxValue || size > 0 && bytes > remaining / size) throw Invalid();
            shape.Add(size);
            bytes *= (int)size;
        }
        if (bytes > remaining) throw Invalid();
        remaining -= bytes;
        return new(input.Name, input.Dtype, shape.MoveToImmutable(), 0, HasValue: false);
    }

    /// <summary>Bind the complete Inputs step to a new snapshot without looking up any referenced file.</summary>
    internal Task<LocalModuleBundle> WithInputsAsync(IReadOnlyDictionary<string, byte[]> replacements,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(replacements);
        if (!_editableInputs || replacements.Count != _request.Inputs.Length)
            throw new InvalidDataException("Provide one tensor for every declared input.");
        if (replacements.Count == 0) return Task.FromResult(this);

        var data = new Dictionary<string, byte[]>(replacements, StringComparer.Ordinal);
        var files = new Dictionary<string, byte[]>(_files, StringComparer.Ordinal);
        var request = JsonNode.Parse(WithoutBom(files["request.json"])) as JsonObject ?? throw Invalid();
        if (request["inputs"] is not JsonArray ports || ports.Count != _request.Inputs.Length) throw Invalid();
        int remaining = MaximumBundleBytes - files["model.py"].Length;
        if (files.TryGetValue("state.safetensors", out var weights)) remaining -= weights.Length;
        for (int i = 0; i < _request.Inputs.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var input = _request.Inputs[i];
            if (!data.Remove(input.Name, out var payload) || payload == null ||
                payload.Length == 0 || payload.Length > remaining || ports[i] is not JsonObject port)
                throw new InvalidDataException("Invalid tensor selection.");
            // Index-based names cannot collide on a case-insensitive filesystem, even if the request
            // aliases two ports to one file. Snapshot the caller's bytes before validating them.
            string name = FormattableString.Invariant($"input_{i:000}.npy");
            port["file"] = name;
            files.Add(name, payload.ToArray());
            remaining -= payload.Length;
        }
        if (data.Count != 0) throw Invalid();
        files["request.json"] = JsonSerializer.SerializeToUtf8Bytes(request, Json);
        // The usual strict path checks each NPY, all dynamic dimensions and the total size, including
        // the rewritten request. It also recomputes the immutable file list and review metadata.
        return ReadAsync(files.Keys.ToArray(), true, (name, _, _) => Task.FromResult(files[name]), ct);
    }
}
