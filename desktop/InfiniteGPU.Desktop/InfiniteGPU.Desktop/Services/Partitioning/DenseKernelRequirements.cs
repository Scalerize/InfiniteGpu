using System;
using System.Collections.Generic;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Route only a proven use of an extra dense operator type. A graph may contain
/// several precisions, and the same operator name may belong to a different domain.</summary>
internal sealed class DenseKernelRequirements
{
    private static readonly HashSet<(string Operation, int Type, long Version)> Rules = [];
    private static readonly HashSet<string> Operations = new(StringComparer.Ordinal);
    private static readonly HashSet<int> Types = [];

    static DenseKernelRequirements()
    {
        var baseline = RuntimeKernels.Desktop;
        var precision = new KernelPrecision(baseline);
        foreach (var (key, variable, type) in RuntimeKernels.CpuExtension.AdditionalCpuTypes(baseline))
        {
            if (key.Domain != "" || key.Version > KernelRuntimeDto.DesktopOpset || AlwaysCpu(key.Name) ||
                PortableOperators.IsCandidate(new NodeProto { OpType = key.Name })) continue;
            // Bind a single shared input/output variable. A secondary parameter (an axis,
            // shape, zero point, etc.) is never evidence for the data kernel.
            if (LibrarySchemas.Standard.Onnx(key) is not { Deprecated: false, WritesState: false } schema ||
                schema.Since != key.Version || KernelTypes.Variable(schema.Inputs, 0) != variable ||
                KernelTypes.Variable(schema.Outputs, 0) != variable ||
                precision.ComputeType(schema, variable, type) != type) continue;
            for (long version = key.Version; version <= KernelRuntimeDto.DesktopOpset; version++)
            {
                if (LibrarySchemas.Standard.Onnx(key with { Version = version })?.Since != key.Version) break;
                Rules.Add((key.Name, (int)type, version));
                Operations.Add(key.Name);
                Types.Add((int)type);
            }
        }
    }

    private Dictionary<string, int>? _types;
    private HashSet<(string Domain, string Operation, string Tensor)>? _uses;
    private long _standard, _qualified;

    internal static bool AlwaysCpu(string operation) => operation is "DeformConv" or "ImageDecoder";
    internal static bool Candidate(string operation) => Operations.Contains(operation);
    internal static bool Relevant(long type) => type is > 0 and < 32 && Types.Contains((int)type);

    internal void Import(string? domain, long version)
    {
        if (domain == "") _standard = version;
        else if (domain == "ai.onnx") _qualified = version;
    }

    internal void Declare(string name, int type)
    {
        if (name.Length != 0 && Relevant(type))
            (_types ??= new(StringComparer.Ordinal))[name] = type;
    }

    internal void Use(string domain, string operation, string input, string output)
    {
        if (input.Length == 0 || output.Length == 0) return;
        _uses ??= [];
        _uses.Add((domain, operation, input));
        _uses.Add((domain, operation, output));
    }

    internal bool RequiresExtension()
    {
        if (_uses == null || _types == null) return false;
        foreach (var (domain, operation, name) in _uses)
            if (_types.TryGetValue(name, out int type) &&
                Rules.Contains((operation, type, domain == "" ? _standard : _qualified))) return true;
        return false;
    }
}
