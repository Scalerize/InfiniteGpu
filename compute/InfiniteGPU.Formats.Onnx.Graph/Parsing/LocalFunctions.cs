using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>Inline local ONNX functions as data. Never load a provider, binary, or code supplied by a model.</summary>
internal sealed class LocalFunctions
{
    private readonly record struct Key(string Domain, string Name, string Overload);
    private readonly Dictionary<Key, FunctionProto> _definitions = [];
    private readonly Dictionary<string, long> _versions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reserved = new(StringComparer.Ordinal);
    private readonly HashSet<Key> _active = [];
    private readonly CancellationToken _token;
    private readonly Dictionary<NodeProto, string> _overloads;
    private int _ordinal;
    private int _remainingNodes = 65536;
    private long _remainingBytes = 32 << 20;
    private int _remainingConnections = 524288;

    private LocalFunctions(ModelProto model, Dictionary<NodeProto, string> overloads, CancellationToken token)
    {
        _token = token;
        _overloads = overloads;
        foreach (var import in model.OpsetImport)
            if (!_versions.TryAdd(import.Domain, import.Version)) throw Invalid();
        foreach (var function in model.Functions)
        {
            token.ThrowIfCancellationRequested();
            if (function.Domain is "" or "ai.onnx" or "com.microsoft" || string.IsNullOrEmpty(function.Name) ||
                function.Node.Count == 0 || function.Output.Count == 0 ||
                !_definitions.TryAdd(new(function.Domain, function.Name, function.Overload), function))
                throw Invalid();
        }
    }

    internal static void Expand(ModelProto model, Dictionary<NodeProto, string> overloads, CancellationToken token)
    {
        var scope = new LocalFunctions(model, overloads, token);
        scope.Reserve(model.Graph);
        scope.Inline(model.Graph);
        model.Functions.Clear();
    }

    private void Reserve(GraphProto graph)
    {
        _reserved.UnionWith(graph.Input.Select(v => v.Name));
        _reserved.UnionWith(graph.Output.Select(v => v.Name));
        _reserved.UnionWith(graph.ValueInfo.Select(v => v.Name));
        _reserved.UnionWith(graph.Initializer.Select(t => t.Name));
        _reserved.UnionWith(graph.SparseInitializer.Select(t => t.Values.Name));
        foreach (var node in graph.Node)
        {
            _reserved.UnionWith(node.Output);
            _reserved.UnionWith(node.Input);
            foreach (var attr in node.Attribute)
                if (attr.G != null) Reserve(attr.G);
        }
    }

    private void Inline(GraphProto graph)
    {
        var result = new List<NodeProto>(graph.Node.Count);
        foreach (var node in graph.Node)
        {
            foreach (var attr in node.Attribute)
                if (attr.G != null) Inline(attr.G);
            Emit(node, result);
        }
        graph.Node.Clear();
        graph.Node.Add(result);
    }

    private void Emit(NodeProto call, List<NodeProto> result)
    {
        _token.ThrowIfCancellationRequested();
        var key = new Key(call.Domain, call.OpType, _overloads.GetValueOrDefault(call, ""));
        if (--_remainingNodes < 0 || (_remainingConnections -= call.Input.Count + call.Output.Count) < 0)
            throw OnnxEnvelope.Limits();
        if (!_definitions.TryGetValue(key, out var function))
        {
            if (key.Overload.Length != 0) throw Invalid();
            result.Add(call);
            return;
        }
        if (_active.Count >= 12 || !_active.Add(key) || !_versions.ContainsKey(key.Domain) ||
            call.Input.Count != function.Input.Count || call.Output.Count != function.Output.Count)
            throw Invalid();
        foreach (var import in function.OpsetImport)
            if (!_versions.TryGetValue(import.Domain, out var version) || version != import.Version)
                throw new NotSupportedException("A local function requires a different operator version.");
        var attrs = new Dictionary<string, AttributeProto>(StringComparer.Ordinal);
        var required = new HashSet<string>(function.Attribute.Select(a => a.Name), StringComparer.Ordinal);
        if (required.Contains("") || required.Count != function.Attribute.Count) throw Invalid();
        foreach (var attr in function.AttributeProto)
            if (attr.RefAttrName.Length > 0 || required.Contains(attr.Name) || !attrs.TryAdd(attr.Name, attr))
                throw Invalid();
        var supplied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attr in call.Attribute)
        {
            if (!supplied.Add(attr.Name) || (!required.Remove(attr.Name) && !attrs.ContainsKey(attr.Name)) ||
                attr.RefAttrName.Length != 0) throw Invalid();
            attrs[attr.Name] = attr;
        }
        if (required.Count != 0) throw Invalid();

        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < call.Input.Count; i++)
            if (function.Input[i].Length == 0 || !names.TryAdd(function.Input[i], call.Input[i])) throw Invalid();
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < call.Output.Count; i++)
            if (function.Output[i].Length == 0 || !targets.TryAdd(function.Output[i], call.Output[i])) throw Invalid();
        foreach (var node in function.Node)
        {
            _token.ThrowIfCancellationRequested();
            if (node.Attribute.Any(a => a.G != null || a.Graphs.Count != 0))
                throw new NotSupportedException("Use an explicit control-flow graph outside this local function.");
            var bound = new NodeProto { Domain = node.Domain, OpType = node.OpType };
            if (_overloads.TryGetValue(node, out var overload)) _overloads.Add(bound, overload);
            foreach (var input in node.Input)
                bound.Input.Add(input.Length == 0 ? "" : names.TryGetValue(input, out var name) ? name : throw Invalid());
            foreach (var output in node.Output)
            {
                if (output.Length == 0) { bound.Output.Add(""); continue; }
                if (!targets.Remove(output, out string? name) || name.Length == 0)
                    do { name = $"__ig_local_{_ordinal++}"; } while (!_reserved.Add(name));
                if (!names.TryAdd(output, name)) throw Invalid();
                bound.Output.Add(name);
            }
            foreach (var attribute in node.Attribute)
            {
                if (attribute.RefAttrName.Length == 0) { bound.Attribute.Add(attribute); continue; }
                if (!attrs.TryGetValue(attribute.RefAttrName, out var source) || source.Type != attribute.Type ||
                    source.G != null || source.Graphs.Count != 0) throw Invalid();
                if (source.CalculateSize() > _remainingBytes) throw OnnxEnvelope.Limits();
                var parameter = source.Clone();
                parameter.Name = attribute.Name;
                bound.Attribute.Add(parameter);
            }
            if ((_remainingBytes -= bound.CalculateSize()) < 0) throw OnnxEnvelope.Limits();
            Emit(bound, result);
        }
        if (targets.Count != 0) throw Invalid();
        _active.Remove(key);
    }

    private static InvalidDataException Invalid() =>
        new("Invalid local ONNX function, recursive call, attribute or value binding.");
}
