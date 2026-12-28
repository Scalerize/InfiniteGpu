using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using InfiniteGPU.Contracts.Models;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed partial class ProjectionPlanner
{
    // Both the whole-layer candidate and the untouched nodes of a divided
    // graph must run on CPU-only participants. Reuse the one-rank rewrite,
    // preserving the original in-memory model and external weight index.
    internal static OnnxGraph PortableAttention(OnnxGraph source, IReadOnlyDictionary<string, TensorLayout> inputs,
        StageBudget budget, int batches, CancellationToken token)
    {
        if (!source.Nodes.Any(n => n.Operator.Name is "MultiHeadAttention" or "Attention")) return source;
        var regions = new AttentionRegions(source, token);
        var selected = regions.Find(1, token).Where(r => r.Kernel is { NeedsLowering: true }).ToArray();
        if (selected.Length == 0) return source;
        var writer = new ProjectionPlanner(source, budget, 1, token);
        var weights = OnnxWeights.ForRewrite(source);
        var edits = selected.Select(r => writer.DistributeKernel(regions, r.Product, r.Kernel!, 1, weights)).ToArray();
        var model = new OnnxGraph(writer.Substitute(edits), inputs, weights, token,
            originalModel: source.OriginalModel, schemas: source.Schemas, shapes: source.Shapes, target: source.Target);
        if (batches > 1) MicroBatches.Inspect(model, inputs, canReplicate: true, budget.Gradients, token);
        return model;
    }

    // A group-query head owns an entire key group. Multi-query attention has
    // one immutable key shared between all ranks, with exactly one cache owner.
    private readonly record struct HeadBand(int First, int Count);
    private sealed record KernelBand(HeadBand Query, HeadBand Key)
    {
        internal static KernelBand For(HeadKernel kernel, int rank, int ranks)
        {
            var (offset, count) = TrainingShardPlanner.ComputeRange(kernel.Groups, rank, ranks);
            if (kernel.SharedKeys) return new(new(offset, count), new(0, 1));
            int ratio = (int)(kernel.Layout.Heads / kernel.Layout.KeyHeads);
            return new(new(offset * ratio, count * ratio), new(offset, count));
        }
    }

    private HeadRewrite DistributeKernel(AttentionRegions regions, int index, HeadKernel kernel, int ranks,
        OnnxWeights weights)
    {
        var node = regions.Node(index);
        var standard = graph.Model.OpsetImport.FirstOrDefault(item =>
            item.Domain is "" or "ai.onnx" && item.Version >= 13);
        if (standard == null) throw new NotSupportedException("Head partitioning requires standard ONNX opset 13 or later.");
        string domain = standard.Domain;
        var writer = new HeadFragments(this, graph, regions, weights, domain);
        var projections = ranks == 1 ? new HeadColumns?[3] : KernelColumns(regions, node, kernel);
        var outputs = node.Output.Select(_ => new List<string>(ranks)).ToArray();
        var products = new string[ranks];
        for (int rank = 0; rank < ranks; ++rank)
        {
            token.ThrowIfCancellationRequested();
            int first = writer.Branches.Node.Count;
            var band = KernelBand.For(kernel, rank, ranks);
            var kernelNode = Copy(node, Next());
            BindHeads(kernelNode, band, kernel.RepeatKeys);
            var initial = KernelInputs(writer, node, kernelNode, projections, kernel, band, domain);
            // ORT requires two cache outputs when past keys exist. Allocate the
            // omitted ones locally without publishing them or creating new edges.
            int slots = kernel.CompleteCache ? Math.Max(3, outputs.Length) : outputs.Length;
            for (int slot = 1; slot < slots; ++slot)
            {
                bool write = slot < 3 && kernel.CompleteCache ||
                    node.Output[slot].Length != 0 && (slot >= 3 || initial == null);
                kernelNode.Output.Add(write ? Next() : "");
            }
            writer.Branches.Node.Add(kernelNode);
            for (int slot = 0; slot < outputs.Length; ++slot)
            {
                if (node.Output[slot].Length == 0) continue;
                string name = kernelNode.Output[slot];
                if (slot is 1 or 2)
                {
                    if (kernel.SharedKeys && rank != 0) continue;
                    if (initial != null) name = initial[slot - 1];
                    else if (kernel.RepeatKeys && band.Query.Count > band.Key.Count)
                        name = Slice(writer.Branches, domain, name, 1, 0, band.Query.Count, band.Query.Count / band.Key.Count);
                }
                outputs[slot].Add(name);
            }
            products[rank] = writer.Finish(first);
        }

        for (int i = 0; i < outputs.Length; ++i)
        {
            if (outputs[i].Count == 0) continue;
            int axis = i == 0 && !kernel.Layout.ExplicitHeads ? 2 : 1;
            Assemble(writer.Branches, outputs[i], node.Output[i], domain, axis);
        }
        return new(index, writer.Prefix, writer.Branches, products);
    }

    private static void BindHeads(NodeProto kernel, KernelBand band, bool repeat)
    {
        for (int i = 0; i < kernel.Attribute.Count; ++i)
        {
            var original = kernel.Attribute[i];
            if (original.Name is not ("num_heads" or "q_num_heads" or "kv_num_heads")) continue;
            int heads = original.Name == "kv_num_heads" && !repeat ? band.Key.Count : band.Query.Count;
            kernel.Attribute[i] = new AttributeProto { Type = original.Type, Name = original.Name, I = heads };
        }
    }

    private HeadColumns?[] KernelColumns(AttentionRegions regions, NodeProto node, HeadKernel kernel)
    {
        var columns = new HeadColumns?[3];
        for (int i = 0; i < Math.Min(node.Input.Count, 3); i++)
        {
            string name = node.Input[i];
            if (name.Length == 0 || i > 0 && kernel.SharedKeys || node.Input.Count(n => n == name) > 1) continue;
            int heads = (int)(i == 0 ? kernel.Layout.Heads : kernel.Layout.KeyHeads);
            int size = (int)(i == 2 ? kernel.Layout.ValueWidth : kernel.Layout.KeyWidth);
            int rank = graph[name].Layout.Dimensions.Length;
            if (rank == 4) columns[i] = RecognizeColumns(regions, name, heads, key: false);
            if (rank == 3 && regions.PrivateSource(name) is { } source)
                columns[i] = ProjectedColumns(regions, new(source, 0, size, null), heads, [], []);
        }
        VerifyPackedGroups(columns);
        return columns;
    }
}
