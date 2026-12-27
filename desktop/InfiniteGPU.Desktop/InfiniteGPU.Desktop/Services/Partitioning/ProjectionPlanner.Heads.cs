using System;
using System.Linq;
using InfiniteGPU.Contracts.Models;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class ProjectionPlanner
{
    private sealed record HeadRewrite(int Product, GraphProto Prefix, GraphProto Branches, string[] Products);

    private HeadRewrite Distribute(AttentionRegions regions, AttentionRegion region,
        int ranks, OnnxWeights weights)
    {
        if (region.Kernel is { } kernel)
            return DistributeKernel(regions, region.Product, kernel, ranks, weights);
        var score = regions.Node(region.Score);
        var context = regions.Node(region.Product);
        string[] operands = [score.Input[0], score.Input[1], context.Input[1]];
        var columns = operands.Select((operand, index) => Array.IndexOf(operands, operand) != Array.LastIndexOf(operands, operand)
            ? null : RecognizeColumns(regions, operand, region.Heads, key: index == 1)).ToArray();
        VerifyPackedGroups(columns);
        var writer = new HeadFragments(this, graph, regions, weights, score.Domain);
        var branches = writer.Branches;
        var products = new string[ranks];
        for (int rank = 0; rank < ranks; rank++)
        {
            var (start, count) = TrainingShardPlanner.ComputeRange(region.Heads, rank, ranks);
            int first = branches.Node.Count;
            var dot = Copy(score, Next());
            dot.Input[0] = Operand(0);
            dot.Input[1] = Operand(1);
            branches.Node.Add(dot);
            string previous = score.Output[0], local = dot.Output[0];
            foreach (int index in region.Path)
            {
                var step = regions.Node(index);
                var current = Copy(step, Next());
                for (int i = 0; i < step.Input.Count; i++)
                    current.Input[i] = step.Input[i] == previous ? local : writer.Head(step.Input[i], start, count);
                branches.Node.Add(current);
                previous = step.Output[0];
                local = current.Output[0];
            }
            var output = Copy(context, Next());
            output.Input[0] = local;
            output.Input[1] = Operand(2);
            branches.Node.Add(output);
            products[rank] = writer.Finish(first);

            string Operand(int slot) => columns[slot] is { } projection
                ? writer.Project(projection, start, count) : writer.Head(operands[slot], start, count);
        }
        Assemble(branches, products.ToList(), context.Output[0], context.Domain, 1);
        return new(region.Product, writer.Prefix, branches, products);
    }

    private static void VerifyPackedGroups(HeadColumns?[] columns)
    {
        if (columns.Any(p => p?.Packed != null && columns.Where(c => ReferenceEquals(c?.Packed, p.Packed))
            .Select(c => c!.Offset).Distinct().Count() != 3))
            for (int i = 0; i < columns.Length; ++i)
                if (columns[i]?.Packed != null) columns[i] = null;
    }
}
