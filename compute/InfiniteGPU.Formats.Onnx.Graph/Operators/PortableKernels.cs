using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using InfiniteGPU.Compute.Operators;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

/// <summary>
/// Insert explicit conversions before scheduling. Casts participate in ordinary liveness,
/// weight slicing and transfer accounting. Neither the signed source nor its tensors change.
/// </summary>
internal sealed class PortableKernels(ILibrarySchemas schemas, KernelPrecision precision)
{
    internal static ModelProto Lower(ModelProto source, CancellationToken token, bool? requiresExtendedCpu = null,
        IRuntimeKernels? target = null)
    {
        source = EarlyOpsets.Canonical(source, token);
        if (!NeedsAdaptation(source.Graph, token, 0)) return source;
        // A portable caller supplies its actual catalog. The desktop ships both catalogs and
        // selects the CPU extension only for graphs whose registration requires it.
        var catalog = target ?? ((requiresExtendedCpu ?? GraphRequirements.Inspect(source)?.CpuOnly == true)
            ? RuntimeKernels.CpuExtension : RuntimeKernels.Desktop);
        return new PortableKernels(LibrarySchemas.Standard, new(catalog)).Bind(source, token);
    }

    internal ModelProto Bind(ModelProto source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Resolve every operator at its declared version before considering an exact conversion.
        var versions = source.OpsetImport.Where(o => o.Domain is "" or "ai.onnx" or PortableOptimizers.Domain or OnnxOperations.EstimatorDomain)
            .ToDictionary(o => o.Domain, o => o.Version, StringComparer.Ordinal);
        // Official standalone training graphs do not import a standard arithmetic domain.
        bool standalone = source.OpsetImport is [{ Domain: PortableOptimizers.Domain, Version: 1 }] &&
            source.Graph.Node.Count != 0 && source.Graph.Node.All(n => PortableOptimizers.Supports(n.OpType, n.Domain));
        if (standalone) versions.Add("", 18);
        var inputs = CompactInitializers.RootInputs(source, token);
        if (inputs == null && !versions.ContainsKey(PortableOptimizers.Domain) && !versions.Values.Any(v => v >= 9))
            return source;
        var names = new GraphNames(source.Graph, token);
        var numeric = CategoricalGraph.Lower(source.Graph, schemas, versions, names, token);
        var graph = Rewrite(numeric, null, versions, names, token, inputs);
        var result = source;
        if (!ReferenceEquals(graph, source.Graph))
        {
            result = OnnxGraph.CreateHeader(source);
            result.Graph = graph;
            if (standalone) result.OpsetImport.Add(new OperatorSetIdProto { Version = versions[""] });
        }
        return PortableOpset.Bind(result, schemas, precision, token);
    }

    private static bool NeedsAdaptation(GraphProto graph, CancellationToken token, int depth)
    {
        token.ThrowIfCancellationRequested();
        if (depth > 8) throw OnnxEnvelope.Limits();
        static bool Candidate(long? type) => type is 16 || type is long t &&
            (KernelPrecision.IntegerOperand(t) || LowPrecision.IsInternal(t));
        foreach (var t in graph.Initializer) if (Candidate(t.DataType)) return true;
        foreach (var t in graph.SparseInitializer) if (Candidate(t.Values.DataType)) return true;
        foreach (var v in graph.Input) if (Candidate(v.Type?.TensorType?.ElemType)) return true;
        foreach (var v in graph.ValueInfo) if (Candidate(v.Type?.TensorType?.ElemType)) return true;
        foreach (var v in graph.Output) if (Candidate(v.Type?.TensorType?.ElemType)) return true;
        foreach (var n in graph.Node)
        {
            if (HistoricalOperators.Candidate(n) || PortableEstimators.Supports(n) || GradientScope.Supports(n.OpType, n.Domain) ||
                PortableOptimizers.Supports(n.OpType, n.Domain) || PortableOperators.IsCandidate(n)) return true;
            foreach (var a in n.Attribute)
                if (Candidate(a.T?.DataType) || a.Name is "to" or "dtype" or "output_dtype" && Candidate(a.I) ||
                    a.G != null && NeedsAdaptation(a.G, token, depth + 1)) return true;
        }
        return false;
    }

    private GraphProto Rewrite(GraphProto graph, KernelTypes? outer, Dictionary<string, long> versions,
        GraphNames names, CancellationToken token, IEnumerable<ValueInfoProto>? inputs = null)
    {
        var scope = new KernelTypes(graph, outer);
        var guarded = SequenceGuard.Find(graph, token);
        var nodes = new List<NodeProto>(graph.Node.Count);
        var parameters = new List<TensorProto>();
        GradientScope? derivatives = null;
        var fp4 = PortableFloat4.Create(graph, inputs, scope, outer != null, names, nodes, token);
        // Nested parameters are positional. Only the root can have a filtered input list.
        bool changed = inputs != null || fp4 != null;
        foreach (var source in graph.Node)
        {
            token.ThrowIfCancellationRequested();
            var node = source;
            for (int i = 0; i < source.Attribute.Count; i++)
            {
                if (source.Attribute[i].G is not { } body) continue;
                var region = Rewrite(body, scope, versions, names, token);
                if (ReferenceEquals(region, body)) continue;
                if (ReferenceEquals(node, source)) node = source.Clone();
                node.Attribute[i].G = region;
                changed = true;
            }

            if (HistoricalOperators.Candidate(node) && HistoricalOperators.Expand(
                node, schemas, versions, scope, names, nodes, parameters))
            {
                fp4?.RequireUnrelated(node);
                changed = true;
                continue;
            }

            if (PortableEstimators.Supports(node))
            {
                fp4?.RequireUnrelated(node);
                if (PortableEstimators.Expand(node, schemas, versions, scope, names, nodes, parameters, token))
                    changed = true;
                else nodes.Add(node);
                continue;
            }

            if (node.Domain == PortableOptimizers.Domain)
            {
                fp4?.RequireUnrelated(node);
                if (GradientScope.Supports(node.OpType, node.Domain))
                {
                    if (outer != null || fp4 != null) throw OperatorAdmission.Unsupported();
                    derivatives ??= new GradientScope(graph, schemas, versions, scope, names, token);
                    derivatives.Expand(node, nodes, parameters);
                }
                else PortableOptimizers.Expand(node, schemas, versions, scope, names, nodes, token);
                changed = true;
                continue;
            }

            if (!versions.TryGetValue(node.Domain, out var version) ||
                version < 9 || version < 11 && node.OpType != "OneHot" &&
                !(version == 10 && node.OpType is "ConvInteger" or "ReverseSequence") ||
                schemas.Onnx(OperatorKey.Onnx(node.Domain, node.OpType, version)) is not { } schema)
            {
                fp4?.RequireUnrelated(node);
                nodes.Add(node);
                continue;
            }

            var widen = scope.Bind(node, schema, precision);
            if (fp4?.TryExpand(node, schema) == true ||
                LowPrecision.TryExpand(node, schema, scope, names, nodes) ||
                guarded?.Contains(source) != true && PortableOperators.TryExpand(node, schema, scope, precision, names, nodes, version))
            {
                changed = true;
                continue;
            }
            if (widen == null)
            {
                nodes.Add(node);
                continue;
            }

            schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
            changed = true;
            var kernel = node.Clone();
            var operands = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < node.Input.Count; i++)
            {
                string input = node.Input[i];
                if (input.Length == 0 || Conversion(schema.Inputs, i) is not { } from) continue;
                if (!operands.TryGetValue(input, out var value))
                {
                    operands.Add(input, value = names.NewCast());
                    nodes.Add(Cast(node.Domain, input, value, from.To));
                }
                kernel.Input[i] = value;
            }
            nodes.Add(kernel);
            for (int i = 0; i < node.Output.Count; i++)
            {
                string output = node.Output[i];
                if (output.Length == 0 || Conversion(schema.Outputs, i) is not { } into) continue;
                kernel.Output[i] = names.NewCast();
                nodes.Add(Cast(node.Domain, kernel.Output[i], output, into.From));
            }

            (int From, int To)? Conversion(SchemaPort[] ports, int slot) =>
                KernelTypes.Variable(ports, slot) is { } variable && widen.TryGetValue(variable, out var cast)
                    ? cast : null;
        }

        fp4?.VerifyScope(graph, token);
        return changed ? new GraphProto
        {
            Name = graph.Name, DocString = graph.DocString,
            Input = { inputs ?? graph.Input }, Output = { graph.Output },
            ValueInfo = { fp4?.Annotations(graph, token) ?? graph.ValueInfo },
            Initializer = { fp4?.Weights(graph, token) ?? graph.Initializer, parameters },
            SparseInitializer = { graph.SparseInitializer }, Node = { nodes }
        } : graph;
    }

    internal static NodeProto Cast(string domain, string input, string output, int type) => new()
    {
        Domain = domain, OpType = "Cast", Input = { input }, Output = { output },
        Attribute = { new AttributeProto { Name = "to", Type = AttributeProto.Types.AttributeType.Int, I = type } }
    };
}
