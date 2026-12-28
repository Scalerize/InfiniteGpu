using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime.Training;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed record LocalFileInfo(string Name, long Bytes, string Sha256);
internal sealed record ReviewedModuleInput(string Name, string Dtype, ImmutableArray<long> Shape, long Bytes,
    bool HasValue = true);
internal sealed record ReviewedModuleInterface(ImmutableArray<ReviewedModuleInput> Inputs,
    ImmutableArray<string> Outputs, int FileCount);

/// <summary>One in-memory snapshot. Approval and staging always refer to the same bytes.</summary>
internal sealed partial class LocalModuleBundle
{
    internal const int MaximumGraphBytes = 8 << 20;
    internal const int MaximumResultBytes = SafeTensorSgd.MaximumStateBytes;
    private const int MaximumBundleBytes = 128 << 20;
    private const int MaximumPorts = 128;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly Regex DataFile = new(@"\A[a-zA-Z0-9_-]{1,96}\.npy\z", RegexOptions.NonBacktracking);
    private static readonly Regex Port = new(@"\A[a-zA-Z][a-zA-Z0-9_]{0,95}\z", RegexOptions.NonBacktracking);
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false, MaxDepth = 32
    };

    private sealed record Source(string Kind, string Path, string? Weights, string? Entry);
    private sealed record FrozenOptions(int Version, string Selection);
    private sealed record Training(string? Loss, string? Artifacts, string[]? Parameters, string[]? Inputs,
        FrozenOptions? Frozen, LossObjective? Objective);
    private sealed record Input(string Name, string Dtype, Axis[] Shape, string? File);
    private sealed record Request(int Version, Source Source, Input[] Inputs, string[] Outputs,
        Dictionary<string, LibraryDimension>? Dimensions, Training? Training, JsonElement? InputTree,
        Dictionary<string, DimensionRelation>? Relations, Dictionary<string, JsonElement>? Constants,
        bool Positional, Dictionary<string, string>? OutputPaths);
    private readonly Dictionary<string, byte[]> _files;
    private readonly Request _request;
    private readonly ReviewedModuleInterface? _review;
    private readonly bool _editableInputs;

    internal bool Dynamic { get; }
    internal bool Gradients => _request.Training != null;
    internal bool PreparesTraining => !Dynamic && Gradients && _request.Training?.Artifacts == "sgd";
    internal bool RequiresCheckpoint => PreparesTraining && _request.Training?.Frozen != null;
    internal string? Loss => _request.Training?.Loss;
    internal IReadOnlyList<string>? Parameters => _request.Training?.Parameters;
    internal IReadOnlyList<string> DifferentiatedInputs => _request.Training?.Inputs ?? [];
    internal string SourceSha256 { get; }
    internal string RequestSha256 { get; }
    internal IReadOnlyList<LocalFileInfo> Files { get; }
    internal IReadOnlyList<string> Outputs => _request.Outputs;
    internal ReviewedModuleInterface Review => _review ?? throw Invalid();

    private LocalModuleBundle(Dictionary<string, byte[]> files, Request request, bool dynamicRun,
        ImmutableArray<ReviewedModuleInput> inputs = default, bool editableInputs = false)
    {
        _files = files;
        _request = request;
        _editableInputs = editableInputs;
        Dynamic = dynamicRun;
        if (dynamicRun)
        {
            if (inputs.IsDefault || inputs.Length != request.Inputs.Length) throw Invalid();
            _review = new(inputs, [.. request.Outputs], files.Count);
        }
        Files = files.Select(kv => new LocalFileInfo(kv.Key, kv.Value.Length,
            Convert.ToHexStringLower(SHA256.HashData(kv.Value)))).OrderBy(v => v.Name, StringComparer.Ordinal).ToArray();
        SourceSha256 = Files.Single(f => f.Name == "model.py").Sha256;
        RequestSha256 = Files.Single(f => f.Name == "request.json").Sha256;
        // Validate the source without retaining a second copy alongside the selected bytes.
        string code = Utf8.GetString(WithoutBom(files["model.py"]));
        if (string.IsNullOrWhiteSpace(code) || code.Any(c => c is '\u061c' or '\u200e' or '\u200f'
            or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069' ||
            char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) throw Invalid();
    }

    private static ReadOnlySpan<byte> WithoutBom(byte[] bytes) =>
        bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes;

    internal static async Task<LocalModuleBundle> ReadAsync(IReadOnlyList<string> paths, bool dynamicRun,
        Func<string, long, CancellationToken, Task<byte[]>> readFile, CancellationToken ct,
        bool prepareTraining = false, bool editableInputs = false, bool omitSamples = false, bool trainingInputs = false)
    {
        if (paths.Count is < 2 or > MaximumPorts + 3) throw Invalid();
        if (editableInputs && (!dynamicRun || prepareTraining) || omitSamples && dynamicRun)
            throw Invalid();
        var selected = new Dictionary<string, string>(StringComparer.Ordinal);
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            string name = Path.GetFileName(path);
            if ((editableInputs || omitSamples) && name is not ("request.json" or "model.py" or "state.safetensors"))
                throw new InvalidDataException(prepareTraining ? "Choose training files in Data." : "Choose tensor files in Inputs.");
            if (!distinct.Add(name) || !selected.TryAdd(name, path)) throw Invalid();
        }
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        int remaining = MaximumBundleBytes;
        async Task<byte[]> Take(string name, int maximum)
        {
            ct.ThrowIfCancellationRequested();
            if (!selected.Remove(name, out string? path)) throw Invalid();
            int bound = Math.Min(remaining, maximum);
            var bytes = await readFile(path, bound, ct).ConfigureAwait(false);
            if (bytes.Length == 0 || bytes.Length > bound) throw Invalid();
            remaining -= bytes.Length;
            files.Add(name, bytes);
            return bytes;
        }

        byte[] raw = await Take("request.json", 2 << 20).ConfigureAwait(false);
        var request = JsonSerializer.Deserialize<Request>(WithoutBom(raw), Json);
        if (request is not { Version: 1, Source: { Kind: "module", Path: "model.py", Weights: null or "state.safetensors" },
            Inputs.Length: <= MaximumPorts, Outputs.Length: > 0 and <= MaximumPorts } ||
            editableInputs && (request.Training != null) != trainingInputs ||
            trainingInputs && (!editableInputs || request.Training is not { Frozen: null, Objective: null }) ||
            (prepareTraining ? dynamicRun || request.Training is not { Artifacts: "sgd" } :
                request.Training != null && (!dynamicRun || request.Training.Artifacts != null)) ||
            request.Source.Entry is { } entry && !Port.IsMatch(entry)) throw Invalid();
        await Take("model.py", 1 << 20).ConfigureAwait(false);
        if (request.Source.Weights != null) await Take(request.Source.Weights, remaining).ConfigureAwait(false);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var symbols = new Dictionary<string, long>(StringComparer.Ordinal);
        var review = dynamicRun ? ImmutableArray.CreateBuilder<ReviewedModuleInput>(request.Inputs.Length) : null;
        var bounds = request.Dimensions?.ToDictionary(p => p.Key,
            p => p.Value is { } d ? new DimensionRange(d.Min, d.Max) : throw Invalid(), StringComparer.Ordinal);
        if (editableInputs) InputExamples(request, bounds, symbols);
        foreach (var input in request.Inputs)
        {
            if (input is not { Name.Length: > 0, Shape.Length: <= 16, Dtype.Length: > 0 } ||
                !Port.IsMatch(input.Name) || !names.Add(input.Name) ||
                input.Shape.Any(axis => axis.Size == null && (axis.Symbol == null ||
                    request.Dimensions?.ContainsKey(axis.Symbol) != true))) throw Invalid();
            var value = new ValueShape(ValueShape.Parse(input.Dtype), input.Shape);
            if (input.File != null && !DataFile.IsMatch(input.File)) throw Invalid();
            if (omitSamples) continue;
            if (editableInputs)
            {
                review!.Add(EmptyInput(input, symbols, ref remaining));
                continue;
            }
            if (input.File == null)
            {
                if (dynamicRun) throw Invalid();
                continue;
            }
            if (!files.TryGetValue(input.File, out byte[]? payload))
                payload = await Take(input.File, remaining).ConfigureAwait(false);
            var actual = LocalArray.Read(payload, input.Dtype);
            value.Bind(value.Element, actual, symbols, bounds);
            // Only logical names, bound dimensions and approved NPY file sizes may reach the WebView.
            review?.Add(new(input.Name, input.Dtype, [.. actual], payload.LongLength));
        }
        if (selected.Count != 0 || request.Outputs.Any(v => string.IsNullOrEmpty(v) ||
            !Port.IsMatch(v) || !names.Add(v))) throw Invalid();
        if (editableInputs && symbols.Count != request.Inputs.SelectMany(input => input.Shape)
            .Select(axis => axis.Symbol).OfType<string>().Distinct(StringComparer.Ordinal).Count()) throw Invalid();
        if (request.InputTree != null || request.Relations != null)
        {
            var inputs = request.Inputs.Select(p => new LibraryArgument(p.Name, p.Dtype, p.Shape)).ToArray();
            var signature = new LibraryCall(inputs, request.Outputs, request.Dimensions, request.OutputPaths,
                request.Constants, request.Positional, InputTree: request.InputTree, Relations: request.Relations);
            signature.Validate();
            if (signature.UsesCache) throw Invalid();
            DimensionRelation.Bind(request.Relations, bounds, symbols);
        }
        if (request.Training is { } training) ValidateTraining(request, training, names);
        ct.ThrowIfCancellationRequested();
        if (omitSamples)
        {
            // Studio, request templates and SGD preparation export without invocation data.
            // Strip only sample references, then validate and hash the bytes that will be staged.
            var root = JsonNode.Parse(WithoutBom(raw)) as JsonObject ?? throw Invalid();
            if (root["inputs"] is not JsonArray ports) throw Invalid();
            bool changed = false;
            foreach (var port in ports) changed |= (port as JsonObject ?? throw Invalid()).Remove("file");
            if (changed)
            {
                files["request.json"] = JsonSerializer.SerializeToUtf8Bytes(root, Json);
                return await ReadAsync(files.Keys.ToArray(), false, (name, _, _) => Task.FromResult(files[name]), ct,
                    prepareTraining: prepareTraining)
                    .ConfigureAwait(false);
            }
        }
        return new LocalModuleBundle(files, request, dynamicRun, review?.MoveToImmutable() ?? default, editableInputs);
    }

    internal void Stage(string directory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_review?.Inputs.Any(input => !input.HasValue) == true)
            throw new InvalidDataException("Provide a value for every input before running the model.");
        foreach (var (name, bytes) in _files)
        {
            ct.ThrowIfCancellationRequested();
            using var file = new FileStream(Path.Combine(directory, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(bytes);
        }
    }

    internal void VerifyInputs(CapturePort[] actual)
    {
        if (actual.Length != _request.Inputs.Length) throw Invalid();
        for (int i = 0; i < actual.Length; i++)
        {
            var expected = _request.Inputs[i];
            var port = actual[i];
            if (port == null || port.Name != expected.Name || port.Role != "input" || port.Default ||
                port.Dtype != expected.Dtype || port.Shape == null ||
                !port.Shape.AsSpan().SequenceEqual(expected.Shape)) throw Invalid();
        }
    }

    internal void VerifyBounds(IReadOnlyDictionary<string, DimensionRange> bounds,
        IReadOnlyDictionary<string, DimensionRelation>? relations)
    {
        var expected = _request.Dimensions;
        if (!DimensionRelation.Match(_request.Relations, relations) || (expected?.Count ?? 0) != bounds.Count ||
            expected?.Any(kv => kv.Value == null || !bounds.TryGetValue(kv.Key, out var item) || item == null ||
                item.Min != kv.Value.Min || item.Max != kv.Value.Max) == true)
            throw Invalid();
    }

    private static InvalidDataException Invalid() =>
        new("Select model.py, request.json and only the local data files defined by the request.");
}
