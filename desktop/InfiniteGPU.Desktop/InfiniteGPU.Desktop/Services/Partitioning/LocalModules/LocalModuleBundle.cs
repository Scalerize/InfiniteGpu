using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed record LocalFileInfo(string Name, long Bytes, string Sha256);

/// <summary>One in-memory snapshot. Approval and staging always refer to the same bytes.</summary>
internal sealed partial class LocalModuleBundle
{
    internal const int MaximumGraphBytes = 8 << 20;
    internal const int MaximumResultBytes = 32 << 20;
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

    internal bool Dynamic { get; }
    internal bool Gradients => _request.Training != null;
    internal bool PreparesTraining => !Dynamic && Gradients && _request.Training?.Artifacts == "sgd";
    internal bool RequiresCheckpoint => PreparesTraining && _request.Training?.Frozen != null;
    internal string? Loss => _request.Training?.Loss;
    internal string TrainingLabel => _request.Training?.Objective is { } goal
        ? $"{goal.Kind} on '{goal.Output}' with target '{goal.Target}'" : $"loss '{Loss}'";
    internal IReadOnlyList<string>? Parameters => _request.Training?.Parameters;
    internal IReadOnlyList<string> DifferentiatedInputs => _request.Training?.Inputs ?? [];
    internal string Code { get; }
    internal string SourceSha256 { get; }
    internal string RequestSha256 { get; }
    internal IReadOnlyList<LocalFileInfo> Files { get; }
    internal IReadOnlyList<string> Outputs => _request.Outputs;

    private LocalModuleBundle(Dictionary<string, byte[]> files, Request request, bool dynamicRun)
    {
        _files = files;
        _request = request;
        Dynamic = dynamicRun;
        Files = files.Select(kv => new LocalFileInfo(kv.Key, kv.Value.Length,
            Convert.ToHexStringLower(SHA256.HashData(kv.Value)))).OrderBy(v => v.Name, StringComparer.Ordinal).ToArray();
        SourceSha256 = Files.Single(f => f.Name == "model.py").Sha256;
        RequestSha256 = Files.Single(f => f.Name == "request.json").Sha256;
        Code = Utf8.GetString(WithoutBom(files["model.py"]));
        // Prevent misleading display of identifiers, comments and line boundaries in the consent dialog.
        if (string.IsNullOrWhiteSpace(Code) || Code.Any(c => c is '\u061c' or '\u200e' or '\u200f'
            or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069' ||
            char.IsControl(c) && c is not ('\n' or '\r' or '\t'))) throw Invalid();
    }

    private static ReadOnlySpan<byte> WithoutBom(byte[] bytes) =>
        bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? bytes.AsSpan(Encoding.UTF8.Preamble.Length) : bytes;

    internal static async Task<LocalModuleBundle> ReadAsync(IReadOnlyList<string> paths, bool dynamicRun,
        Func<string, long, CancellationToken, Task<byte[]>> readFile, CancellationToken ct, bool prepareTraining = false)
    {
        if (paths.Count is < 2 or > MaximumPorts + 3) throw Invalid();
        var selected = new Dictionary<string, string>(StringComparer.Ordinal);
        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths)
        {
            string name = Path.GetFileName(path);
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
            (prepareTraining ? dynamicRun || request.Training is not { Artifacts: "sgd" } :
                request.Training != null && (!dynamicRun || request.Training.Artifacts != null)) ||
            request.Source.Entry is { } entry && !Port.IsMatch(entry)) throw Invalid();
        await Take("model.py", 1 << 20).ConfigureAwait(false);
        if (request.Source.Weights != null) await Take(request.Source.Weights, remaining).ConfigureAwait(false);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var symbols = new Dictionary<string, long>(StringComparer.Ordinal);
        var bounds = request.Dimensions?.ToDictionary(p => p.Key,
            p => p.Value is { } d ? new DimensionRange(d.Min, d.Max) : throw Invalid(), StringComparer.Ordinal);
        foreach (var input in request.Inputs)
        {
            if (input is not { Name.Length: > 0, Shape.Length: <= 16, Dtype.Length: > 0 } ||
                !Port.IsMatch(input.Name) || !names.Add(input.Name) ||
                input.Shape.Any(axis => axis.Size == null && (axis.Symbol == null ||
                    request.Dimensions?.ContainsKey(axis.Symbol) != true))) throw Invalid();
            var value = new ValueShape(ValueShape.Parse(input.Dtype), input.Shape);
            if (input.File == null)
            {
                if (dynamicRun) throw Invalid();
                continue;
            }
            if (!DataFile.IsMatch(input.File)) throw Invalid();
            if (!files.TryGetValue(input.File, out byte[]? payload))
                payload = await Take(input.File, remaining).ConfigureAwait(false);
            var actual = LocalArray.Read(payload, input.Dtype);
            value.Bind(value.Element, actual, symbols, bounds);
        }
        if (selected.Count != 0 || request.Outputs.Any(v => string.IsNullOrEmpty(v) ||
            !Port.IsMatch(v) || !names.Add(v))) throw Invalid();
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
        return new LocalModuleBundle(files, request, dynamicRun);
    }

    internal void Stage(string directory, CancellationToken ct)
    {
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
